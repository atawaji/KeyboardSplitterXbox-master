namespace Bread.Application.Integrations;

using System.Text;
using Bread.Core.Profiles;
using Bread.Integrations.Protocol;

/// <summary>
/// Application-layer integrations bridge: owns client sessions, the approval queue, the
/// persisted grant store, per-client state leases and rate limits, and the target-process
/// gate. Transport I/O and host calls always run outside the bridge lock.
/// </summary>
public sealed class IntegrationBridgeService : IDisposable, IAsyncDisposable
{
    private const int RateLimitedErrorFactor = 4;

    private readonly IntegrationBridgeOptions _options;
    private readonly IIntegrationHost _host;
    private readonly IExternalInputTransport _transport;
    private readonly IRunningProcessDetailsSource _processSource;
    private readonly TimeProvider _timeProvider;
    private readonly IntegrationGrantStore _grants;

    private readonly Lock _gate = new();
    private readonly Lock _storeGate = new();
    private readonly Lock _disposeLock = new();
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private readonly AsyncLocal<bool> _inFaultHandler = new();
    private readonly AsyncLocal<bool> _inSweepHandler = new();
    private readonly Dictionary<long, ClientSession> _sessions = new();
    private readonly Dictionary<string, ClientSession> _clientSessions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PendingApproval> _pending = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ClientOwnership> _clientOwners = new(StringComparer.Ordinal);

    // clientId -> end of the post-denial cooldown. Guarded by _gate.
    private readonly Dictionary<string, DateTimeOffset> _denyCooldowns = new(StringComparer.Ordinal);

    // Throttled persistence of LastSeenUtc. Guarded by _storeGate.
    private bool _lastSeenDirty;
    private DateTimeOffset _lastSeenPersistedAt;

    private long _nextConnectionId;
    private long _runGeneration;
    private bool _enabled;
    private bool _starting;
    private bool _disposed;
    private int _sweepInFlight;
    private int _sweepTickPending;
    private Task? _pendingFaultTask;
    private Task? _activeFaultTask;
    private Task? _pendingReleaseTask;
    private Task? _pendingSweepTask;
    private Task<bool>? _disposeTask;
    private Action<Exception>? _faultHandler;
    private bool _gateOpen = true;
    private string _lastError;

    // True while _lastError describes a transient grants-file persist failure (approval, revoke
    // or LastSeen write). Such an error is cleared by the next successful persist; fatal
    // transport/timer/fault errors keep _lastErrorIsPersistFailure false and persist until the
    // next successful EnableAsync. Guarded by _gate.
    private bool _lastErrorIsPersistFailure;
    private string _targetProcess;
    private ITimer? _sweepTimer;
    private ITimer? _pollTimer;
    private int _lastSelectedSlot = -1;
    private int _lastSlotCount = -1;
    private bool _lastEmulationRunning = true;
    private bool _lastTranslationPaused;

    private long _acceptedStateFrames;
    private long _coalescedFrames;
    private long _rejectedStateFrames;
    private long _expiredLeases;
    private long _approvalsGranted;
    private long _approvalsDenied;

    /// <summary>Creates the bridge over the given transport, host and process source.</summary>
    public IntegrationBridgeService(
        IntegrationBridgeOptions options,
        IIntegrationHost host,
        IExternalInputTransport transport,
        IRunningProcessDetailsSource processSource,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(processSource);
        ValidateOptions(options);

        _options = options;
        _host = host;
        _transport = transport;
        _processSource = processSource;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _grants = new IntegrationGrantStore(options.GrantsFilePath);
        _targetProcess = (options.TargetProcess ?? string.Empty).Trim();
        _lastError = string.Empty;
        _lastSeenPersistedAt = _timeProvider.GetUtcNow();
    }

    /// <summary>Raised after bridge-visible state changes (status, grants, pending requests).</summary>
    public event EventHandler? Changed;

    /// <summary>Gets the pipe name the bridge listens on.</summary>
    public string PipeName => _options.PipeName;

    /// <summary>Gets whether the bridge is enabled.</summary>
    public bool IsEnabled
    {
        get
        {
            lock (_gate)
            {
                return _enabled;
            }
        }
    }

    /// <summary>
    /// Gets whether the target-process gate is currently open, as last evaluated by
    /// <see cref="SetTargetProcess"/>, enable, or the poll timer. Reads the gate field without
    /// taking the bridge lock so the host snapshot can be called from any bridge code path
    /// without lock-order or reentrancy concerns.
    /// </summary>
    public bool IsTargetProcessGateOpen => Volatile.Read(ref _gateOpen);

    /// <summary>Gets a status snapshot for the integrations page.</summary>
    public IntegrationBridgeStatus GetStatus()
    {
        var snapshot = ReadSnapshot();
        int connected;
        int applied;
        int pending;
        int? latchedSlot;
        bool enabled;
        bool gateOpen;
        string targetProcess;
        string? lastError;
        long accepted;
        long coalesced;
        long rejected;
        long expired;
        long granted;
        long denied;

        lock (_gate)
        {
            enabled = _enabled;
            gateOpen = _gateOpen;
            targetProcess = _targetProcess;
            lastError = string.IsNullOrEmpty(_lastError) ? null : _lastError;
            connected = _sessions.Count;
            applied = 0;
            foreach (var session in _sessions.Values)
            {
                if (session.StateAppliedToHost)
                {
                    applied++;
                }
            }

            pending = _pending.Count;
            latchedSlot = snapshot.LatchedSlot;
            accepted = _acceptedStateFrames;
            coalesced = _coalescedFrames;
            rejected = _rejectedStateFrames;
            expired = _expiredLeases;
            granted = _approvalsGranted;
            denied = _approvalsDenied;
        }

        int grantCount;
        lock (_storeGate)
        {
            grantCount = _grants.IsLoaded ? _grants.Grants.Count : 0;
        }

        return new IntegrationBridgeStatus(
            enabled,
            _options.PipeName,
            latchedSlot,
            targetProcess,
            gateOpen,
            connected,
            applied,
            pending,
            grantCount,
            lastError,
            accepted,
            coalesced,
            rejected,
            expired,
            granted,
            denied);
    }

    /// <summary>Gets the persisted grants loaded so far; does not touch disk.</summary>
    public IReadOnlyList<IntegrationGrantView> GetGrants()
    {
        lock (_storeGate)
        {
            return _grants.Grants
                .Select(entry => new IntegrationGrantView(
                    entry.ClientId,
                    entry.ClientName,
                    entry.Capabilities,
                    entry.ApprovedAtUtc,
                    entry.LastSeenUtc,
                    entry.ClientIdentity))
                .ToArray();
        }
    }

    /// <summary>
    /// Gets the sessions that have identified themselves with <c>hello</c> (approved or
    /// waiting for approval), oldest connection first. Connections that have not completed
    /// <c>hello</c> yet are not listed.
    /// </summary>
    public IReadOnlyList<IntegrationConnectionView> GetConnections()
    {
        lock (_gate)
        {
            return _sessions.Values
                .Where(session => session.ClientId is not null)
                .OrderBy(session => session.ConnectedAtUtc)
                .ThenBy(session => session.ConnectionId)
                .Select(session => new IntegrationConnectionView(
                    session.ClientId!,
                    session.ClientName ?? session.ClientId!,
                    session.State == SessionState.Approved,
                    session.GrantedCapabilities.ToArray(),
                    session.ConnectedAtUtc,
                    session.ClientIdentity))
                .ToArray();
        }
    }

    /// <summary>Gets the approval requests currently waiting for the user.</summary>
    public IReadOnlyList<IntegrationPendingRequest> GetPendingRequests()
    {
        lock (_gate)
        {
            return _pending.Values
                .OrderBy(pending => pending.RequestedAtUtc)
                .ThenBy(pending => pending.RequestId, StringComparer.Ordinal)
                .Select(pending => new IntegrationPendingRequest(
                    pending.RequestId,
                    pending.ClientId,
                    pending.ClientName,
                    pending.RequestedCapabilities,
                    pending.AlreadyGranted,
                    pending.RequestedAtUtc,
                    pending.ClientIdentity))
                .ToArray();
        }
    }

    /// <summary>
    /// Enables the bridge, loads grants lazily and starts the transport and timers. A pipe
    /// failure (for example the name is in use) is recorded in the status <c>LastError</c>
    /// and leaves the bridge disabled.
    /// </summary>
    public async Task EnableAsync(CancellationToken cancellationToken = default)
    {
        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        bool raise;
        try
        {
            raise = await EnableCoreAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _lifecycleGate.Release();
        }

        // Changed is always raised after the lifecycle gate is released, so a subscriber may
        // call EnableAsync/DisableAsync or Dispose without deadlocking on the lifecycle gate.
        if (raise)
        {
            RaiseChanged();
        }
    }

    private async Task<bool> EnableCoreAsync(CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_enabled || _starting)
            {
                return false;
            }

            _starting = true;
            _runGeneration++;

            // Subscribe per run with the run generation captured in the handler, so a fault
            // raised by an older subscription can never be attributed to this run. The old
            // handler is removed here so the transport does not accumulate subscriptions.
            var run = _runGeneration;
            var previous = _faultHandler;
            var handler = new Action<Exception>(exception => OnTransportFaulted(run, exception));
            if (previous is not null)
            {
                _transport.Faulted -= previous;
            }

            _transport.Faulted += handler;
            _faultHandler = handler;
        }

        lock (_storeGate)
        {
            _grants.Load();
        }

        var snapshot = ReadSnapshot();

        try
        {
            await _transport.StartAsync(HandleConnectionAsync, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            lock (_gate)
            {
                _starting = false;
                if (ex is not OperationCanceledException)
                {
                    SetLastErrorLocked("pipe unavailable: " + ex.Message);
                }
            }

            if (ex is OperationCanceledException)
            {
                throw;
            }

            return true;
        }

        // Process enumeration runs outside _gate: it can be slow and can throw. A failure keeps
        // the previous gate state, matching the poll timer.
        bool gateOpen;
        lock (_gate)
        {
            gateOpen = _gateOpen;
        }

        try
        {
            gateOpen = EvaluateGateOpen();
        }
        catch (Exception)
        {
        }

        var rollback = false;
        string? timerError = null;
        lock (_gate)
        {
            _starting = false;
            if (_disposed)
            {
                rollback = true;
            }
            else
            {
                try
                {
                    // Assign each timer immediately after creating it, so a failure creating
                    // the second one leaves the first reachable by DisposeTimersLocked.
                    _sweepTimer ??= _timeProvider.CreateTimer(
                        static state => ((IntegrationBridgeService)state!).OnSweepTimer(),
                        this,
                        _options.LeaseSweepInterval,
                        _options.LeaseSweepInterval);
                    _pollTimer ??= _timeProvider.CreateTimer(
                        static state => ((IntegrationBridgeService)state!).OnPollTimer(),
                        this,
                        _options.TargetProcessPollInterval,
                        _options.TargetProcessPollInterval);
                    Volatile.Write(ref _gateOpen, gateOpen);
                    _lastSelectedSlot = snapshot.SelectedSlot;
                    _lastSlotCount = snapshot.SlotCount;
                    _lastEmulationRunning = snapshot.EmulationRunning;
                    _lastTranslationPaused = snapshot.TranslationPaused;
                    _lastError = string.Empty;
                    _lastErrorIsPersistFailure = false;
                    _enabled = true;
                }
                catch (Exception ex)
                {
                    // Never leave the bridge flagged enabled without its timers.
                    DisposeTimersLocked();
                    _enabled = false;
                    timerError = "timer start failed: " + ex.Message;
                }
            }
        }

        if (rollback)
        {
            // The bridge was disposed while the transport was still starting.
            await StopTransportQuietlyAsync().ConfigureAwait(false);
            return false;
        }

        if (timerError is not null)
        {
            lock (_gate)
            {
                SetLastErrorLocked(timerError);
            }

            await StopTransportQuietlyAsync().ConfigureAwait(false);
            return true;
        }

        return true;
    }

    /// <summary>
    /// Disables the bridge: resolves pending approvals with <c>bridge-disabled</c>,
    /// releases every contributed state, closes all connections and stops the transport.
    /// Idempotent.
    /// </summary>
    public async Task DisableAsync()
    {
        await _lifecycleGate.WaitAsync().ConfigureAwait(false);
        bool changed;
        try
        {
            changed = await DisableCoreAsync(includeStarting: false).ConfigureAwait(false);
        }
        finally
        {
            _lifecycleGate.Release();
        }

        if (changed)
        {
            RaiseChanged();
        }
    }

    private async Task<bool> DisableCoreAsync(bool includeStarting)
    {
        List<ClientSession> sessions;
        List<PendingApproval> pending;
        List<ClientSession> releaseSessions = new();
        lock (_gate)
        {
            if (!(_enabled || (includeStarting && _starting)))
            {
                return false;
            }

            _enabled = false;
            _starting = false;
            DisposeTimersLocked();
            sessions = _sessions.Values.ToList();
            pending = _pending.Values.ToList();
            _pending.Clear();
            _sessions.Clear();
            _clientSessions.Clear();
            _denyCooldowns.Clear();
            foreach (var session in sessions)
            {
                session.PendingRequestId = null;
                session.HasLease = false;
                session.Coalesced = null;
                session.StateAppliedToHost = false;
                session.ApplyEpoch++;
                if (session.ClientId is not null)
                {
                    releaseSessions.Add(session);
                }
            }
        }

        foreach (var request in pending)
        {
            await SendAsync(
                request.Session,
                IntegrationWireMessage.ApprovalResultDenied(request.RequestId, ApprovalReasons.BridgeDisabled))
                .ConfigureAwait(false);
        }

        foreach (var session in releaseSessions)
        {
            await ReleaseHostStateAsync(session).ConfigureAwait(false);
        }

        foreach (var session in sessions)
        {
            await CloseConnectionAsync(session).ConfigureAwait(false);
        }

        // Persist throttled LastSeenUtc updates before the bridge stops.
        FlushLastSeen();
        await StopTransportQuietlyAsync().ConfigureAwait(false);
        return true;
    }

    private async Task StopTransportQuietlyAsync()
    {
        try
        {
            await _transport.StopAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
        }
    }

    /// <summary>
    /// Approves a pending capability request: persists the grant bound to the requesting
    /// executable's identity first, then updates the session (superseding an approved owner of
    /// the same client id only now) and answers <c>approval.result</c> followed by
    /// <c>hello.ok</c> when the handshake was still waiting. Returns false when the request id
    /// is unknown, the grant could not be saved (nothing is granted; the request stays pending
    /// so it can be retried), or the request was revoked/superseded while the grant was being
    /// written (the grant write is rolled back).
    /// </summary>
    public async Task<bool> ApproveAsync(string requestId)
    {
        if (string.IsNullOrEmpty(requestId))
        {
            return false;
        }

        PendingApproval? pending;
        ClientSession? session;
        IReadOnlyList<string> effective;
        lock (_gate)
        {
            if (!_pending.Remove(requestId, out pending))
            {
                return false;
            }

            session = pending.Session;

            // Clearing the pending id under the gate prevents the timeout sweep from denying
            // the request while the grant is being written; it is restored if the save fails.
            session.PendingRequestId = null;
            effective = IntegrationCapabilities.Canonicalize(
                pending.AlreadyGranted.Concat(pending.RequestedAll).Concat(session.GrantedCapabilities));
        }

        if (pending.ClientIdentity is null
            || session.ClientIdentity is null
            || !pending.ClientIdentity.Matches(session.ClientIdentity))
        {
            // Unreachable for requests created by the bridge (hello fails closed without a
            // resolved identity and the pending captures the session identity). Never grant an
            // approval that is not bound to an executable.
            await SendAsync(
                session,
                IntegrationWireMessage.ApprovalResultDenied(requestId, ApprovalReasons.Denied))
                .ConfigureAwait(false);
            await CloseConnectionAsync(session).ConfigureAwait(false);
            RaiseChanged();
            return false;
        }

        var now = _timeProvider.GetUtcNow();
        var sessionScoped = _options.IsSessionScopedClientId(pending.ClientId);
        IntegrationGrantEntry? entry = null;
        IntegrationGrantEntry? previousGrant = null;
        string? saveError = null;
        bool saved = true;
        if (sessionScoped)
        {
            // Session-scoped approvals are never persisted. Remove any stale grant previously
            // stored for this client id so a restart cannot reuse an old approval. Removal
            // failures do not block the live-session approval (the id is never auto-approved
            // from storage), but are surfaced as a transient persist error.
            string? revokeError = null;
            var hadStaleGrant = false;
            lock (_storeGate)
            {
                _grants.Load();
                hadStaleGrant = _grants.Find(pending.ClientId) is not null;
                if (hadStaleGrant)
                {
                    _grants.TryRevoke(pending.ClientId, out revokeError);
                    if (string.IsNullOrEmpty(revokeError))
                    {
                        _lastSeenDirty = false;
                        _lastSeenPersistedAt = now;
                    }
                }
            }

            lock (_gate)
            {
                if (!string.IsNullOrEmpty(revokeError))
                {
                    SetPersistErrorLocked("grant save failed: " + revokeError);
                }
                else
                {
                    ClearPersistErrorLocked();
                }
            }
        }
        else
        {
            entry = new IntegrationGrantEntry(
                pending.ClientId,
                pending.ClientName,
                effective,
                now,
                now,
                pending.ClientIdentity);
            lock (_storeGate)
            {
                _grants.Load();
                previousGrant = _grants.Find(pending.ClientId);
                saved = _grants.TryUpsert(entry, out saveError);
                if (saved)
                {
                    // The upsert wrote every in-memory entry, including pending LastSeenUtc updates.
                    _lastSeenDirty = false;
                    _lastSeenPersistedAt = now;
                }
            }
        }

        if (!saved)
        {
            // Fail closed: the grant could not be persisted, so nothing is granted and no
            // approval.result/hello.ok is sent. The request returns to the pending queue so the
            // user can retry, deny, or let it time out.
            lock (_gate)
            {
                SetPersistErrorLocked("grant save failed: " + (saveError ?? "unknown error"));
                if (IsCurrentSessionLocked(session)
                    && session.PendingRequestId is null
                    && string.Equals(session.ClientId, pending.ClientId, StringComparison.Ordinal)
                    && !_pending.ContainsKey(requestId))
                {
                    session.PendingRequestId = requestId;
                    _pending[requestId] = pending;
                }
            }

            RaiseChanged();
            return false;
        }

        if (!sessionScoped)
        {
            // The approval grant was persisted, so any earlier transient persist error is stale.
            lock (_gate)
            {
                ClearPersistErrorLocked();
            }
        }

        List<ClientSession> superseded = new();
        bool stillAttached;
        bool sendHelloOk = false;
        lock (_gate)
        {
            stillAttached = IsCurrentSessionLocked(session)
                && session.PendingRequestId is null
                && string.Equals(session.ClientId, pending.ClientId, StringComparison.Ordinal)
                && (session.State == SessionState.AwaitingApproval
                    || (session.State == SessionState.Approved && session.Handshaken));
            if (stillAttached)
            {
                // An approved owner of this client id kept running while the newcomer waited;
                // supersede it (and any other session of the same client id) only now that the
                // user approved the newcomer.
                foreach (var other in _sessions.Values.ToArray())
                {
                    if (ReferenceEquals(other, session)
                        || !string.Equals(other.ClientId, pending.ClientId, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    superseded.Add(DetachOwnerLocked(other));
                }

                session.GrantedCapabilities = effective;
                sendHelloOk = !session.Handshaken;
                if (session.State == SessionState.AwaitingApproval)
                {
                    session.State = SessionState.Approved;
                }

                _clientSessions[pending.ClientId] = session;
                _approvalsGranted++;
                _denyCooldowns.Remove(pending.ClientId);
            }
        }

        if (!stillAttached)
        {
            // The request was revoked, superseded, disabled or disconnected while the grant was
            // being written; undo the store write so disk, memory and the wire agree, but only
            // if the stored grant is still the one this approval wrote. Session-scoped approvals
            // never write a grant, so there is nothing to roll back.
            if (!sessionScoped && entry is not null)
            {
                RollbackGrant(pending.ClientId, entry, previousGrant);
            }

            RaiseChanged();
            return false;
        }

        foreach (var old in superseded)
        {
            await FinishSupersededAsync(old).ConfigureAwait(false);
        }

        bool stillCurrent;
        lock (_gate)
        {
            stillCurrent = IsCurrentSessionLocked(session)
                && session.State == SessionState.Approved
                && string.Equals(session.ClientId, pending.ClientId, StringComparison.Ordinal);
        }

        if (!stillCurrent)
        {
            // Revoked/disabled while the superseded owner was draining; the grant the user
            // approved stays saved, but nothing more is sent on the closed connection.
            RaiseChanged();
            return true;
        }

        await SendAsync(session, IntegrationWireMessage.ApprovalResultApproved(requestId, effective))
            .ConfigureAwait(false);
        if (sendHelloOk)
        {
            var helloOk = BuildHelloOk(session);
            await SendAsync(session, helloOk).ConfigureAwait(false);
            lock (_gate)
            {
                session.Handshaken = true;
            }
        }

        RaiseChanged();
        return true;
    }

    /// <summary>
    /// Restores the grants file after an approval whose session disappeared while the grant
    /// write was in flight: the previous entry (which may be a legacy entry without an
    /// identity) is written back, or the newly added entry is removed. The rollback is
    /// conditional: it only acts when the currently stored grant for <paramref name="clientId"/>
    /// is still exactly the grant <paramref name="written"/> this approval saved (same client
    /// id, name, grant timestamp, canonical capabilities and identity). If another store change
    /// replaced or removed it in the meantime (for example a concurrent revoke or a newer
    /// approval), the newer state is left untouched. A rollback write failure is recorded as a
    /// transient grant-save error. Best effort.
    /// </summary>
    private void RollbackGrant(string clientId, IntegrationGrantEntry written, IntegrationGrantEntry? previous)
    {
        string? error = null;
        var rollbackFailed = false;
        lock (_storeGate)
        {
            var current = _grants.Find(clientId);
            if (current is null || !IsSameGrantEntry(current, written))
            {
                // A concurrent change already replaced/removed the grant this approval wrote;
                // rolling back now would clobber the newer state.
                return;
            }

            var ok = previous is not null
                ? _grants.TryUpsert(previous, out error)
                : _grants.TryRevoke(clientId, out error);
            rollbackFailed = !ok && error is not null;
        }

        if (rollbackFailed)
        {
            lock (_gate)
            {
                SetPersistErrorLocked("grant rollback failed: " + (error ?? "unknown error"));
            }
        }
    }

    /// <summary>
    /// Returns whether <paramref name="current"/> is the exact grant an approval wrote:
    /// equal client id, client name, approval timestamp, canonical capability list and identity.
    /// </summary>
    private static bool IsSameGrantEntry(IntegrationGrantEntry current, IntegrationGrantEntry written) =>
        string.Equals(current.ClientId, written.ClientId, StringComparison.Ordinal)
        && string.Equals(current.ClientName, written.ClientName, StringComparison.Ordinal)
        && current.ApprovedAtUtc == written.ApprovedAtUtc
        && current.Capabilities.SequenceEqual(written.Capabilities, StringComparer.Ordinal)
        && Equals(current.ClientIdentity, written.ClientIdentity);

    /// <summary>
    /// Denies a pending capability request. A connection still waiting to finish its
    /// handshake is closed; an already-approved session stays open.
    /// </summary>
    public async Task<bool> DenyAsync(string requestId)
    {
        if (string.IsNullOrEmpty(requestId))
        {
            return false;
        }

        PendingApproval? pending;
        ClientSession? session;
        bool close;
        lock (_gate)
        {
            if (!_pending.Remove(requestId, out pending))
            {
                return false;
            }

            session = pending.Session;
            session.PendingRequestId = null;
            _approvalsDenied++;
            close = session.State != SessionState.Approved;
            if (_options.DenyCooldown > TimeSpan.Zero)
            {
                // Repeated hello/capabilities.request spam after a denial is answered
                // immediately with a denial instead of prompting the user again.
                _denyCooldowns[pending.ClientId] = _timeProvider.GetUtcNow() + _options.DenyCooldown;
            }
        }

        await SendAsync(session, IntegrationWireMessage.ApprovalResultDenied(requestId, ApprovalReasons.Denied))
            .ConfigureAwait(false);
        if (close)
        {
            await CloseConnectionAsync(session).ConfigureAwait(false);
        }

        RaiseChanged();
        return true;
    }

    /// <summary>
    /// Revokes a client's grant or live session-scoped approval: removes any persisted grant
    /// from the store, releases contributed state, answers pending/approved sessions with
    /// <c>revoked</c> and closes their connections. Session-scoped approvals are never
    /// persisted, so a live session with no stored grant still revokes cleanly. Returns false
    /// when neither a grant nor a live session exists for <paramref name="clientId"/>.
    /// Best effort when the grants file cannot be written: the in-memory grant is still removed,
    /// contributed state released and connections closed (the method still returns true and the
    /// failure is recorded in <c>LastError</c>), but the on-disk grant is left in place and can
    /// return after a host restart until a later save succeeds.
    /// </summary>
    public async Task<bool> RevokeAsync(string clientId)
    {
        if (string.IsNullOrEmpty(clientId))
        {
            return false;
        }

        bool grantExists;
        bool removed = false;
        string? saveError = null;
        lock (_storeGate)
        {
            _grants.Load();
            grantExists = _grants.Find(clientId) is not null;
            if (grantExists)
            {
                removed = _grants.TryRevoke(clientId, out saveError);
            }
        }

        bool hasLiveSession;
        lock (_gate)
        {
            hasLiveSession = _pending.Values.Any(pending =>
                    string.Equals(pending.ClientId, clientId, StringComparison.Ordinal))
                || _sessions.Values.Any(session =>
                    string.Equals(session.ClientId, clientId, StringComparison.Ordinal));
        }

        if (!grantExists && !hasLiveSession)
        {
            return false;
        }

        if (removed)
        {
            lock (_gate)
            {
                ClearPersistErrorLocked();
            }
        }
        else if (saveError is not null)
        {
            lock (_gate)
            {
                SetPersistErrorLocked("grant save failed: " + saveError);
            }
        }

        List<ClientSession> affected = new();
        List<PendingApproval> orphanedPending = new();
        List<(ClientSession Session, string RequestId)> outgoing = new();
        lock (_gate)
        {
            _denyCooldowns.Remove(clientId);
            foreach (var pair in _pending.ToArray())
            {
                if (string.Equals(pair.Value.ClientId, clientId, StringComparison.Ordinal))
                {
                    _pending.Remove(pair.Key);
                    pair.Value.Session.PendingRequestId = null;
                    orphanedPending.Add(pair.Value);
                    outgoing.Add((pair.Value.Session, pair.Key));
                }
            }

            foreach (var session in _sessions.Values.ToArray())
            {
                if (!string.Equals(session.ClientId, clientId, StringComparison.Ordinal))
                {
                    continue;
                }

                affected.Add(session);
                _sessions.Remove(session.ConnectionId);
                if (_clientSessions.TryGetValue(clientId, out var owner) && ReferenceEquals(owner, session))
                {
                    _clientSessions.Remove(clientId);
                }

                // An auto-approved session has no pending or last request id; a fresh id is
                // generated so the client still gets exactly one approval.result false revoked.
                var requestId = session.PendingRequestId ?? session.LastRequestId ?? Guid.NewGuid().ToString("N");
                if (!outgoing.Exists(item => ReferenceEquals(item.Session, session)))
                {
                    outgoing.Add((session, requestId));
                }

                session.PendingRequestId = null;
                session.HasLease = false;
                session.Coalesced = null;
                session.ApplyEpoch++;
            }
        }

        // Waits on the per-clientId gate, so an apply already in flight for the revoked
        // client finishes (and is discarded by the epoch bump) before the host state is
        // released. The release is owner-checked: a state already released by the in-flight
        // apply's inline release is not released a second time, and a state owned by another
        // session is left alone.
        foreach (var session in affected)
        {
            await ReleaseHostStateAsync(session).ConfigureAwait(false);
        }

        foreach (var item in outgoing)
        {
            await SendAsync(
                item.Session,
                IntegrationWireMessage.ApprovalResultDenied(item.RequestId, ApprovalReasons.Revoked))
                .ConfigureAwait(false);
        }

        foreach (var session in affected)
        {
            await CloseConnectionAsync(session).ConfigureAwait(false);
        }

        foreach (var item in orphanedPending)
        {
            if (!affected.Exists(session => ReferenceEquals(session, item.Session)))
            {
                await CloseConnectionAsync(item.Session).ConfigureAwait(false);
            }
        }

        RaiseChanged();
        return true;
    }

    /// <summary>Sets the executable or process name the target-process gate waits for.</summary>
    public void SetTargetProcess(string? targetProcess)
    {
        lock (_gate)
        {
            _targetProcess = (targetProcess ?? string.Empty).Trim();
        }

        EvaluateGate();
        RaiseChanged();
    }

    /// <summary>
    /// Called by the host after emulation, translation, slot or latch state changes. Releases
    /// contributed state when the selected slot, slot count, emulation or pause state moved,
    /// and pushes <c>bridge.status</c> to every approved client when any field changed.
    /// </summary>
    public void NotifyHostStateChanged()
    {
        var snapshot = ReadSnapshot();
        List<ClientSession>? released = null;
        bool changed;
        lock (_gate)
        {
            var slotsChanged = snapshot.SelectedSlot != _lastSelectedSlot || snapshot.SlotCount != _lastSlotCount;
            var stopped = !snapshot.EmulationRunning || snapshot.TranslationPaused;
            changed = slotsChanged
                || stopped
                || snapshot.EmulationRunning != _lastEmulationRunning
                || snapshot.TranslationPaused != _lastTranslationPaused;
            _lastSelectedSlot = snapshot.SelectedSlot;
            _lastSlotCount = snapshot.SlotCount;
            _lastEmulationRunning = snapshot.EmulationRunning;
            _lastTranslationPaused = snapshot.TranslationPaused;
            if (slotsChanged || stopped)
            {
                released = ReleaseAllAppliedLocked();
            }
        }

        if (!changed)
        {
            return;
        }

        if (released is not null)
        {
            foreach (var session in released)
            {
                RequestHostStateRelease(session);
            }
        }

        PushStatusToApproved();
        RaiseChanged();
    }

    /// <summary>
    /// Releases the bridge resources; safe to call more than once. The disable work runs off
    /// the calling thread and is awaited for a bounded time so a UI thread cannot deadlock.
    /// </summary>
    public void Dispose()
    {
        try
        {
            GetOrStartDisposeTask().Wait(TimeSpan.FromSeconds(5));
        }
        catch (Exception)
        {
        }
    }

    /// <summary>Disposes the bridge asynchronously; safe to call more than once.</summary>
    public async ValueTask DisposeAsync()
    {
        try
        {
            await GetOrStartDisposeTask().ConfigureAwait(false);
        }
        catch (Exception)
        {
        }
    }

    /// <summary>
    /// Returns the single disposal task, creating it on first use. Both <see cref="Dispose"/>
    /// and <see cref="DisposeAsync"/> await the same task, so a dispose that outlives the
    /// synchronous 5 s wait is still awaited by a later <see cref="DisposeAsync"/>. The task
    /// completes before the disposal <see cref="Changed"/> notification is raised (from a
    /// continuation), so a Changed handler may call Dispose/DisposeAsync without waiting on
    /// the task that is invoking it.
    /// </summary>
    private Task<bool> GetOrStartDisposeTask()
    {
        lock (_disposeLock)
        {
            if (_disposeTask is null)
            {
                lock (_gate)
                {
                    _disposed = true;
                }

                var task = Task.Run(DisposeCoreAsync);
                _disposeTask = task;
                _ = task.ContinueWith(
                    completed =>
                    {
                        if (completed.IsCompletedSuccessfully && completed.Result)
                        {
                            RaiseChanged();
                        }
                    },
                    CancellationToken.None,
                    TaskContinuationOptions.RunContinuationsAsynchronously,
                    TaskScheduler.Default);
            }

            return _disposeTask;
        }
    }

    private async Task<bool> DisposeCoreAsync()
    {
        bool changed = false;
        try
        {
            // Disposal bypasses the lifecycle gate: an EnableAsync blocked inside
            // transport.StartAsync must not be able to hold shutdown hostage.
            changed = await DisableCoreAsync(includeStarting: true).ConfigureAwait(false);
        }
        catch (Exception)
        {
        }

        // A transport fault handler may still be resolving approvals, releasing host state
        // and closing connections. Wait for it so disposal (and the Changed raised after it)
        // does not complete under a running fault cleanup. Skipped when this dispose was
        // started from inside the fault handler itself (for example a Changed subscriber),
        // which would otherwise wait on its own caller.
        var faultTask = Volatile.Read(ref _activeFaultTask);
        if (faultTask is not null && !_inFaultHandler.Value)
        {
            try
            {
                await faultTask.ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
        }

        // A sweep pass started before disposal may still be releasing host state or applying a
        // coalesced frame. Wait for it so disposal (and the Changed raised after it) does not
        // complete under a running sweep. Skipped when this dispose was started from inside a
        // Changed subscriber raised by the sweep, which would otherwise wait on its own caller.
        var sweepTask = Volatile.Read(ref _pendingSweepTask);
        if (sweepTask is not null && !_inSweepHandler.Value)
        {
            try
            {
                await sweepTask.ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
        }

        Action<Exception>? handler;
        lock (_gate)
        {
            handler = _faultHandler;
            _faultHandler = null;
            DisposeTimersLocked();

            // No new sweep may start once disposed; drop a pending tick so a loop that is
            // still unwinding exits instead of running another pass.
            Volatile.Write(ref _sweepTickPending, 0);
        }

        if (handler is not null)
        {
            try
            {
                _transport.Faulted -= handler;
            }
            catch (Exception)
            {
            }
        }

        return changed;
    }

    private static void ValidateOptions(IntegrationBridgeOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.PipeName))
        {
            throw new ArgumentException("PipeName is required.", nameof(options));
        }

        if (string.IsNullOrWhiteSpace(options.GrantsFilePath))
        {
            throw new ArgumentException("GrantsFilePath is required.", nameof(options));
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(options.LeaseTtlMs, 1, nameof(options.LeaseTtlMs));
        ArgumentOutOfRangeException.ThrowIfLessThan(options.ApprovalTimeoutMs, 1, nameof(options.ApprovalTimeoutMs));
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxStateMessagesPerSecond, 1, nameof(options.MaxStateMessagesPerSecond));
        ArgumentOutOfRangeException.ThrowIfLessThan(options.StateBurst, 1, nameof(options.StateBurst));
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxConnections, 1, nameof(options.MaxConnections));
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxApprovalPending, 1, nameof(options.MaxApprovalPending));
        if (options.TargetProcessPollInterval <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "TargetProcessPollInterval must be positive.");
        }

        if (options.LeaseSweepInterval <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "LeaseSweepInterval must be positive.");
        }

        if (options.HelloTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "HelloTimeout must be positive.");
        }

        if (options.DenyCooldown < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "DenyCooldown must not be negative.");
        }

        if (options.LastSeenPersistInterval <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "LastSeenPersistInterval must be positive.");
        }
    }

    // ---- accept + read loop -------------------------------------------------------------

    private async Task HandleConnectionAsync(IExternalInputConnection connection, CancellationToken stopToken)
    {
        ClientSession? session = null;
        bool rejectDisabled = false;
        bool rejectFull = false;
        lock (_gate)
        {
            if (!_enabled && !_starting)
            {
                rejectDisabled = true;
            }
            else if (_sessions.Count >= _options.MaxConnections)
            {
                rejectFull = true;
            }
            else
            {
                session = new ClientSession(
                    ++_nextConnectionId,
                    connection,
                    _timeProvider.GetUtcNow(),
                    _options.StateBurst);
                _sessions.Add(session.ConnectionId, session);
            }
        }

        if (rejectDisabled || rejectFull)
        {
            var error = rejectDisabled
                ? IntegrationWireMessage.Error(ErrorCodes.BridgeDisabled, "integrations bridge is disabled.")
                : IntegrationWireMessage.Error(
                    ErrorCodes.TooManyConnections,
                    "host already has " + _options.MaxConnections + " connected clients.");
            await WriteRawAsync(connection, error).ConfigureAwait(false);
            await DisposeConnectionAsync(connection).ConfigureAwait(false);
            return;
        }

        var current = session!;
        current.HelloTimer = _timeProvider.CreateTimer(
            static state =>
            {
                var tuple = (Tuple<IntegrationBridgeService, ClientSession>)state!;
                tuple.Item1.OnHelloTimeout(tuple.Item2);
            },
            Tuple.Create(this, current),
            _options.HelloTimeout,
            Timeout.InfiniteTimeSpan);

        try
        {
            while (true)
            {
                string? line;
                try
                {
                    line = await connection.ReadLineAsync(IntegrationProtocol.MaxLineBytes, stopToken).ConfigureAwait(false);
                }
                catch (IntegrationLineTooLargeException)
                {
                    await SendAsync(
                        current,
                        IntegrationWireMessage.Error(
                            ErrorCodes.FrameTooLarge,
                            "line exceeds " + IntegrationProtocol.MaxLineBytes + " bytes."))
                        .ConfigureAwait(false);
                    break;
                }
                catch (InvalidDataException)
                {
                    await SendAsync(
                        current,
                        IntegrationWireMessage.Error(ErrorCodes.InvalidMessage, "line is not valid UTF-8."))
                        .ConfigureAwait(false);
                    break;
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException or TimeoutException)
                {
                    break;
                }

                if (line is null)
                {
                    break;
                }

                bool keepGoing;
                try
                {
                    keepGoing = await ProcessLineAsync(current, line).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    await SendAsync(
                        current,
                        IntegrationWireMessage.Error(ErrorCodes.InternalError, "unexpected host-side failure."))
                        .ConfigureAwait(false);
                    keepGoing = false;
                }

                if (!keepGoing)
                {
                    break;
                }
            }
        }
        finally
        {
            await CleanupSessionAsync(current).ConfigureAwait(false);
        }
    }

    private async Task CleanupSessionAsync(ClientSession session)
    {
        string? clientId;
        ClientOwnership? ownership = null;
        bool removed;
        lock (_gate)
        {
            removed = _sessions.Remove(session.ConnectionId);
            session.HelloTimer?.Dispose();
            session.HelloTimer = null;
            foreach (var pair in _pending.ToArray())
            {
                if (ReferenceEquals(pair.Value.Session, session))
                {
                    _pending.Remove(pair.Key);
                }
            }

            if (session.ClientId is not null
                && _clientSessions.TryGetValue(session.ClientId, out var owner)
                && ReferenceEquals(owner, session))
            {
                _clientSessions.Remove(session.ClientId);
            }

            clientId = session.ClientId;
            if (clientId is not null)
            {
                // Take the ownership reference in the same block that removes the session, so
                // the entry cannot be pruned between the removal and the release below.
                ownership = GetOwnershipLocked(clientId);
            }

            session.ApplyEpoch++;
            session.StateAppliedToHost = false;
            session.HasLease = false;
            session.Coalesced = null;
            session.PendingRequestId = null;
        }

        if (ownership is not null)
        {
            // Owner-checked release: a reconnect that has already applied its own state for
            // the same clientId keeps it, and a state another release path already undid is
            // not released twice.
            await ReleaseHostStateWithOwnershipAsync(ownership, clientId!, session).ConfigureAwait(false);
        }

        await DisposeConnectionAsync(session.Connection).ConfigureAwait(false);
        if (removed)
        {
            RaiseChanged();
        }
    }

    private void OnHelloTimeout(ClientSession session)
    {
        bool close;
        lock (_gate)
        {
            close = session.State == SessionState.AwaitingHello && _sessions.ContainsKey(session.ConnectionId);
        }

        if (close)
        {
            _ = DisposeConnectionAsync(session.Connection);
        }
    }

    // ---- message handling ---------------------------------------------------------------

    private async Task<bool> ProcessLineAsync(ClientSession session, string line)
    {
        var bytes = Encoding.UTF8.GetBytes(line);
        IntegrationWireMessage? message;
        IntegrationWireError? error;
        if (!IntegrationWireCodec.TryDecode(bytes, out message, out error))
        {
            var code = error?.Code ?? ErrorCodes.InvalidMessage;
            if (string.Equals(code, ErrorCodes.UnsupportedType, StringComparison.Ordinal))
            {
                await SendAsync(
                    session,
                    IntegrationWireMessage.Error(
                        ErrorCodes.UnsupportedType,
                        error?.Message ?? "unsupported message type.",
                        requestType: message?.Type))
                    .ConfigureAwait(false);
                return true;
            }

            await SendAsync(
                session,
                IntegrationWireMessage.Error(
                    ErrorCodes.InvalidMessage == code ? ErrorCodes.InvalidMessage : code,
                    error?.Message ?? "invalid message.",
                    requestType: message?.Type))
                .ConfigureAwait(false);
            return false;
        }

        var decoded = message!;
        var type = decoded.Type;
        if (!MessageTypes.IsClientToHost(type))
        {
            await SendAsync(
                session,
                IntegrationWireMessage.Error(
                    ErrorCodes.UnsupportedType,
                    "message type '" + IntegrationProtocol.BoundErrorMessage(type) + "' is not accepted from clients.",
                    requestType: type))
                .ConfigureAwait(false);
            return true;
        }

        if (string.Equals(type, MessageTypes.Hello, StringComparison.Ordinal))
        {
            return await HandleHelloAsync(session, decoded).ConfigureAwait(false);
        }

        SessionState state;
        lock (_gate)
        {
            state = session.State;
        }

        if (state == SessionState.AwaitingHello)
        {
            await SendAsync(
                session,
                IntegrationWireMessage.Error(
                    ErrorCodes.HelloRequired,
                    "hello is required before any other message.",
                    requestType: type))
                .ConfigureAwait(false);
            return false;
        }

        if (string.Equals(type, MessageTypes.Ping, StringComparison.Ordinal))
        {
            if (decoded.Id is null)
            {
                await SendAsync(
                    session,
                    IntegrationWireMessage.Error(
                        ErrorCodes.InvalidMessage,
                        "field 'id' is required for ping.",
                        requestType: MessageTypes.Ping))
                    .ConfigureAwait(false);
                return true;
            }

            await SendAsync(session, IntegrationWireMessage.Pong(decoded.Id.Value)).ConfigureAwait(false);
            return true;
        }

        if (state == SessionState.AwaitingApproval)
        {
            await SendAsync(
                session,
                IntegrationWireMessage.Error(
                    ErrorCodes.CapabilityRequired,
                    "approval pending.",
                    requestType: type))
                .ConfigureAwait(false);
            return true;
        }

        switch (type)
        {
            case MessageTypes.StateSet:
                return await HandleStateSetAsync(session, decoded).ConfigureAwait(false);
            case MessageTypes.StateRelease:
                return await HandleStateReleaseAsync(session).ConfigureAwait(false);
            case MessageTypes.StateGet:
                return await HandleStateGetAsync(session, decoded).ConfigureAwait(false);
            case MessageTypes.CapabilitiesRequest:
                return await HandleCapabilitiesRequestAsync(session, decoded).ConfigureAwait(false);
            default:
                await SendAsync(
                    session,
                    IntegrationWireMessage.Error(
                        ErrorCodes.UnsupportedType,
                        "unsupported message type.",
                        requestType: type))
                    .ConfigureAwait(false);
                return true;
        }
    }

    private async Task<bool> HandleHelloAsync(ClientSession session, IntegrationWireMessage message)
    {
        SessionState state;
        lock (_gate)
        {
            state = session.State;
        }

        if (state != SessionState.AwaitingHello)
        {
            await SendAsync(
                session,
                IntegrationWireMessage.Error(
                    ErrorCodes.InvalidMessage,
                    "duplicate hello.",
                    requestType: MessageTypes.Hello))
                .ConfigureAwait(false);
            return false;
        }

        if (!IntegrationProtocol.IsValidProtocolVersion(message.ProtocolVersion))
        {
            await SendAsync(
                session,
                IntegrationWireMessage.Error(
                    ErrorCodes.ProtocolVersion,
                    "protocolVersion must equal " + IntegrationProtocol.ProtocolVersion + ".",
                    requestType: MessageTypes.Hello))
                .ConfigureAwait(false);
            return false;
        }

        var clientId = message.ClientId;
        if (!IntegrationProtocol.IsValidClientId(clientId))
        {
            await SendAsync(
                session,
                IntegrationWireMessage.Error(
                    ErrorCodes.InvalidClientId,
                    "clientId does not match the required pattern.",
                    requestType: MessageTypes.Hello))
                .ConfigureAwait(false);
            return false;
        }

        if (!IntegrationProtocol.IsValidClientName(message.ClientName))
        {
            await SendAsync(
                session,
                IntegrationWireMessage.Error(
                    ErrorCodes.InvalidMessage,
                    "clientName is invalid.",
                    requestType: MessageTypes.Hello))
                .ConfigureAwait(false);
            return false;
        }

        if (!IntegrationProtocol.IsValidClientVersion(message.ClientVersion))
        {
            await SendAsync(
                session,
                IntegrationWireMessage.Error(
                    ErrorCodes.InvalidMessage,
                    "clientVersion is invalid.",
                    requestType: MessageTypes.Hello))
                .ConfigureAwait(false);
            return false;
        }

        if (!TryValidateRequestedCapabilities(message.Capabilities, out var requested, out var capabilityError))
        {
            await SendAsync(
                session,
                IntegrationWireMessage.Error(ErrorCodes.InvalidCapability, capabilityError, requestType: MessageTypes.Hello))
                .ConfigureAwait(false);
            return false;
        }

        // Identity binding: the transport resolves the peer executable before the connection
        // callback runs. Fail closed when it could not (the grant on disk is never consulted
        // for an unidentified process).
        var identity = session.Connection.ClientIdentity;
        if (identity is null)
        {
            await SendAsync(
                session,
                IntegrationWireMessage.Error(
                    ErrorCodes.IdentityUnavailable,
                    "client process identity could not be resolved.",
                    requestType: MessageTypes.Hello))
                .ConfigureAwait(false);
            return false;
        }

        var sessionScoped = _options.IsSessionScopedClientId(clientId);
        IntegrationGrantEntry? grant = null;
        if (!sessionScoped)
        {
            lock (_storeGate)
            {
                _grants.Load();
                grant = _grants.Find(clientId!);
            }
        }

        // A stored grant only auto-approves hello when it is bound to the same executable and
        // the client is not session-scoped. Session-scoped clients always require a fresh
        // approval, and legacy or differently-bound grants never auto-approve either.
        var alreadyGranted = !sessionScoped
            && grant?.ClientIdentity is not null
            && grant.ClientIdentity.Matches(identity)
            ? IntegrationCapabilities.Canonicalize(grant.Capabilities)
            : Array.Empty<string>();
        var missing = requested.Where(capability => !IsSatisfied(alreadyGranted, capability)).ToArray();

        List<ClientSession> superseded = new();
        PendingApproval? newPending = null;
        bool tooMany = false;
        bool cooldown = false;
        string? cooldownRequestId = null;
        var now = _timeProvider.GetUtcNow();
        lock (_gate)
        {
            var others = _sessions.Values
                .Where(other => !ReferenceEquals(other, session)
                    && string.Equals(other.ClientId, clientId, StringComparison.Ordinal))
                .ToArray();

            session.ClientId = clientId;
            session.ClientName = message.ClientName;
            session.ClientIdentity = identity;
            session.SessionId = Guid.NewGuid().ToString("N");

            if (missing.Length == 0)
            {
                // A reconnecting approved client supersedes every older session for the same
                // client id (approved owner or pending newcomer) immediately.
                foreach (var other in others)
                {
                    superseded.Add(DetachOwnerLocked(other));
                }

                session.State = SessionState.Approved;
                session.GrantedCapabilities = alreadyGranted;
                session.LastControls = null;
                session.HasLease = false;
                session.LastAppliedSeq = 0;
                session.Coalesced = null;
                _clientSessions[clientId!] = session;
                _denyCooldowns.Remove(clientId!);
            }
            else
            {
                session.GrantedCapabilities = Array.Empty<string>();
                if (_denyCooldowns.TryGetValue(clientId!, out var cooldownUntil) && cooldownUntil > now)
                {
                    // Post-denial cooldown: answer with an immediate denial without creating a
                    // pending request and without disturbing any existing connection.
                    cooldown = true;
                    cooldownRequestId = Guid.NewGuid().ToString("N");
                    _approvalsDenied++;
                }
                else
                {
                    // A newcomer waiting for approval replaces other pending connections of the
                    // same client id, but an approved owner keeps running until the user
                    // actually approves the newcomer.
                    foreach (var other in others)
                    {
                        if (other.State == SessionState.AwaitingApproval)
                        {
                            superseded.Add(DetachOwnerLocked(other));
                        }
                    }

                    if (_pending.Count >= _options.MaxApprovalPending)
                    {
                        tooMany = true;
                    }
                    else
                    {
                        var requestId = Guid.NewGuid().ToString("N");
                        newPending = new PendingApproval(
                            session,
                            requestId,
                            clientId!,
                            message.ClientName ?? clientId!,
                            requested,
                            alreadyGranted,
                            now,
                            now + TimeSpan.FromMilliseconds(_options.ApprovalTimeoutMs),
                            identity);
                        session.State = SessionState.AwaitingApproval;
                        session.PendingRequestId = requestId;
                        session.LastRequestId = requestId;
                        _pending.Add(requestId, newPending);
                        var hasApprovedOwner = others.Any(other => other.State == SessionState.Approved);
                        if (!hasApprovedOwner)
                        {
                            _clientSessions[clientId!] = session;
                        }
                    }
                }
            }
        }

        foreach (var old in superseded)
        {
            await FinishSupersededAsync(old).ConfigureAwait(false);
        }

        // The connection's read loop awaits this method before reading the next line, so no
        // state.set from this session can be processed before hello.ok is sent. A revoke that
        // removed the session while superseded connections were draining still wins here.
        bool stillCurrent;
        lock (_gate)
        {
            stillCurrent = IsCurrentSessionLocked(session)
                && string.Equals(session.ClientId, clientId, StringComparison.Ordinal);
        }

        if (!stillCurrent)
        {
            return false;
        }

        if (cooldown)
        {
            await SendAsync(
                session,
                IntegrationWireMessage.ApprovalResultDenied(cooldownRequestId!, ApprovalReasons.Denied))
                .ConfigureAwait(false);
            RaiseChanged();
            return false;
        }

        if (missing.Length == 0)
        {
            session.HelloTimer?.Dispose();
            session.HelloTimer = null;
            var helloOk = BuildHelloOk(session);
            await SendAsync(session, helloOk).ConfigureAwait(false);
            lock (_gate)
            {
                session.Handshaken = true;
            }

            RaiseChanged();
            return true;
        }

        if (tooMany)
        {
            await SendAsync(
                session,
                IntegrationWireMessage.Error(
                    ErrorCodes.TooManyConnections,
                    "too many pending approval requests.",
                    requestType: MessageTypes.Hello))
                .ConfigureAwait(false);
            return false;
        }

        if (newPending is not null)
        {
            await SendAsync(
                session,
                IntegrationWireMessage.ApprovalPending(
                    newPending.ClientId,
                    newPending.RequestId,
                    newPending.RequestedCapabilities,
                    newPending.AlreadyGranted))
                .ConfigureAwait(false);
        }

        RaiseChanged();
        return true;
    }

    private async Task<bool> HandleCapabilitiesRequestAsync(ClientSession session, IntegrationWireMessage message)
    {
        if (!TryValidateRequestedCapabilities(message.Capabilities, out var requested, out var capabilityError))
        {
            await SendAsync(
                session,
                IntegrationWireMessage.Error(
                    ErrorCodes.InvalidCapability,
                    capabilityError,
                    requestType: MessageTypes.CapabilitiesRequest))
                .ConfigureAwait(false);
            return true;
        }

        IReadOnlyList<string> existing;
        string? clientId;
        IntegrationClientIdentity? identity;
        lock (_gate)
        {
            existing = session.GrantedCapabilities;
            clientId = session.ClientId;
            identity = session.ClientIdentity;
        }

        var missing = requested.Where(capability => !IsSatisfied(existing, capability)).ToArray();
        if (missing.Length == 0)
        {
            await SendAsync(
                session,
                IntegrationWireMessage.ApprovalResultApproved(Guid.NewGuid().ToString("N"), existing))
                .ConfigureAwait(false);
            return true;
        }

        if (identity is null || string.IsNullOrEmpty(clientId))
        {
            // Unreachable for an approved session: hello fails closed without a resolved
            // identity. Never create an approval request that is not bound to an executable.
            await SendAsync(
                session,
                IntegrationWireMessage.Error(
                    ErrorCodes.IdentityUnavailable,
                    "client process identity could not be resolved.",
                    requestType: MessageTypes.CapabilitiesRequest))
                .ConfigureAwait(false);
            return true;
        }

        PendingApproval? supersededPending = null;
        PendingApproval? newPending = null;
        bool tooMany = false;
        bool cooldown = false;
        string? cooldownRequestId = null;
        lock (_gate)
        {
            var now = _timeProvider.GetUtcNow();
            if (_denyCooldowns.TryGetValue(clientId, out var cooldownUntil) && cooldownUntil > now)
            {
                // Post-denial cooldown: answer with an immediate denial without superseding a
                // pending request or scheduling a new one; the approved session stays open.
                cooldown = true;
                cooldownRequestId = Guid.NewGuid().ToString("N");
                _approvalsDenied++;
            }
            else
            {
                if (session.PendingRequestId is not null
                    && _pending.Remove(session.PendingRequestId, out var previous))
                {
                    supersededPending = previous;
                    session.PendingRequestId = null;
                }

                if (_pending.Count >= _options.MaxApprovalPending)
                {
                    tooMany = true;
                }
                else
                {
                    var requestId = Guid.NewGuid().ToString("N");
                    newPending = new PendingApproval(
                        session,
                        requestId,
                        clientId,
                        session.ClientName ?? clientId,
                        requested,
                        existing,
                        now,
                        now + TimeSpan.FromMilliseconds(_options.ApprovalTimeoutMs),
                        identity);
                    session.PendingRequestId = requestId;
                    session.LastRequestId = requestId;
                    _pending.Add(requestId, newPending);
                }
            }
        }

        if (cooldown)
        {
            await SendAsync(
                session,
                IntegrationWireMessage.ApprovalResultDenied(cooldownRequestId!, ApprovalReasons.Denied))
                .ConfigureAwait(false);
            RaiseChanged();
            return true;
        }

        if (tooMany)
        {
            await SendAsync(
                session,
                IntegrationWireMessage.Error(
                    ErrorCodes.TooManyConnections,
                    "too many pending approval requests.",
                    requestType: MessageTypes.CapabilitiesRequest))
                .ConfigureAwait(false);
            return true;
        }

        if (supersededPending is not null)
        {
            await SendAsync(
                session,
                IntegrationWireMessage.ApprovalResultDenied(supersededPending.RequestId, ApprovalReasons.Superseded))
                .ConfigureAwait(false);
        }

        if (newPending is not null)
        {
            await SendAsync(
                session,
                IntegrationWireMessage.ApprovalPending(
                    newPending.ClientId,
                    newPending.RequestId,
                    newPending.RequestedCapabilities,
                    newPending.AlreadyGranted))
                .ConfigureAwait(false);
        }

        RaiseChanged();
        return true;
    }

    private async Task<bool> HandleStateSetAsync(ClientSession session, IntegrationWireMessage message)
    {
        var seq = message.Seq;
        if (seq is null)
        {
            await SendAsync(
                session,
                IntegrationWireMessage.Error(
                    ErrorCodes.InvalidMessage,
                    "seq is required.",
                    seq,
                    MessageTypes.StateSet))
                .ConfigureAwait(false);
            return true;
        }

        if (seq.Value < 1)
        {
            await SendAsync(
                session,
                IntegrationWireMessage.Error(
                    ErrorCodes.InvalidState,
                    "state.set seq must be 1 or greater.",
                    seq,
                    MessageTypes.StateSet))
                .ConfigureAwait(false);
            return true;
        }

        var sequence = seq.Value;
        IReadOnlyList<string> caps;
        lock (_gate)
        {
            caps = session.GrantedCapabilities;
        }

        if (!IntegrationCapabilities.HasWriteAccess(caps))
        {
            await SendAsync(
                session,
                IntegrationWireMessage.Error(
                    ErrorCodes.CapabilityRequired,
                    "a write capability is required for state.set.",
                    sequence,
                    MessageTypes.StateSet))
                .ConfigureAwait(false);
            return true;
        }

        var validation = IntegrationControls.Validate(caps, message.Controls);
        if (!validation.IsValid)
        {
            lock (_gate)
            {
                _rejectedStateFrames++;
            }

            await SendAsync(
                session,
                IntegrationWireMessage.Error(
                    validation.ErrorCode ?? ErrorCodes.InvalidState,
                    validation.Message ?? "state rejected.",
                    sequence,
                    MessageTypes.StateSet))
                .ConfigureAwait(false);
            RaiseChanged();
            return true;
        }

        var controls = CopyControls(message.Controls);
        var now = _timeProvider.GetUtcNow();
        var accepted = false;
        var sendRateLimited = false;
        string? clientId;
        long epoch;
        lock (_gate)
        {
            clientId = session.ClientId;
            epoch = session.ApplyEpoch;
            var stale = sequence <= session.LastAppliedSeq
                || (session.Coalesced is { } queued && sequence <= queued.Seq);
            if (stale)
            {
                // Already applied or replaced by a newer queued frame; drop silently.
                _coalescedFrames++;
            }
            else if (session.Bucket.TryConsume(now, _options.MaxStateMessagesPerSecond, _options.StateBurst))
            {
                accepted = true;
                session.Coalesced = null;
                session.ConsecutiveRateLimited = 0;
            }
            else
            {
                session.Coalesced = (sequence, controls);
                session.ConsecutiveRateLimited++;
                _coalescedFrames++;
                if (session.ConsecutiveRateLimited > RateLimitedErrorFactor * _options.StateBurst)
                {
                    session.ConsecutiveRateLimited = 0;
                    sendRateLimited = true;
                }
            }
        }

        if (sendRateLimited)
        {
            await SendAsync(
                session,
                IntegrationWireMessage.Error(
                    ErrorCodes.RateLimited,
                    "state message rate limit exceeded; excess frames are coalesced.",
                    sequence,
                    MessageTypes.StateSet))
                .ConfigureAwait(false);
        }

        if (clientId is not null)
        {
            TouchLastSeen(clientId, now);
        }

        if (accepted)
        {
            await ApplyPendingAsync(session, sequence, controls, epoch).ConfigureAwait(false);
            RaiseChanged();
        }

        return true;
    }

    private bool IsCurrentSessionLocked(ClientSession session) =>
        _sessions.TryGetValue(session.ConnectionId, out var current) && ReferenceEquals(current, session);

    /// <summary>
    /// Applies one staged frame to the host. Host applies and host releases are serialised
    /// per <c>clientId</c> by <see cref="ClientOwnership"/>: the read loop, the lease sweep,
    /// supersede/revoke, disable, fault and the gate/lease release paths all take the same
    /// client gate, so a late apply from a released session can never overwrite a newer
    /// session's state or release it. The host call records the session as
    /// <see cref="ClientOwnership.HostStateOwner"/>; every release path is owner-checked, so
    /// each state that reached the host is released exactly once and no release can wipe a
    /// state another session applied. Sequence, lease and counters are committed only after
    /// the host reports success, and only if the session, its epoch and the gate are still
    /// eligible. The client gate is held across the host call and any post-apply inline
    /// release, so no release path can interleave between them.
    /// </summary>
    private async Task ApplyPendingAsync(
        ClientSession session,
        long seq,
        IReadOnlyDictionary<string, double> controls,
        long epoch)
    {
        string? clientId;
        ClientOwnership ownership;
        lock (_gate)
        {
            clientId = session.ClientId;
            if (clientId is null)
            {
                return;
            }

            ownership = GetOwnershipLocked(clientId);
        }

        IntegrationWireMessage? applyError = null;
        await ownership.HostGate.WaitAsync().ConfigureAwait(false);
        try
        {
            bool applyToHost;
            IReadOnlyCollection<string> caps;
            lock (_gate)
            {
                if (!_enabled
                    || !IsCurrentSessionLocked(session)
                    || !string.Equals(session.ClientId, clientId, StringComparison.Ordinal)
                    || epoch != session.ApplyEpoch
                    || seq <= session.LastAppliedSeq)
                {
                    return;
                }

                applyToHost = _gateOpen;
                caps = session.GrantedCapabilities;
                if (!applyToHost)
                {
                    CommitAcceptedFrameLocked(session, seq, controls, _timeProvider.GetUtcNow(), applied: false);
                }
            }

            if (!applyToHost)
            {
                return;
            }

            IntegrationApplyResult result;
            try
            {
                result = _host.ApplyContributorState(clientId, caps, controls);
            }
            catch (Exception ex)
            {
                result = IntegrationApplyResult.Fail(ErrorCodes.InternalError, "host apply failed: " + ex.Message);
            }

            if (!result.Applied)
            {
                lock (_gate)
                {
                    _rejectedStateFrames++;
                }

                // The error reply is sent after the client gate is released; the read loop
                // processes this session's lines sequentially, so ordering is unchanged.
                applyError = IntegrationWireMessage.Error(
                    result.ErrorCode ?? ErrorCodes.InternalError,
                    result.Message ?? "state apply failed.",
                    seq,
                    MessageTypes.StateSet);
            }
            else
            {
                bool releaseNeeded;
                lock (_gate)
                {
                    // The host now holds this apply's state, whatever happens to the session.
                    // Recording the owner here (under the client gate) is what makes the
                    // release below and every other release path exact-once.
                    ownership.HostStateOwner = session;

                    var stillAttached = _enabled
                        && IsCurrentSessionLocked(session)
                        && string.Equals(session.ClientId, clientId, StringComparison.Ordinal);
                    var epochValid = epoch == session.ApplyEpoch;
                    var newerSequence = seq > session.LastAppliedSeq;
                    if (stillAttached && epochValid && _gateOpen && newerSequence)
                    {
                        CommitAcceptedFrameLocked(session, seq, controls, _timeProvider.GetUtcNow(), applied: true);
                        releaseNeeded = false;
                    }
                    else if (stillAttached && newerSequence && !_gateOpen
                        && session.ApplyEpoch == session.GateClosedEpoch
                        && epoch == session.GateClosedEpoch - 1)
                    {
                        // The gate closed while the host call was in flight and nothing else
                        // invalidated the session since: the frame is accepted without host
                        // state or a lease and the just-applied state is released inline
                        // below. A bump from any other path (lease expiry, stop/pause/slot
                        // change, release, revoke, supersede) makes the epoch mismatch and
                        // sends the frame to the discard branch instead.
                        CommitAcceptedFrameLocked(session, seq, controls, _timeProvider.GetUtcNow(), applied: false);
                        releaseNeeded = true;
                    }
                    else
                    {
                        // Detached, disabled, or invalidated by another release path (lease
                        // expiry, stop/pause/slot change, revoke, supersede) while the host
                        // call was in flight. The apply is discarded and undone; no sequence,
                        // lease or applied flag is committed.
                        releaseNeeded = true;
                    }
                }

                if (releaseNeeded)
                {
                    // Still under the client gate, so this session is the owner of the state
                    // the host just took; the release clears the owner so any queued or
                    // later release path is a no-op.
                    ReleaseOwnedHostState(ownership, clientId, session);
                }
            }
        }
        finally
        {
            ownership.HostGate.Release();
            ReleaseOwnershipReference(ownership, clientId);
        }

        if (applyError is not null)
        {
            await SendAsync(session, applyError).ConfigureAwait(false);
        }
    }

    private async Task<bool> HandleStateReleaseAsync(ClientSession session)
    {
        string? clientId;
        ClientOwnership? ownership = null;
        lock (_gate)
        {
            clientId = session.ClientId;
            if (clientId is not null)
            {
                ownership = GetOwnershipLocked(clientId);
            }
        }

        if (ownership is null)
        {
            lock (_gate)
            {
                session.ApplyEpoch++;
                session.StateAppliedToHost = false;
                session.HasLease = false;
                session.LastControls = null;
                session.Coalesced = null;
            }

            RaiseChanged();
            return true;
        }

        await ownership.HostGate.WaitAsync().ConfigureAwait(false);
        try
        {
            lock (_gate)
            {
                session.ApplyEpoch++;
                session.StateAppliedToHost = false;
                session.HasLease = false;
                session.LastControls = null;
                session.Coalesced = null;
            }

            // Owner-checked: releases only host state this session applied and still owns.
            ReleaseOwnedHostState(ownership, clientId!, session);
        }
        finally
        {
            ownership.HostGate.Release();
            ReleaseOwnershipReference(ownership, clientId!);
        }

        RaiseChanged();
        return true;
    }

    private async Task<bool> HandleStateGetAsync(ClientSession session, IntegrationWireMessage message)
    {
        if (message.Id is null)
        {
            await SendAsync(
                session,
                IntegrationWireMessage.Error(
                    ErrorCodes.InvalidMessage,
                    "field 'id' is required for state.get.",
                    requestType: MessageTypes.StateGet))
                .ConfigureAwait(false);
            return true;
        }

        IReadOnlyList<string> caps;
        bool enabled;
        bool gateOpen;
        lock (_gate)
        {
            caps = session.GrantedCapabilities;
            enabled = _enabled;
            gateOpen = _gateOpen;
        }

        if (!caps.Contains(Capabilities.StateRead))
        {
            await SendAsync(
                session,
                IntegrationWireMessage.Error(
                    ErrorCodes.CapabilityRequired,
                    "state.get requires the state.read capability.",
                    requestType: MessageTypes.StateGet))
                .ConfigureAwait(false);
            return true;
        }

        var snapshot = ReadSnapshot();
        await SendAsync(
            session,
            IntegrationWireMessage.StateResult(
                message.Id.Value,
                applied: true,
                seq: null,
                bridgeEnabled: enabled,
                emulationRunning: snapshot.EmulationRunning,
                translationPaused: snapshot.TranslationPaused,
                latchedSlot: snapshot.LatchedSlot,
                selectedSlot: snapshot.SelectedSlot,
                slotCount: snapshot.SlotCount,
                targetProcessGateOpen: gateOpen,
                grantedCapabilities: caps))
            .ConfigureAwait(false);
        return true;
    }

    // ---- timers -------------------------------------------------------------------------

    private void OnSweepTimer()
    {
        // Timer callbacks must never block on async work (sync-over-async can deadlock a UI
        // thread or stall the TimeProvider). Single-flight, but ticks are coalesced rather
        // than dropped: a tick that arrives while a sweep is running sets the pending flag so
        // the loop runs another pass after the current one. Dropping ticks loses deadlines
        // that fell between the running sweep's snapshot and the next tick (with a fake time
        // provider there is no next tick at all). A tick that races disposal is dropped.
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }
        }

        Volatile.Write(ref _sweepTickPending, 1);
        StartSweepIfIdle();
    }

    private void StartSweepIfIdle()
    {
        // The disposed check and the task publication share the bridge gate with the dispose
        // flag, so DisposeCoreAsync either sees the published task or no task is started.
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            if (Interlocked.CompareExchange(ref _sweepInFlight, 1, 0) != 0)
            {
                return;
            }

            var task = Task.Run(SweepLoopAsync);
            Volatile.Write(ref _pendingSweepTask, task);
        }
    }

    private async Task SweepLoopAsync()
    {
        try
        {
            // Consume the pending flag before each pass, so a tick that arrives while the
            // pass runs is seen by the next exchange or by the finally re-check.
            while (Interlocked.Exchange(ref _sweepTickPending, 0) != 0)
            {
                try
                {
                    await RunSweepAsync().ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // A sweep failure must never escape a timer callback.
                }
            }
        }
        finally
        {
            Volatile.Write(ref _sweepInFlight, 0);
            if (Volatile.Read(ref _sweepTickPending) != 0)
            {
                // A tick landed after the loop's last exchange and before _sweepInFlight was
                // cleared. Start a new task here; StartSweepIfIdle publishes it to
                // PendingSweepTask synchronously before this task completes.
                StartSweepIfIdle();
            }
        }
    }

    /// <summary>Completes when the most recent sweep task has finished (tests only).</summary>
    internal Task PendingSweepTask => Volatile.Read(ref _pendingSweepTask) ?? Task.CompletedTask;

    private async Task RunSweepAsync()
    {
        var now = _timeProvider.GetUtcNow();
        List<ClientSession> releases = new();
        List<(ClientSession Session, long Seq, IReadOnlyDictionary<string, double> Controls, long Epoch)> applies = new();
        List<(ClientSession Session, string RequestId)> denied = new();
        List<ClientSession> closeAfterDeny = new();
        bool statusChanged = false;
        bool changed = false;

        lock (_gate)
        {
            if (!_enabled || _disposed)
            {
                return;
            }

            foreach (var session in _sessions.Values.ToArray())
            {
                if (session.State == SessionState.Approved)
                {
                    if (session.PendingRequestId is not null
                        && _pending.TryGetValue(session.PendingRequestId, out var pending)
                        && pending.DeadlineUtc <= now)
                    {
                        _pending.Remove(pending.RequestId);
                        session.PendingRequestId = null;
                        _approvalsDenied++;
                        denied.Add((session, pending.RequestId));
                        changed = true;
                    }

                    if (session.HasLease && session.LeaseExpiresAt <= now)
                    {
                        session.HasLease = false;
                        session.LastControls = null;

                        // Invalidate any apply already in flight for this session, even when
                        // nothing was marked applied yet.
                        session.ApplyEpoch++;
                        if (session.StateAppliedToHost)
                        {
                            session.StateAppliedToHost = false;
                            releases.Add(session);
                        }

                        _expiredLeases++;
                        statusChanged = true;
                        changed = true;
                    }

                    if (session.Coalesced is { } frame
                        && session.Bucket.TryConsume(now, _options.MaxStateMessagesPerSecond, _options.StateBurst))
                    {
                        session.Coalesced = null;
                        session.ConsecutiveRateLimited = 0;
                        applies.Add((session, frame.Seq, frame.Controls, session.ApplyEpoch));
                        changed = true;
                    }
                }
                else if (session.State == SessionState.AwaitingApproval)
                {
                    if (session.PendingRequestId is not null
                        && _pending.TryGetValue(session.PendingRequestId, out var pending)
                        && pending.DeadlineUtc <= now)
                    {
                        _pending.Remove(pending.RequestId);
                        session.PendingRequestId = null;
                        _approvalsDenied++;
                        denied.Add((session, pending.RequestId));
                        closeAfterDeny.Add(session);
                        changed = true;
                    }
                }
            }
        }

        foreach (var session in releases)
        {
            await ReleaseHostStateAsync(session).ConfigureAwait(false);
        }

        foreach (var item in applies)
        {
            await ApplyPendingAsync(item.Session, item.Seq, item.Controls, item.Epoch).ConfigureAwait(false);
        }

        foreach (var item in denied)
        {
            await SendAsync(
                item.Session,
                IntegrationWireMessage.ApprovalResultDenied(item.RequestId, ApprovalReasons.Timeout))
                .ConfigureAwait(false);
        }

        foreach (var session in closeAfterDeny)
        {
            await CloseConnectionAsync(session).ConfigureAwait(false);
        }

        if (statusChanged)
        {
            await PushStatusToApprovedAsync().ConfigureAwait(false);
        }

        if (changed)
        {
            bool disposed;
            lock (_gate)
            {
                disposed = _disposed;
            }

            // Disposal has already disabled the bridge and will raise its own Changed; a
            // sweep that was in flight when disposal began must not raise one after it.
            if (!disposed)
            {
                var outer = _inSweepHandler.Value;
                _inSweepHandler.Value = true;
                try
                {
                    RaiseChanged();
                }
                finally
                {
                    _inSweepHandler.Value = outer;
                }
            }
        }
    }

    private void OnPollTimer() => EvaluateGate();

    private void EvaluateGate()
    {
        bool open;
        try
        {
            open = EvaluateGateOpen();
        }
        catch (Exception)
        {
            // A process enumeration failure keeps the previous gate state.
            return;
        }

        List<ClientSession> releases = new();
        bool changed;
        bool closed;
        lock (_gate)
        {
            changed = open != _gateOpen;
            closed = changed && !open;
            Volatile.Write(ref _gateOpen, open);
            if (closed)
            {
                foreach (var session in _sessions.Values)
                {
                    // Bump every active session so an apply blocked in the host call is
                    // invalidated when it returns. The epoch reached by the gate close is
                    // recorded so the blocked apply can tell a gate-close invalidation from
                    // any other bump.
                    session.ApplyEpoch++;
                    session.GateClosedEpoch = session.ApplyEpoch;
                    if (session.StateAppliedToHost)
                    {
                        session.StateAppliedToHost = false;
                        session.HasLease = false;
                        session.LastControls = null;
                        releases.Add(session);
                    }
                }
            }
        }

        if (!changed)
        {
            return;
        }

        if (closed)
        {
            foreach (var session in releases)
            {
                RequestHostStateRelease(session);
            }
        }

        PushStatusToApproved();
        RaiseChanged();
    }

    private bool EvaluateGateOpen()
    {
        string target;
        lock (_gate)
        {
            target = _targetProcess;
        }

        if (string.IsNullOrEmpty(target))
        {
            return true;
        }

        var processes = _processSource.GetRunningProcesses();
        foreach (var process in processes)
        {
            if (MatchesTarget(process, target))
            {
                return true;
            }
        }

        return false;
    }

    private static bool MatchesTarget(RunningProcessInfo process, string target)
    {
        if (!string.IsNullOrEmpty(process.ExecutablePath)
            && string.Equals(process.ExecutablePath, target, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var fileName = Path.GetFileName(target);
        if (string.Equals(process.Name, target, StringComparison.OrdinalIgnoreCase)
            || string.Equals(process.Name, fileName, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            var baseName = fileName[..^4];
            if (string.Equals(process.Name, baseName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return string.Equals(process.Name + ".exe", fileName, StringComparison.OrdinalIgnoreCase);
    }

    // ---- helpers ------------------------------------------------------------------------

    private void CommitAcceptedFrameLocked(
        ClientSession session,
        long seq,
        IReadOnlyDictionary<string, double> controls,
        DateTimeOffset now,
        bool applied)
    {
        session.LastAppliedSeq = seq;
        session.Coalesced = null;
        session.ConsecutiveRateLimited = 0;
        _acceptedStateFrames++;
        if (applied)
        {
            session.HasLease = true;
            session.LeaseExpiresAt = now + TimeSpan.FromMilliseconds(_options.LeaseTtlMs);
            session.LastControls = controls;
            session.StateAppliedToHost = true;
        }
        else
        {
            session.HasLease = false;
            session.LastControls = null;
            session.StateAppliedToHost = false;
        }
    }

    private static Dictionary<string, double> CopyControls(IReadOnlyDictionary<string, double>? controls)
    {
        var copy = new Dictionary<string, double>(StringComparer.Ordinal);
        if (controls is null)
        {
            return copy;
        }

        foreach (var pair in controls)
        {
            copy[pair.Key] = pair.Value;
        }

        return copy;
    }

    private List<ClientSession> ReleaseAllAppliedLocked()
    {
        var released = new List<ClientSession>();
        foreach (var session in _sessions.Values)
        {
            // Every active session is invalidated, including one whose apply is still in
            // flight (not yet marked applied), so it cannot commit after a stop/pause/slot
            // change.
            session.ApplyEpoch++;
            if (session.StateAppliedToHost)
            {
                session.StateAppliedToHost = false;
                session.HasLease = false;
                session.LastControls = null;
                released.Add(session);
            }
        }

        return released;
    }

    /// <summary>
    /// Returns the per-clientId ownership entry and takes a reference on it. The reference
    /// must be dropped with <see cref="ReleaseOwnershipReference"/> once the caller no longer
    /// touches the entry, so an idle entry can be pruned without stranding a caller on a gate
    /// that is no longer in the dictionary.
    /// </summary>
    private ClientOwnership GetOwnershipLocked(string clientId)
    {
        if (!_clientOwners.TryGetValue(clientId, out var ownership))
        {
            ownership = new ClientOwnership();
            _clientOwners.Add(clientId, ownership);
        }

        ownership.InUse++;
        return ownership;
    }

    /// <summary>
    /// Drops a reference on an ownership entry. The entry is removed from the dictionary
    /// (and left to the GC; the semaphore is not disposed) when nothing holds a reference, no
    /// session uses the clientId and no host state is owned through it, so the dictionary does
    /// not grow with every distinct clientId that ever connected. An entry that still owns
    /// host state is retained even at zero references, so a later release (cleanup, deferred
    /// request, fault, revoke) finds the owner and can undo the applied state.
    /// </summary>
    private void ReleaseOwnershipReference(ClientOwnership ownership, string clientId)
    {
        lock (_gate)
        {
            ownership.InUse--;
            if (ownership.InUse == 0
                && ownership.HostStateOwner is null
                && !_clientSessions.ContainsKey(clientId)
                && !_sessions.Values.Any(session => string.Equals(session.ClientId, clientId, StringComparison.Ordinal)))
            {
                _clientOwners.Remove(clientId);
            }
        }
    }

    /// <summary>Gets the number of retained per-clientId ownership entries (tests only).</summary>
    internal int OwnershipCount
    {
        get
        {
            lock (_gate)
            {
                return _clientOwners.Count;
            }
        }
    }

    /// <summary>Gets the reference count on an ownership entry, or 0 when it is not retained (tests only).</summary>
    internal int OwnershipReferencesFor(string clientId)
    {
        lock (_gate)
        {
            return _clientOwners.TryGetValue(clientId, out var ownership) ? ownership.InUse : 0;
        }
    }

    /// <summary>
    /// Calls the host's release for <paramref name="clientId"/>. Returns true when the call
    /// returned (so the state is gone from the host) and false when the host threw (so the
    /// state may still be applied and the owner must be kept for a later retry). Exceptions
    /// are swallowed; host release failures never propagate.
    /// </summary>
    private bool CallHostRelease(string clientId)
    {
        try
        {
            _host.ReleaseContributorState(clientId);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Releases the host state for <paramref name="clientId"/> only when
    /// <paramref name="owner"/> is the session that applied it. The caller must hold
    /// <see cref="ClientOwnership.HostGate"/>. The owner is cleared only after the host call
    /// returned; a throwing host release keeps the owner so a later release path retries.
    /// </summary>
    private void ReleaseOwnedHostState(ClientOwnership ownership, string clientId, ClientSession owner)
    {
        if (!ReferenceEquals(ownership.HostStateOwner, owner))
        {
            return;
        }

        if (CallHostRelease(clientId))
        {
            ownership.HostStateOwner = null;
        }
    }

    /// <summary>
    /// Releases host state owned by <paramref name="session"/> on the per-clientId gate, so
    /// an apply already in flight finishes first and no apply can interleave with the
    /// release. The owner check makes the release a no-op when the session's state was
    /// already released (for example by an in-flight apply's inline release) or when a newer
    /// session for the same clientId now owns the host state. The ownership reference is taken
    /// before waiting and dropped only after the release completes.
    /// </summary>
    private async Task ReleaseHostStateAsync(ClientSession session)
    {
        var clientId = session.ClientId;
        if (clientId is null)
        {
            return;
        }

        ClientOwnership ownership;
        lock (_gate)
        {
            ownership = GetOwnershipLocked(clientId);
        }

        await ReleaseHostStateWithOwnershipAsync(ownership, clientId, session).ConfigureAwait(false);
    }

    /// <summary>
    /// Releases host state for <paramref name="session"/> using an ownership reference the
    /// caller already holds, and drops that reference when done. The reference is held across
    /// the gate wait so the entry cannot be pruned between the request and the release.
    /// </summary>
    private async Task ReleaseHostStateWithOwnershipAsync(
        ClientOwnership ownership,
        string clientId,
        ClientSession session)
    {
        try
        {
            await ownership.HostGate.WaitAsync().ConfigureAwait(false);
            try
            {
                ReleaseOwnedHostState(ownership, clientId, session);
            }
            finally
            {
                ownership.HostGate.Release();
            }
        }
        finally
        {
            ReleaseOwnershipReference(ownership, clientId);
        }
    }

    /// <summary>
    /// Synchronous release request from host callbacks (<see cref="NotifyHostStateChanged"/>,
    /// the process poll timer). It must not block on a client gate held by an in-flight apply:
    /// the epoch bump already makes that apply release the host state itself when it returns.
    /// The gate is used inline when free; otherwise the release is handed to a worker. Both
    /// paths release only when <paramref name="session"/> is still the host-state owner, so a
    /// worker that runs after a newer session has applied leaves the newer state alone. The
    /// deferred path keeps its ownership reference until the release completes.
    /// </summary>
    private void RequestHostStateRelease(ClientSession session)
    {
        var clientId = session.ClientId;
        if (clientId is null)
        {
            return;
        }

        ClientOwnership ownership;
        lock (_gate)
        {
            ownership = GetOwnershipLocked(clientId);
        }

        if (ownership.HostGate.Wait(0))
        {
            try
            {
                ReleaseOwnedHostState(ownership, clientId, session);
            }
            finally
            {
                ownership.HostGate.Release();
                ReleaseOwnershipReference(ownership, clientId);
            }

            return;
        }

        var task = Task.Run(() => ReleaseHostStateWithOwnershipAsync(ownership, clientId, session));
        Volatile.Write(ref _pendingReleaseTask, task);
    }

    /// <summary>Completes when the most recent deferred host-state release has finished (tests only).</summary>
    internal Task PendingReleaseTask => Volatile.Read(ref _pendingReleaseTask) ?? Task.CompletedTask;

    private ClientSession DetachOwnerLocked(ClientSession oldOwner)
    {
        if (oldOwner.ClientId is not null
            && _clientSessions.TryGetValue(oldOwner.ClientId, out var mapped)
            && ReferenceEquals(mapped, oldOwner))
        {
            _clientSessions.Remove(oldOwner.ClientId);
        }

        _sessions.Remove(oldOwner.ConnectionId);
        foreach (var pair in _pending.ToArray())
        {
            if (ReferenceEquals(pair.Value.Session, oldOwner))
            {
                _pending.Remove(pair.Key);
            }
        }

        // Invalidates an apply the old session still has in flight.
        oldOwner.ApplyEpoch++;
        return oldOwner;
    }

    private async Task FinishSupersededAsync(ClientSession session)
    {
        string? clientId;
        string? requestId;
        ClientOwnership? ownership = null;
        lock (_gate)
        {
            clientId = session.ClientId;
            requestId = session.PendingRequestId ?? session.LastRequestId ?? Guid.NewGuid().ToString("N");
            session.ApplyEpoch++;
            session.HasLease = false;
            session.Coalesced = null;
            session.LastControls = null;
            session.PendingRequestId = null;
            if (clientId is not null)
            {
                ownership = GetOwnershipLocked(clientId);
            }
        }

        if (ownership is not null)
        {
            // Wait for any apply the superseded session still has in flight before releasing
            // its host state; the new session's hello.ok is only sent after this returns.
            // Owner-checked, so an apply that already undid itself inline is not released a
            // second time and a state owned by the new session is never touched.
            await ownership.HostGate.WaitAsync().ConfigureAwait(false);
            try
            {
                lock (_gate)
                {
                    session.StateAppliedToHost = false;
                }

                ReleaseOwnedHostState(ownership, clientId!, session);
            }
            finally
            {
                ownership.HostGate.Release();
                ReleaseOwnershipReference(ownership, clientId!);
            }
        }
        else
        {
            lock (_gate)
            {
                session.StateAppliedToHost = false;
            }
        }

        await SendAsync(
            session,
            IntegrationWireMessage.ApprovalResultDenied(requestId, ApprovalReasons.Superseded))
            .ConfigureAwait(false);

        await CloseConnectionAsync(session).ConfigureAwait(false);
    }

    /// <summary>
    /// Updates the in-memory <c>LastSeenUtc</c> of a loaded grant and persists the grants file at
    /// most once per <see cref="IntegrationBridgeOptions.LastSeenPersistInterval"/>. A failed
    /// write leaves the update dirty so a later call or <see cref="FlushLastSeen"/> retries it.
    /// </summary>
    private void TouchLastSeen(string clientId, DateTimeOffset now)
    {
        string? persistError = null;
        bool persistFailed = false;
        bool persistSucceeded = false;
        lock (_storeGate)
        {
            if (_grants.IsLoaded && _grants.TouchLastSeen(clientId, now))
            {
                _lastSeenDirty = true;
            }

            if (_lastSeenDirty && _grants.IsLoaded && now - _lastSeenPersistedAt >= _options.LastSeenPersistInterval)
            {
                if (_grants.TrySave(out persistError))
                {
                    _lastSeenDirty = false;
                    _lastSeenPersistedAt = now;
                    persistSucceeded = true;
                }
                else
                {
                    persistFailed = true;
                }
            }
        }

        if (persistFailed)
        {
            // _gate is taken only after _storeGate was released (lock order: _gate -> _storeGate).
            lock (_gate)
            {
                SetPersistErrorLocked("grant save failed: " + (persistError ?? "unknown error"));
            }

            RaiseChanged();
        }
        else if (persistSucceeded)
        {
            bool cleared;
            lock (_gate)
            {
                cleared = ClearPersistErrorLocked();
            }

            if (cleared)
            {
                RaiseChanged();
            }
        }
    }

    /// <summary>
    /// Persists pending throttled <c>LastSeenUtc</c> updates. Called before the bridge stops so
    /// last-seen timestamps are not lost on disable. Best effort: a write failure is recorded in
    /// the status error and the next run retries from memory.
    /// </summary>
    private void FlushLastSeen()
    {
        string? error = null;
        bool failed = false;
        bool saved = false;
        lock (_storeGate)
        {
            if (_lastSeenDirty && _grants.IsLoaded)
            {
                if (_grants.TrySave(out error))
                {
                    _lastSeenDirty = false;
                    _lastSeenPersistedAt = _timeProvider.GetUtcNow();
                    saved = true;
                }
                else
                {
                    failed = true;
                }
            }
        }

        if (failed)
        {
            lock (_gate)
            {
                SetPersistErrorLocked("grant save failed: " + (error ?? "unknown error"));
            }
        }
        else if (saved)
        {
            lock (_gate)
            {
                ClearPersistErrorLocked();
            }
        }
    }

    /// <summary>
    /// Returns whether <paramref name="granted"/> explicitly contains <paramref name="capability"/>.
    /// <c>pad.full</c> is a superset of <c>pad.analog.right</c> on the control catalog
    /// (<see cref="IntegrationControls.GetAllowedControls"/>), but a stored <c>pad.full</c>
    /// grant must not silently satisfy a request for <c>pad.analog.right</c>: the narrow
    /// capability is approved and recorded only when the user grants it. The bridge checks
    /// this against the captured grant identity before auto-approving a hello.
    /// </summary>
    private static bool IsSatisfied(IReadOnlyList<string> granted, string capability) =>
        granted.Contains(capability);

    private static bool TryValidateRequestedCapabilities(
        IReadOnlyList<string>? capabilities,
        out IReadOnlyList<string> requested,
        out string error)
    {
        requested = Array.Empty<string>();
        if (capabilities is null || capabilities.Count == 0)
        {
            error = "capabilities must list at least one known capability.";
            return false;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var capability in capabilities)
        {
            if (!Capabilities.IsKnown(capability))
            {
                error = "unknown capability '" + IntegrationProtocol.BoundErrorMessage(capability) + "'.";
                return false;
            }

            if (!seen.Add(capability))
            {
                error = "duplicate capability '" + capability + "'.";
                return false;
            }
        }

        requested = IntegrationCapabilities.Canonicalize(capabilities);
        error = string.Empty;
        return true;
    }

    private IntegrationStateSnapshot ReadSnapshot()
    {
        try
        {
            return _host.GetIntegrationStateSnapshot();
        }
        catch (Exception)
        {
            return new IntegrationStateSnapshot(false, false, false, null, 0, 0, false);
        }
    }

    private IntegrationWireMessage BuildHelloOk(ClientSession session)
    {
        var snapshot = ReadSnapshot();
        bool enabled;
        bool gateOpen;
        IReadOnlyList<string> caps;
        string? clientId;
        string? sessionId;
        lock (_gate)
        {
            enabled = _enabled;
            gateOpen = _gateOpen;
            caps = session.GrantedCapabilities;
            clientId = session.ClientId;
            sessionId = session.SessionId;
        }

        var message = IntegrationWireMessage.HelloOk(
            clientId ?? string.Empty,
            sessionId ?? string.Empty,
            caps,
            enabled,
            snapshot.EmulationRunning,
            snapshot.TranslationPaused,
            snapshot.LatchedSlot ?? 0,
            snapshot.SelectedSlot,
            snapshot.SlotCount,
            gateOpen,
            new IntegrationLimits(
                _options.LeaseTtlMs,
                IntegrationProtocol.MaxLineBytes,
                _options.MaxStateMessagesPerSecond));
        if (snapshot.LatchedSlot is null)
        {
            // The frozen protocol factory takes int; null is the "no slot latched" value on the wire.
            message.LatchedSlot = null;
        }

        return message;
    }

    private IntegrationWireMessage BuildStatusMessage()
    {
        var snapshot = ReadSnapshot();
        bool enabled;
        bool gateOpen;
        lock (_gate)
        {
            enabled = _enabled;
            gateOpen = _gateOpen;
        }

        var message = IntegrationWireMessage.BridgeStatus(
            enabled,
            snapshot.EmulationRunning,
            snapshot.TranslationPaused,
            snapshot.LatchedSlot ?? 0,
            snapshot.SelectedSlot,
            snapshot.SlotCount,
            gateOpen);
        if (snapshot.LatchedSlot is null)
        {
            message.LatchedSlot = null;
        }

        return message;
    }

    private void PushStatusToApproved()
    {
        var message = BuildStatusMessage();
        List<ClientSession> targets;
        lock (_gate)
        {
            targets = _sessions.Values
                .Where(session => session.State == SessionState.Approved && session.Handshaken)
                .ToList();
        }

        foreach (var session in targets)
        {
            _ = SendFireAndForgetAsync(session, message);
        }
    }

    private async Task PushStatusToApprovedAsync()
    {
        var message = BuildStatusMessage();
        List<ClientSession> targets;
        lock (_gate)
        {
            targets = _sessions.Values
                .Where(session => session.State == SessionState.Approved && session.Handshaken)
                .ToList();
        }

        foreach (var session in targets)
        {
            await SendAsync(session, message).ConfigureAwait(false);
        }
    }

    private async Task SendFireAndForgetAsync(ClientSession session, IntegrationWireMessage message)
    {
        await SendAsync(session, message).ConfigureAwait(false);
    }

    private async Task<bool> SendAsync(ClientSession session, IntegrationWireMessage message)
    {
        if (!IntegrationWireCodec.TryEncode(message, out var line))
        {
            return false;
        }

        try
        {
            await session.Connection.WriteLineAsync(line, CancellationToken.None).ConfigureAwait(false);
            return true;
        }
        catch (Exception)
        {
            await DisposeConnectionAsync(session.Connection).ConfigureAwait(false);
            return false;
        }
    }

    private static async Task WriteRawAsync(IExternalInputConnection connection, IntegrationWireMessage message)
    {
        if (!IntegrationWireCodec.TryEncode(message, out var line))
        {
            return;
        }

        try
        {
            await connection.WriteLineAsync(line, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception)
        {
        }
    }

    private static async Task CloseConnectionAsync(ClientSession session)
    {
        await DisposeConnectionAsync(session.Connection).ConfigureAwait(false);
    }

    private static async Task DisposeConnectionAsync(IExternalInputConnection connection)
    {
        try
        {
            await connection.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
        }
    }

    private void DisposeTimersLocked()
    {
        _sweepTimer?.Dispose();
        _sweepTimer = null;
        _pollTimer?.Dispose();
        _pollTimer = null;
    }

    private void OnTransportFaulted(long run, Exception exception)
    {
        // Transport threads raise this; hand off so the transport can finish unwinding. The
        // run generation was captured by the per-run subscription, so a fault raised by an
        // older subscription is handled with the old run and ignored by the handler. The
        // completion task is published before the work starts, so a concurrent Dispose always
        // sees the fault cleanup it must wait for.
        var message = "pipe unavailable: " + exception.Message;
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Volatile.Write(ref _activeFaultTask, completion.Task);
        Volatile.Write(ref _pendingFaultTask, completion.Task);
        _ = Task.Run(async () =>
        {
            try
            {
                await HandleTransportFaultAsync(run, message).ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
            finally
            {
                completion.TrySetResult();
            }
        });
    }

    /// <summary>Completes when the most recent transport fault has been handled (tests only).</summary>
    internal Task PendingFaultTask => Volatile.Read(ref _pendingFaultTask) ?? Task.CompletedTask;

    /// <summary>
    /// Handles a transport listener failure: records the error, disables the bridge, resolves
    /// pending approvals with <c>bridge-disabled</c>, releases contributed state and closes
    /// existing connections. Serialised with the lifecycle gate so a fault cannot race an
    /// EnableAsync/DisableAsync; a fault that does not belong to the active run (stale run
    /// generation, already disabled, disposed) is ignored without touching status. The
    /// transport has already stopped accepting, so it is not asked to stop again here; a later
    /// <see cref="EnableAsync"/> may restart it.
    /// </summary>
    internal async Task HandleTransportFaultAsync(long run, string message)
    {
        var outerInFaultHandler = _inFaultHandler.Value;
        _inFaultHandler.Value = true;
        try
        {
            lock (_gate)
            {
                if (_disposed)
                {
                    return;
                }
            }

            bool raise = false;
            try
            {
                await _lifecycleGate.WaitAsync().ConfigureAwait(false);
                try
                {
                    List<ClientSession> sessions;
                    List<PendingApproval> pending;
                    List<ClientSession> releaseSessions = new();
                    lock (_gate)
                    {
                        if (_disposed || run != _runGeneration || !(_enabled || _starting))
                        {
                            return;
                        }

                        SetLastErrorLocked(message);
                        _enabled = false;
                        _starting = false;
                        DisposeTimersLocked();
                        sessions = _sessions.Values.ToList();
                        pending = _pending.Values.ToList();
                        _pending.Clear();
                        _sessions.Clear();
                        _clientSessions.Clear();
                        _denyCooldowns.Clear();
                        foreach (var session in sessions)
                        {
                            session.PendingRequestId = null;
                            session.HasLease = false;
                            session.Coalesced = null;
                            session.ApplyEpoch++;

                            // Only state that reached the host is released; an apply still in
                            // flight is invalidated by the epoch bump and undoes itself on
                            // return. The release is owner-checked either way.
                            if (session.StateAppliedToHost)
                            {
                                session.StateAppliedToHost = false;
                                releaseSessions.Add(session);
                            }
                        }
                    }

                    foreach (var request in pending)
                    {
                        await SendAsync(
                            request.Session,
                            IntegrationWireMessage.ApprovalResultDenied(request.RequestId, ApprovalReasons.BridgeDisabled))
                            .ConfigureAwait(false);
                    }

                    foreach (var session in releaseSessions)
                    {
                        await ReleaseHostStateAsync(session).ConfigureAwait(false);
                    }

                    foreach (var session in sessions)
                    {
                        await CloseConnectionAsync(session).ConfigureAwait(false);
                    }

                    raise = true;
                }
                finally
                {
                    _lifecycleGate.Release();
                }
            }
            catch (Exception)
            {
            }

            if (raise)
            {
                RaiseChanged();
            }
        }
        finally
        {
            _inFaultHandler.Value = outerInFaultHandler;
        }
    }

    // Callers must hold _gate. Records a fatal error (transport, timer, fault); it stays in
    // status until the next successful EnableAsync resets it.
    private void SetLastErrorLocked(string message)
    {
        _lastError = message;
        _lastErrorIsPersistFailure = false;
    }

    // Callers must hold _gate. Records a transient grants-file persist error (grant save or
    // rollback failure); the next successful persist clears it via ClearPersistErrorLocked.
    private void SetPersistErrorLocked(string message)
    {
        _lastError = message;
        _lastErrorIsPersistFailure = true;
    }

    // Callers must hold _gate. Clears a recorded transient persist error after a successful
    // persist. Returns whether an error was cleared; a fatal error is left untouched.
    private bool ClearPersistErrorLocked()
    {
        if (!_lastErrorIsPersistFailure)
        {
            return false;
        }

        _lastError = string.Empty;
        _lastErrorIsPersistFailure = false;
        return true;
    }

    private void RaiseChanged()
    {
        var handler = Changed;
        if (handler is null)
        {
            return;
        }

        try
        {
            handler(this, EventArgs.Empty);
        }
        catch (Exception)
        {
        }
    }

    /// <summary>
    /// Per-clientId host-state ownership. The gate serialises every host apply and host
    /// release for one clientId across sessions and reconnects, so a newer session for the
    /// same clientId shares the gate with the session it superseded. <see cref="HostStateOwner"/>
    /// is the session whose apply the host currently holds; it is written and read only while
    /// holding <see cref="HostGate"/>, and every release path releases only when it still
    /// names the releasing session. <see cref="InUse"/> counts callers holding a reference to
    /// the entry (under the bridge gate) so idle entries can be pruned safely.
    /// </summary>
    private sealed class ClientOwnership
    {
        public SemaphoreSlim HostGate { get; } = new(1, 1);

        public ClientSession? HostStateOwner { get; set; }

        public int InUse { get; set; }
    }

    private sealed class PendingApproval
    {
        public PendingApproval(
            ClientSession session,
            string requestId,
            string clientId,
            string clientName,
            IReadOnlyList<string> requestedAll,
            IReadOnlyList<string> alreadyGranted,
            DateTimeOffset requestedAtUtc,
            DateTimeOffset deadlineUtc,
            IntegrationClientIdentity clientIdentity)
        {
            Session = session;
            RequestId = requestId;
            ClientId = clientId;
            ClientName = clientName;
            RequestedAll = requestedAll;
            RequestedCapabilities = requestedAll.Where(capability => !IsSatisfied(alreadyGranted, capability)).ToArray();
            AlreadyGranted = alreadyGranted;
            RequestedAtUtc = requestedAtUtc;
            DeadlineUtc = deadlineUtc;
            ClientIdentity = clientIdentity;
        }

        public IntegrationClientIdentity ClientIdentity { get; }

        public DateTimeOffset DeadlineUtc { get; }

        public ClientSession Session { get; }

        public string RequestId { get; }

        public string ClientId { get; }

        public string ClientName { get; }

        public IReadOnlyList<string> RequestedAll { get; }

        public IReadOnlyList<string> RequestedCapabilities { get; }

        public IReadOnlyList<string> AlreadyGranted { get; }

        public DateTimeOffset RequestedAtUtc { get; }
    }

    private enum SessionState
    {
        AwaitingHello,
        AwaitingApproval,
        Approved,
    }

    private sealed class TokenBucket
    {
        private double _tokens;
        private DateTimeOffset _lastRefill;

        public TokenBucket(DateTimeOffset now, double capacity)
        {
            _tokens = capacity;
            _lastRefill = now;
        }

        public bool TryConsume(DateTimeOffset now, double ratePerSecond, double capacity)
        {
            var elapsed = (now - _lastRefill).TotalSeconds;
            if (elapsed > 0)
            {
                _tokens = Math.Min(capacity, _tokens + (elapsed * ratePerSecond));
                _lastRefill = now;
            }
            else if (now < _lastRefill)
            {
                // Clock moved backwards; restart the window without granting tokens.
                _lastRefill = now;
            }

            if (_tokens >= 1.0)
            {
                _tokens -= 1.0;
                return true;
            }

            return false;
        }
    }

    private sealed class ClientSession
    {
        public ClientSession(long connectionId, IExternalInputConnection connection, DateTimeOffset now, int burst)
        {
            ConnectionId = connectionId;
            Connection = connection;
            ConnectedAtUtc = now;
            State = SessionState.AwaitingHello;
            Bucket = new TokenBucket(now, burst);
        }

        public long ConnectionId { get; }

        public IExternalInputConnection Connection { get; }

        public DateTimeOffset ConnectedAtUtc { get; }

        public SessionState State { get; set; }

        public string? ClientId { get; set; }

        public string? ClientName { get; set; }

        public IntegrationClientIdentity? ClientIdentity { get; set; }

        public string? SessionId { get; set; }

        public bool Handshaken { get; set; }

        public IReadOnlyList<string> GrantedCapabilities { get; set; } = Array.Empty<string>();

        public string? PendingRequestId { get; set; }

        public string? LastRequestId { get; set; }

        public long LastAppliedSeq { get; set; }

        /// <summary>
        /// Bumped by every release/invalidation path (release, supersede, revoke, disable,
        /// fault, stop/pause/slot change, gate close, lease expiry); an apply staged under an
        /// older epoch is discarded.
        /// </summary>
        public long ApplyEpoch { get; set; }

        /// <summary>
        /// The <see cref="ApplyEpoch"/> reached by the most recent target-process gate close
        /// (0 before any close). An in-flight apply accepts-without-apply only when its epoch
        /// is exactly one behind this value and the epoch has not been bumped since.
        /// </summary>
        public long GateClosedEpoch { get; set; }

        public bool StateAppliedToHost { get; set; }

        public IReadOnlyDictionary<string, double>? LastControls { get; set; }

        public bool HasLease { get; set; }

        public DateTimeOffset LeaseExpiresAt { get; set; }

        public (long Seq, IReadOnlyDictionary<string, double> Controls)? Coalesced { get; set; }

        public int ConsecutiveRateLimited { get; set; }

        public ITimer? HelloTimer { get; set; }

        public TokenBucket Bucket { get; }
    }
}
