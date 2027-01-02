using Bread.Integrations.Client;
using Bread.Integrations.Protocol;

namespace Bread.Aim.Core;

/// <summary>Default client identity and options used when connecting to Bread.</summary>
public static class BreadBridgeDefaults
{
    /// <summary>Legacy fixed client id kept for compatibility; live sessions use a randomized id.</summary>
    public const string ClientId = "breadbox.aim";

    /// <summary>Base display name used for every BreadBox Aim session.</summary>
    public const string ClientName = "BreadBox Aim";

    /// <summary>Prefix shared by every per-session client id.</summary>
    public const string SessionClientIdPrefix = "breadbox.aim.";

    public static IReadOnlyList<string> Capabilities { get; } = new[]
    {
        Bread.Integrations.Protocol.Capabilities.PadFull,
        Bread.Integrations.Protocol.Capabilities.StateRead,
    };

    /// <summary>
    /// Creates a fresh, protocol-valid client id and display name for one process session.
    /// Bread scopes approval for these ids to the live connection only.
    /// </summary>
    public static BreadSessionIdentity CreateSessionIdentity()
    {
        var suffix = Guid.NewGuid().ToString("N")[..12];
        return new BreadSessionIdentity(
            SessionClientIdPrefix + suffix,
            $"{ClientName} ({suffix})");
    }

    /// <summary>Alias for <see cref="CreateSessionIdentity"/>.</summary>
    public static BreadSessionIdentity NewSessionIdentity() => CreateSessionIdentity();
}

/// <summary>
///     Wraps <see cref="BreadIntegrationClient"/> and exposes a snapshot-based API. One instance owns at
///     most one live connection; a new <see cref="ConnectAsync"/> after a terminal state starts a fresh client.
/// </summary>
public sealed class BreadBridge : IBreadBridge
{
    private readonly string _clientId;
    private readonly string _clientName;
    private readonly string? _clientVersion;
    private readonly IReadOnlyList<string> _capabilities;
    private readonly SemaphoreSlim _connectGate = new(1, 1);

    private BreadIntegrationClient? _client;
    private BridgeSnapshot _snapshot = new();
    private bool _autoReconnect = true;
    private bool _disposed;

    public BreadBridge(string? clientId = null, string? clientName = null, string? clientVersion = null,
        IReadOnlyList<string>? capabilities = null, bool autoReconnect = true)
    {
        if (clientId is null && clientName is null)
        {
            // Default construction always uses a fresh per-session identity so a restart or a
            // second process never shares another session's approval.
            var identity = BreadBridgeDefaults.CreateSessionIdentity();
            _clientId = identity.ClientId;
            _clientName = identity.ClientName;
        }
        else
        {
            _clientId = clientId ?? BreadBridgeDefaults.ClientId;
            _clientName = clientName ?? BreadBridgeDefaults.ClientName;
        }

        _clientVersion = clientVersion;
        _capabilities = capabilities ?? BreadBridgeDefaults.Capabilities;
        _autoReconnect = autoReconnect;
    }

    /// <summary>Client id this bridge presents to Bread.</summary>
    public string ClientId => _clientId;

    /// <summary>Client display name this bridge presents to Bread.</summary>
    public string ClientName => _clientName;

    public BridgeSnapshot Snapshot => Volatile.Read(ref _snapshot);

    public event Action<BridgeSnapshot>? Changed;

    public bool AutoReconnect
    {
        get => _autoReconnect;
        set => _autoReconnect = value;
    }

    public async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _connectGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var existing = _client;
            if (existing != null && existing.State is IntegrationClientState.Connecting
                    or IntegrationClientState.PendingApproval or IntegrationClientState.Approved
                    or IntegrationClientState.Reconnecting)
                return;

            if (existing != null)
            {
                Unhook(existing);
                try { await existing.DisposeAsync().ConfigureAwait(false); } catch { /* ignored */ }
            }

            var options = new BreadIntegrationClientOptions
            {
                ClientId = _clientId,
                ClientName = _clientName,
                ClientVersion = _clientVersion,
                RequestedCapabilities = _capabilities,
                AutoReconnect = _autoReconnect,
                ReconnectInitialDelay = TimeSpan.FromSeconds(1),
                ReconnectMaxDelay = TimeSpan.FromSeconds(15),
            };

            var client = new BreadIntegrationClient(options);
            _client = client;
            client.StateChanged += OnClientStateChanged;
            client.Reconnecting += OnClientReconnecting;
            client.Reconnected += OnClientReconnected;

            Publish(Map(client));
            try
            {
                await client.ConnectAsync(cancellationToken).ConfigureAwait(false);
                Publish(Map(client));
            }
            catch (OperationCanceledException)
            {
                Publish(new BridgeSnapshot { State = BridgeState.Disconnected });
                throw;
            }
            catch (IntegrationClientException ex)
            {
                var snap = Map(client) with
                {
                    ErrorCode = ex.ErrorCode,
                    ErrorMessage = ex.Message,
                };
                Publish(snap);
            }
            catch (Exception ex)
            {
                Publish(Map(client) with
                {
                    State = BridgeState.Failed,
                    ErrorCode = "internal-error",
                    ErrorMessage = ex.Message,
                });
            }
        }
        finally
        {
            _connectGate.Release();
        }
    }

    public async Task DisconnectAsync()
    {
        await _connectGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var client = _client;
            _client = null;
            if (client != null)
            {
                Unhook(client);
                try { await client.DisposeAsync().ConfigureAwait(false); } catch { /* ignored */ }
            }
            Publish(new BridgeSnapshot { State = BridgeState.Disconnected });
        }
        finally
        {
            _connectGate.Release();
        }
    }

    public async Task<bool> SendStateAsync(IReadOnlyDictionary<string, double> controls,
        CancellationToken cancellationToken = default)
    {
        var client = _client;
        if (client == null || !client.IsApproved) return false;
        try
        {
            await client.SetStateAsync(controls, cancellationToken).ConfigureAwait(false);
            SyncHostError(client);
            return true;
        }
        catch (IntegrationClientException ex) when (ex.ErrorCode is "not-approved" or "disconnected")
        {
            Publish(Map(client));
            return false;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (IntegrationClientException ex)
        {
            Publish(Snapshot with { ErrorCode = ex.ErrorCode, ErrorMessage = ex.Message });
            return false;
        }
    }

    public async Task ReleaseAsync(CancellationToken cancellationToken = default)
    {
        var client = _client;
        if (client == null || !client.IsApproved) return;
        try { await client.ReleaseStateAsync(cancellationToken).ConfigureAwait(false); }
        catch { /* best effort */ }
    }

    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        var client = _client;
        if (client == null || !client.IsApproved) return;
        try
        {
            var state = await client.GetStateAsync(cancellationToken).ConfigureAwait(false);
            Publish(Snapshot with
            {
                BridgeEnabled = state.BridgeEnabled,
                EmulationRunning = state.EmulationRunning,
                TranslationPaused = state.TranslationPaused,
                SelectedSlot = state.SelectedSlot,
                SlotCount = state.SlotCount,
                TargetProcessGateOpen = state.TargetProcessGateOpen,
                GrantedCapabilities = state.GrantedCapabilities.ToArray(),
            });
        }
        catch (IntegrationClientException ex)
        {
            Publish(Snapshot with { ErrorCode = ex.ErrorCode, ErrorMessage = ex.Message });
        }
        catch (OperationCanceledException)
        {
            // ignored
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await DisconnectAsync().ConfigureAwait(false);
        _connectGate.Dispose();
    }

    private void OnClientStateChanged(BreadIntegrationClient client) => Publish(Map(client));

    private void OnClientReconnecting(BreadIntegrationClient client) => Publish(Map(client));

    private void OnClientReconnected(BreadIntegrationClient client) => Publish(Map(client));

    private void Unhook(BreadIntegrationClient client)
    {
        client.StateChanged -= OnClientStateChanged;
        client.Reconnecting -= OnClientReconnecting;
        client.Reconnected -= OnClientReconnected;
    }

    private void SyncHostError(BreadIntegrationClient client)
    {
        var code = client.LastErrorCode;
        var message = client.LastError;
        var snap = Snapshot;
        if (code == snap.ErrorCode && message == snap.ErrorMessage) return;
        Publish(snap with { ErrorCode = code, ErrorMessage = message });
    }

    private BridgeSnapshot Map(BreadIntegrationClient client)
    {
        var previous = Snapshot;
        var status = client.BridgeStatus;
        var state = client.State switch
        {
            IntegrationClientState.Connecting => BridgeState.Connecting,
            IntegrationClientState.PendingApproval => BridgeState.PendingApproval,
            IntegrationClientState.Approved => BridgeState.Approved,
            IntegrationClientState.Denied => BridgeState.Denied,
            IntegrationClientState.Revoked => BridgeState.Revoked,
            IntegrationClientState.Reconnecting => BridgeState.Reconnecting,
            IntegrationClientState.Failed => BridgeState.Failed,
            _ => BridgeState.Disconnected,
        };

        var errorCode = client.LastErrorCode;
        var errorMessage = client.LastError;
        if (state == BridgeState.PendingApproval)
        {
            errorCode = null;
            errorMessage = null;
        }

        return new BridgeSnapshot
        {
            State = state,
            ErrorCode = errorCode ?? previous.ErrorCode,
            ErrorMessage = errorMessage ?? previous.ErrorMessage,
            BridgeEnabled = status?.BridgeEnabled ?? previous.BridgeEnabled,
            EmulationRunning = status?.EmulationRunning ?? previous.EmulationRunning,
            TranslationPaused = status?.TranslationPaused ?? previous.TranslationPaused,
            SelectedSlot = status?.SelectedSlot ?? previous.SelectedSlot,
            SlotCount = status?.SlotCount ?? previous.SlotCount,
            TargetProcessGateOpen = status?.TargetProcessGateOpen ?? previous.TargetProcessGateOpen,
            GrantedCapabilities = client.GrantedCapabilities.ToArray(),
        };
    }

    private void Publish(BridgeSnapshot snapshot)
    {
        Volatile.Write(ref _snapshot, snapshot);
        try { Changed?.Invoke(snapshot); }
        catch { /* subscriber failures must not break the bridge read loop */ }
    }
}
