namespace Bread.Application.Tests;

using Bread.Application.Integrations;
using Bread.Core.Profiles;
using Bread.Integrations.Protocol;

public sealed class IntegrationBridgeServiceTests
{
    private const string PipeName = "Bread.Integrations.v1.0123456789abcdef";

    private static IntegrationGrantEntry GrantEntry(
        string clientId,
        string clientName,
        string[] capabilities,
        IntegrationClientIdentity? identity,
        DateTimeOffset? at = null)
    {
        var timestamp = at ?? new DateTimeOffset(2025, 5, 1, 12, 0, 0, TimeSpan.Zero);
        return new IntegrationGrantEntry(clientId, clientName, capabilities, timestamp, timestamp, identity);
    }

    private sealed class Harness : IAsyncDisposable
    {
        public Harness(
            int leaseTtlMs = 1000,
            int approvalTimeoutMs = 120000,
            int maxStateMessagesPerSecond = 250,
            int stateBurst = 250,
            int maxConnections = 8,
            int maxApprovalPending = 16,
            string targetProcess = "",
            int sweepMs = 100,
            int pollMs = 500,
            int helloTimeoutMs = 5000,
            int denyCooldownMs = 30000,
            int lastSeenPersistIntervalMs = 30000,
            IReadOnlyList<string>? sessionScopedClientIdPrefixes = null,
            Func<string, bool>? sessionScopedClientPredicate = null)
        {
            Temp = new TempDirectory();
            Options = new IntegrationBridgeOptions
            {
                PipeName = PipeName,
                GrantsFilePath = Temp.File(IntegrationGrantStore.FileName),
                LeaseTtlMs = leaseTtlMs,
                ApprovalTimeoutMs = approvalTimeoutMs,
                MaxStateMessagesPerSecond = maxStateMessagesPerSecond,
                StateBurst = stateBurst,
                MaxConnections = maxConnections,
                MaxApprovalPending = maxApprovalPending,
                TargetProcess = targetProcess,
                TargetProcessPollInterval = TimeSpan.FromMilliseconds(pollMs),
                LeaseSweepInterval = TimeSpan.FromMilliseconds(sweepMs),
                HelloTimeout = TimeSpan.FromMilliseconds(helloTimeoutMs),
                DenyCooldown = TimeSpan.FromMilliseconds(denyCooldownMs),
                LastSeenPersistInterval = TimeSpan.FromMilliseconds(lastSeenPersistIntervalMs),
                SessionScopedClientIdPrefixes = sessionScopedClientIdPrefixes ?? new[] { "breadbox.aim" },
                SessionScopedClientPredicate = sessionScopedClientPredicate,
            };
            Service = new IntegrationBridgeService(Options, Host, Transport, Processes, Time);
            Service.Changed += (_, _) =>
            {
                lock (ChangesLock)
                {
                    Changes++;
                }
            };
        }

        public TempDirectory Temp { get; }

        public IntegrationBridgeOptions Options { get; }

        public FakeExternalInputTransport Transport { get; } = new() { PipeName = PipeName };

        public FakeIntegrationHost Host { get; } = new();

        public ScriptedProcessSource Processes { get; } = new();

        public ManualTimeProvider Time { get; } = new();

        public IntegrationBridgeService Service { get; }

        public object ChangesLock { get; } = new();

        public int Changes { get; private set; }

        public void SeedGrant(string clientId, params string[] capabilities)
        {
            SeedGrantWithIdentity(clientId, FakeExternalInputConnection.DefaultIdentity, capabilities);
        }

        /// <summary>Seeds a legacy grant without executable identity (never auto-approves).</summary>
        public void SeedLegacyGrant(string clientId, params string[] capabilities)
        {
            SeedGrantWithIdentity(clientId, null, capabilities);
        }

        public void SeedGrantWithIdentity(
            string clientId,
            IntegrationClientIdentity? identity,
            params string[] capabilities) =>
            SeedGrantWithIdentityAt(clientId, identity, null, capabilities);

        public void SeedGrantAt(string clientId, DateTimeOffset at, params string[] capabilities) =>
            SeedGrantWithIdentityAt(clientId, FakeExternalInputConnection.DefaultIdentity, at, capabilities);

        private void SeedGrantWithIdentityAt(
            string clientId,
            IntegrationClientIdentity? identity,
            DateTimeOffset? at,
            string[] capabilities)
        {
            var store = new IntegrationGrantStore(Options.GrantsFilePath);
            store.Load();
            Assert.True(
                store.TryUpsert(GrantEntry(clientId, "Seeded Client", capabilities, identity, at), out var error),
                error);
        }

        public string ReadGrantsFile() => File.ReadAllText(Options.GrantsFilePath);

        public async ValueTask DisposeAsync()
        {
            await Service.DisposeAsync().ConfigureAwait(false);
            Temp.Dispose();
        }
    }

    private static Task EnableAsync(Harness harness) => harness.Service.EnableAsync();

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 3000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 >= deadline)
            {
                throw new TimeoutException("Condition was not met in time.");
            }

            await Task.Delay(5).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Waits until no sweep pass is outstanding. A tick can spawn a follow-up sweep task
    /// from the previous task's finally block, so the task read once may not be the last one.
    /// </summary>
    private static async Task WaitForSweepAsync(Harness harness)
    {
        for (var attempt = 0; attempt < 50; attempt++)
        {
            var task = harness.Service.PendingSweepTask;
            await task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            if (ReferenceEquals(task, harness.Service.PendingSweepTask))
            {
                return;
            }
        }

        throw new TimeoutException("Sweep tasks did not settle.");
    }

    private static async Task<IntegrationWireMessage> PingAsync(FakeExternalInputConnection connection, long id)
    {
        connection.Enqueue(IntegrationWireMessage.Ping(id));
        return await connection.WaitForOutboundAsync(message => message.Type == MessageTypes.Pong && message.Id == id)
            .ConfigureAwait(false);
    }

    private static async Task<IntegrationWireMessage> ApproveClientAsync(
        Harness harness,
        FakeExternalInputConnection connection,
        string clientId,
        string clientName,
        string[] capabilities)
    {
        connection.Enqueue(IntegrationWireMessage.Hello(clientId, clientName, "1.0", capabilities));
        var pending = await connection.WaitForOutboundAsync(message => message.Type == MessageTypes.ApprovalPending)
            .ConfigureAwait(false);
        Assert.True(await harness.Service.ApproveAsync(pending.RequestId!));
        var helloOk = await connection.WaitForOutboundAsync(message => message.Type == MessageTypes.HelloOk)
            .ConfigureAwait(false);
        var result = await connection.WaitForOutboundAsync(message => message.Type == MessageTypes.ApprovalResult)
            .ConfigureAwait(false);
        Assert.True(result.Approved);
        Assert.Equal(pending.RequestId, result.RequestId);
        return helloOk;
    }

    // ---- lifecycle ----------------------------------------------------------------------

    [Fact]
    public async Task Enable_StartsTransport_RaisesChanged_DisableStopsAndIsIdempotent_Restartable()
    {
        await using var harness = new Harness();

        Assert.False(harness.Service.IsEnabled);
        Assert.Equal(PipeName, harness.Service.PipeName);

        await EnableAsync(harness);
        Assert.True(harness.Service.IsEnabled);
        Assert.Equal(1, harness.Transport.StartCount);
        Assert.True(harness.Changes > 0);
        Assert.NotNull(harness.Transport.OnConnection);

        await EnableAsync(harness);
        Assert.Equal(1, harness.Transport.StartCount);

        var status = harness.Service.GetStatus();
        Assert.True(status.Enabled);
        Assert.Equal(PipeName, status.PipeName);
        Assert.Null(status.LastError);

        await harness.Service.DisableAsync();
        Assert.False(harness.Service.IsEnabled);
        Assert.Equal(1, harness.Transport.StopCount);

        await harness.Service.DisableAsync();
        Assert.Equal(1, harness.Transport.StopCount);

        await EnableAsync(harness);
        Assert.True(harness.Service.IsEnabled);
        Assert.Equal(2, harness.Transport.StartCount);
        await harness.Service.DisableAsync();
        Assert.Equal(2, harness.Transport.StopCount);
    }

    [Fact]
    public async Task Enable_TransportStartFailure_RecordsLastErrorAndStaysDisabled()
    {
        await using var harness = new Harness();
        harness.Transport.StartException = new IOException("pipe busy");

        await EnableAsync(harness);

        Assert.False(harness.Service.IsEnabled);
        var status = harness.Service.GetStatus();
        Assert.Contains("pipe unavailable", status.LastError, StringComparison.Ordinal);
        Assert.Contains("pipe busy", status.LastError!, StringComparison.Ordinal);
        Assert.Equal(0, harness.Transport.StopCount);
    }

    [Fact]
    public void Constructor_ValidatesArguments()
    {
        var host = new FakeIntegrationHost();
        var transport = new FakeExternalInputTransport();
        var processes = new ScriptedProcessSource();
        var time = new ManualTimeProvider();

        Assert.Throws<ArgumentNullException>(() => new IntegrationBridgeService(null!, host, transport, processes, time));

        var blankPipe = new IntegrationBridgeOptions { PipeName = " ", GrantsFilePath = "x.json" };
        Assert.Throws<ArgumentException>(() => new IntegrationBridgeService(blankPipe, host, transport, processes, time));

        var blankGrants = new IntegrationBridgeOptions { PipeName = PipeName, GrantsFilePath = "" };
        Assert.Throws<ArgumentException>(() => new IntegrationBridgeService(blankGrants, host, transport, processes, time));

        var badLimit = new IntegrationBridgeOptions { PipeName = PipeName, GrantsFilePath = "x.json", LeaseTtlMs = 0 };
        Assert.Throws<ArgumentOutOfRangeException>(() => new IntegrationBridgeService(badLimit, host, transport, processes, time));

        var badInterval = new IntegrationBridgeOptions
        {
            PipeName = PipeName,
            GrantsFilePath = "x.json",
            LeaseSweepInterval = TimeSpan.Zero,
        };
        Assert.Throws<ArgumentOutOfRangeException>(() => new IntegrationBridgeService(badInterval, host, transport, processes, time));
    }

    [Fact]
    public async Task Connection_WhenBridgeDisabled_ReceivesBridgeDisabledAndCloses()
    {
        await using var harness = new Harness();
        await EnableAsync(harness);
        await harness.Service.DisableAsync();

        var connection = harness.Transport.Connect();

        var error = await connection.WaitForOutboundAsync(message => message.Type == MessageTypes.Error);
        Assert.Equal(ErrorCodes.BridgeDisabled, error.Code);
        await connection.WaitForDisposedAsync();
    }

    [Fact]
    public async Task Connection_OverMaxConnections_ReceivesTooManyConnectionsAndCloses()
    {
        await using var harness = new Harness(maxConnections: 1);
        await EnableAsync(harness);
        var first = harness.Transport.Connect();
        first.Enqueue(IntegrationWireMessage.Hello("client-one", "One", "1.0", new[] { Capabilities.StateRead }));
        await first.WaitForOutboundAsync(message => message.Type == MessageTypes.ApprovalPending);

        var second = harness.Transport.Connect();

        var error = await second.WaitForOutboundAsync(message => message.Type == MessageTypes.Error);
        Assert.Equal(ErrorCodes.TooManyConnections, error.Code);
        await second.WaitForDisposedAsync();
        Assert.False(first.Disposed);
    }

    // ---- hello + approval ---------------------------------------------------------------

    [Fact]
    public async Task Hello_WithExistingGrant_SendsHelloOkWithSnapshotAndLimits()
    {
        await using var harness = new Harness();
        harness.SeedGrant("aim-assist", Capabilities.StateRead, Capabilities.PadFull);
        harness.Host.Snapshot = new IntegrationStateSnapshot(true, true, false, 2, 1, 4, true);
        await EnableAsync(harness);
        var connection = harness.Transport.Connect();

        connection.Enqueue(IntegrationWireMessage.Hello(
            "aim-assist",
            "Aim Assist",
            "1.2.0",
            new[] { Capabilities.PadFull, Capabilities.StateRead }));
        var helloOk = await connection.WaitForOutboundAsync(message => message.Type == MessageTypes.HelloOk);

        Assert.Equal("aim-assist", helloOk.ClientId);
        Assert.False(string.IsNullOrEmpty(helloOk.SessionId));
        Assert.Equal(new[] { Capabilities.PadFull, Capabilities.StateRead }, helloOk.Capabilities);
        Assert.True(helloOk.BridgeEnabled);
        Assert.True(helloOk.EmulationRunning);
        Assert.False(helloOk.TranslationPaused);
        Assert.Equal(2, helloOk.LatchedSlot);
        Assert.Equal(1, helloOk.SelectedSlot);
        Assert.Equal(4, helloOk.SlotCount);
        Assert.True(helloOk.TargetProcessGateOpen);
        Assert.NotNull(helloOk.Limits);
        Assert.Equal(1000, helloOk.Limits!.LeaseTtlMs);
        Assert.Equal(IntegrationProtocol.MaxLineBytes, helloOk.Limits.MaxLineBytes);
        Assert.Equal(250, helloOk.Limits.MaxStateMessagesPerSecond);
        Assert.Null(helloOk.Seq);

        var status = harness.Service.GetStatus();
        Assert.Equal(1, status.ConnectedClients);
        Assert.Equal(1, status.GrantCount);
        Assert.Equal(0, status.PendingCount);
        Assert.True(harness.Changes > 0);
    }

    [Fact]
    public async Task Hello_PadFullGrant_DoesNotAutoApprovePadAnalogRightRequest()
    {
        await using var harness = new Harness();
        harness.SeedGrant("aim-assist", Capabilities.PadFull);
        await EnableAsync(harness);
        var connection = harness.Transport.Connect();

        connection.Enqueue(IntegrationWireMessage.Hello(
            "aim-assist",
            "Aim Assist",
            "1.0",
            new[] { Capabilities.PadAnalogRight }));
        var pending = await connection.WaitForOutboundAsync(message => message.Type == MessageTypes.ApprovalPending);

        Assert.Equal(new[] { Capabilities.PadAnalogRight }, pending.RequestedCapabilities);
        Assert.Equal(new[] { Capabilities.PadFull }, pending.AlreadyGranted);
        Assert.DoesNotContain(
            connection.DecodedOutbound(),
            message => message.Type == MessageTypes.HelloOk);

        var request = Assert.Single(harness.Service.GetPendingRequests());
        Assert.Equal(new[] { Capabilities.PadAnalogRight }, request.RequestedCapabilities);
        Assert.Equal(new[] { Capabilities.PadFull }, request.AlreadyGranted);

        Assert.True(await harness.Service.ApproveAsync(pending.RequestId!));
        var result = await connection.WaitForOutboundAsync(message => message.Type == MessageTypes.ApprovalResult);
        Assert.True(result.Approved);
        Assert.Equal(
            new[] { Capabilities.PadAnalogRight, Capabilities.PadFull },
            result.GrantedCapabilities);
        var helloOk = await connection.WaitForOutboundAsync(message => message.Type == MessageTypes.HelloOk);
        Assert.Equal(
            new[] { Capabilities.PadAnalogRight, Capabilities.PadFull },
            helloOk.Capabilities);
        var grant = Assert.Single(harness.Service.GetGrants());
        Assert.Equal(
            new[] { Capabilities.PadAnalogRight, Capabilities.PadFull },
            grant.Capabilities);
    }

    [Fact]
    public async Task Hello_UnknownClient_PendingThenApprove_SendsResultThenHelloOkAndPersistsGrant()
    {
        await using var harness = new Harness();
        await EnableAsync(harness);
        var connection = harness.Transport.Connect();

        connection.Enqueue(IntegrationWireMessage.Hello(
            "new-client",
            "New Client",
            "1.0",
            new[] { Capabilities.PadAnalogRight }));
        var pending = await connection.WaitForOutboundAsync(message => message.Type == MessageTypes.ApprovalPending);

        Assert.Equal("new-client", pending.ClientId);
        Assert.False(string.IsNullOrEmpty(pending.RequestId));
        Assert.Equal(new[] { Capabilities.PadAnalogRight }, pending.RequestedCapabilities);
        Assert.Empty(pending.AlreadyGranted!);

        var requests = harness.Service.GetPendingRequests();
        var request = Assert.Single(requests);
        Assert.Equal(pending.RequestId, request.RequestId);
        Assert.Equal("new-client", request.ClientId);
        Assert.Equal("New Client", request.ClientName);
        Assert.Equal(new[] { Capabilities.PadAnalogRight }, request.RequestedCapabilities);
        Assert.Empty(request.AlreadyGranted);
        Assert.Equal(harness.Time.GetUtcNow(), request.RequestedAtUtc);

        Assert.True(await harness.Service.ApproveAsync(pending.RequestId!));
        Assert.False(await harness.Service.ApproveAsync(pending.RequestId!));

        var result = await connection.WaitForOutboundAsync(message => message.Type == MessageTypes.ApprovalResult);
        var helloOk = await connection.WaitForOutboundAsync(message => message.Type == MessageTypes.HelloOk);
        Assert.True(result.Approved);
        Assert.Equal(pending.RequestId, result.RequestId);
        Assert.Equal(new[] { Capabilities.PadAnalogRight }, result.GrantedCapabilities);
        Assert.Equal(new[] { Capabilities.PadAnalogRight }, helloOk.Capabilities);
        Assert.Equal("new-client", helloOk.ClientId);
        Assert.Empty(harness.Service.GetPendingRequests());

        var grant = Assert.Single(harness.Service.GetGrants());
        Assert.Equal("new-client", grant.ClientId);
        Assert.Equal("New Client", grant.ClientName);
        Assert.Equal(new[] { Capabilities.PadAnalogRight }, grant.Capabilities);
        Assert.Equal(harness.Time.GetUtcNow(), grant.ApprovedAtUtc);
        Assert.Equal(harness.Time.GetUtcNow(), grant.LastSeenUtc);
        Assert.Contains("\"new-client\"", harness.ReadGrantsFile(), StringComparison.Ordinal);

        var status = harness.Service.GetStatus();
        Assert.Equal(1, status.ApprovalsGranted);
        Assert.Equal(1, status.GrantCount);
    }

    [Fact]
    public async Task Deny_PendingHello_SendsDeniedClosesAndPersistsNothing()
    {
        await using var harness = new Harness();
        await EnableAsync(harness);
        var connection = harness.Transport.Connect();
        connection.Enqueue(IntegrationWireMessage.Hello("denied-client", "Denied", "1.0", new[] { Capabilities.PadFull }));
        var pending = await connection.WaitForOutboundAsync(message => message.Type == MessageTypes.ApprovalPending);

        Assert.True(await harness.Service.DenyAsync(pending.RequestId!));
        Assert.False(await harness.Service.DenyAsync(pending.RequestId!));

        var result = await connection.WaitForOutboundAsync(message => message.Type == MessageTypes.ApprovalResult);
        Assert.False(result.Approved);
        Assert.Equal(ApprovalReasons.Denied, result.Reason);
        Assert.Equal(pending.RequestId, result.RequestId);
        await connection.WaitForDisposedAsync();
        await connection.WaitForHandlerAsync();

        Assert.Empty(harness.Service.GetPendingRequests());
        Assert.Empty(harness.Service.GetGrants());
        Assert.False(File.Exists(harness.Options.GrantsFilePath));
        Assert.Equal(1, harness.Service.GetStatus().ApprovalsDenied);
    }

    [Fact]
    public async Task ApprovalTimeout_SendsTimeoutAndCloses()
    {
        await using var harness = new Harness(approvalTimeoutMs: 120000);
        await EnableAsync(harness);
        var connection = harness.Transport.Connect();
        connection.Enqueue(IntegrationWireMessage.Hello("slow-client", "Slow", "1.0", new[] { Capabilities.PadFull }));
        var pending = await connection.WaitForOutboundAsync(message => message.Type == MessageTypes.ApprovalPending);

        harness.Time.Advance(TimeSpan.FromMilliseconds(119000));
        Assert.Single(harness.Service.GetPendingRequests());
        Assert.False(connection.Disposed);

        harness.Time.Advance(TimeSpan.FromMilliseconds(1000));

        // Sweep ticks are coalesced, not dropped: wait for every sweep pass triggered by the
        // advance instead of racing the wall-clock wait below.
        await WaitForSweepAsync(harness);

        var result = await connection.WaitForOutboundAsync(message => message.Type == MessageTypes.ApprovalResult);
        Assert.False(result.Approved);
        Assert.Equal(ApprovalReasons.Timeout, result.Reason);
        Assert.Equal(pending.RequestId, result.RequestId);
        await connection.WaitForDisposedAsync();
        await connection.WaitForHandlerAsync();

        Assert.Empty(harness.Service.GetPendingRequests());
        Assert.False(await harness.Service.ApproveAsync(pending.RequestId!));
        var status = harness.Service.GetStatus();
        Assert.Equal(1, status.ApprovalsDenied);
        Assert.Equal(0, status.PendingCount);
    }

    [Fact]
    public async Task ApprovalTimeout_TickDuringBlockedSweep_IsCoalescedAndStillProcessed()
    {
        await using var harness = new Harness(
            approvalTimeoutMs: 120000,
            maxStateMessagesPerSecond: 1,
            stateBurst: 1);
        harness.SeedGrant("writer", Capabilities.PadFull);
        await EnableAsync(harness);

        var applyCalls = 0;
        var blockedApplyStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseBlockedApply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Host.ApplyHandler = (_, _, _) =>
        {
            if (Interlocked.Increment(ref applyCalls) == 2)
            {
                blockedApplyStarted.TrySetResult();
                releaseBlockedApply.Task.Wait(TimeSpan.FromSeconds(10));
            }

            return IntegrationApplyResult.Ok;
        };

        // A coalesced frame gives the next sweep a host apply to block on.
        var writer = harness.Transport.Connect();
        writer.Enqueue(IntegrationWireMessage.Hello("writer", "Writer", "1.0", new[] { Capabilities.PadFull }));
        await writer.WaitForOutboundAsync(message => message.Type == MessageTypes.HelloOk);
        writer.Enqueue(IntegrationWireMessage.StateSet(1, new Dictionary<string, double> { [Pad.FaceSouth] = 1 }));
        await PingAsync(writer, 1);
        writer.Enqueue(IntegrationWireMessage.StateSet(2, new Dictionary<string, double> { [Pad.FaceEast] = 1 }));
        writer.Enqueue(IntegrationWireMessage.StateSet(3, new Dictionary<string, double> { [Pad.FaceWest] = 1 }));
        await PingAsync(writer, 2);

        // A pending approval with a 120 s deadline.
        var slow = harness.Transport.Connect();
        slow.Enqueue(IntegrationWireMessage.Hello("slow-client", "Slow", "1.0", new[] { Capabilities.PadFull }));
        var pending = await slow.WaitForOutboundAsync(message => message.Type == MessageTypes.ApprovalPending);

        // After one second the bucket refills; that tick flushes the coalesced frame and
        // blocks the sweep inside the host call.
        harness.Time.Advance(TimeSpan.FromMilliseconds(1000));
        await blockedApplyStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Ticks up to the deadline fire while that sweep is still in flight; they must be
        // coalesced into another pass rather than dropped.
        harness.Time.Advance(TimeSpan.FromMilliseconds(119000));
        releaseBlockedApply.TrySetResult();
        await WaitForSweepAsync(harness);

        var result = await slow.WaitForOutboundAsync(
            message => message.Type == MessageTypes.ApprovalResult && message.RequestId == pending.RequestId);
        Assert.False(result.Approved);
        Assert.Equal(ApprovalReasons.Timeout, result.Reason);
        await slow.WaitForDisposedAsync();
        await slow.WaitForHandlerAsync();
        Assert.Equal(1, harness.Service.GetStatus().ApprovalsDenied);
        Assert.Empty(harness.Service.GetPendingRequests());
    }

    [Fact]
    public async Task Disconnect_WhilePending_RemovesPendingRequest()
    {
        await using var harness = new Harness();
        await EnableAsync(harness);
        var connection = harness.Transport.Connect();
        connection.Enqueue(IntegrationWireMessage.Hello("gone-client", "Gone", "1.0", new[] { Capabilities.PadFull }));
        var pending = await connection.WaitForOutboundAsync(message => message.Type == MessageTypes.ApprovalPending);

        await connection.DisposeAsync();
        await connection.WaitForHandlerAsync();

        Assert.Empty(harness.Service.GetPendingRequests());
        Assert.False(await harness.Service.ApproveAsync(pending.RequestId!));
        Assert.Equal(0, harness.Service.GetStatus().ConnectedClients);
    }

    [Fact]
    public async Task Supersede_SecondHelloSameClient_SupersedesOldPendingConnection()
    {
        await using var harness = new Harness();
        await EnableAsync(harness);
        var first = harness.Transport.Connect();
        first.Enqueue(IntegrationWireMessage.Hello("same-client", "First", "1.0", new[] { Capabilities.PadFull }));
        var firstPending = await first.WaitForOutboundAsync(message => message.Type == MessageTypes.ApprovalPending);

        var second = harness.Transport.Connect();
        second.Enqueue(IntegrationWireMessage.Hello("same-client", "Second", "2.0", new[] { Capabilities.StateRead }));
        var secondPending = await second.WaitForOutboundAsync(message => message.Type == MessageTypes.ApprovalPending);

        Assert.NotEqual(firstPending.RequestId, secondPending.RequestId);
        var superseded = await first.WaitForOutboundAsync(message => message.Type == MessageTypes.ApprovalResult);
        Assert.False(superseded.Approved);
        Assert.Equal(ApprovalReasons.Superseded, superseded.Reason);
        Assert.Equal(firstPending.RequestId, superseded.RequestId);
        await first.WaitForDisposedAsync();
        await first.WaitForHandlerAsync();

        var request = Assert.Single(harness.Service.GetPendingRequests());
        Assert.Equal(secondPending.RequestId, request.RequestId);
        Assert.Equal(new[] { Capabilities.StateRead }, request.RequestedCapabilities);

        Assert.True(await harness.Service.ApproveAsync(secondPending.RequestId!));
        var helloOk = await second.WaitForOutboundAsync(message => message.Type == MessageTypes.HelloOk);
        Assert.Equal("same-client", helloOk.ClientId);
    }

    [Fact]
    public async Task Supersede_SecondHelloSameClient_ReleasesOldAppliedState()
    {
        await using var harness = new Harness();
        await EnableAsync(harness);
        var first = harness.Transport.Connect();
        await ApproveClientAsync(harness, first, "owner-client", "Owner", new[] { Capabilities.PadFull });
        first.Enqueue(IntegrationWireMessage.StateSet(1, new Dictionary<string, double> { [Pad.FaceSouth] = 1 }));
        await PingAsync(first, 1);
        Assert.Single(harness.Host.ApplyCalls);

        var second = harness.Transport.Connect();
        second.Enqueue(IntegrationWireMessage.Hello("owner-client", "Owner Again", "1.0", new[] { Capabilities.PadFull }));
        var helloOk = await second.WaitForOutboundAsync(message => message.Type == MessageTypes.HelloOk);

        Assert.Equal("owner-client", helloOk.ClientId);
        Assert.Contains("owner-client", harness.Host.ReleaseCalls);
        var result = await first.WaitForOutboundAsync(
            message => message.Type == MessageTypes.ApprovalResult && message.Approved == false);
        Assert.Equal(ApprovalReasons.Superseded, result.Reason);
        await first.WaitForDisposedAsync();
    }

    [Fact]
    public async Task PendingCap_RejectsAdditionalApprovalRequests()
    {
        await using var harness = new Harness(maxApprovalPending: 1);
        await EnableAsync(harness);
        var first = harness.Transport.Connect();
        first.Enqueue(IntegrationWireMessage.Hello("client-one", "One", "1.0", new[] { Capabilities.PadFull }));
        await first.WaitForOutboundAsync(message => message.Type == MessageTypes.ApprovalPending);

        var second = harness.Transport.Connect();
        second.Enqueue(IntegrationWireMessage.Hello("client-two", "Two", "1.0", new[] { Capabilities.PadFull }));

        var error = await second.WaitForOutboundAsync(message => message.Type == MessageTypes.Error);
        Assert.Equal(ErrorCodes.TooManyConnections, error.Code);
        Assert.Contains("pending approval", error.Message!, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(MessageTypes.Hello, error.RequestType);
        await second.WaitForDisposedAsync();
        Assert.Single(harness.Service.GetPendingRequests());
    }

    [Theory]
    [InlineData("Bad-Id", "Valid Name", "1.0", new[] { "pad.full" }, 1, ErrorCodes.InvalidClientId)]
    [InlineData("good-id", "", "1.0", new[] { "pad.full" }, 1, ErrorCodes.InvalidMessage)]
    [InlineData("good-id", "Aim\u202E Assist", "1.0", new[] { "pad.full" }, 1, ErrorCodes.InvalidMessage)]
    [InlineData("good-id", "Aim\u200B Assist", "1.0", new[] { "pad.full" }, 1, ErrorCodes.InvalidMessage)]
    [InlineData("good-id", "Valid Name", "1234567890123456789012345678901234567890", new[] { "pad.full" }, 1, ErrorCodes.InvalidMessage)]
    [InlineData("good-id", "Valid Name", "1.0", new[] { "pad.full", "unknown.cap" }, 1, ErrorCodes.InvalidCapability)]
    [InlineData("good-id", "Valid Name", "1.0", new string[0], 1, ErrorCodes.InvalidCapability)]
    [InlineData("good-id", "Valid Name", "1.0", new[] { "pad.full", "pad.full" }, 1, ErrorCodes.InvalidCapability)]
    [InlineData("good-id", "Valid Name", "1.0", new[] { "pad.full" }, 2, ErrorCodes.ProtocolVersion)]
    public async Task Hello_InvalidFields_ReturnsErrorAndCloses(
        string clientId,
        string clientName,
        string clientVersion,
        string[] capabilities,
        int protocolVersion,
        string expectedCode)
    {
        await using var harness = new Harness();
        await EnableAsync(harness);
        var connection = harness.Transport.Connect();
        var hello = IntegrationWireMessage.Hello(clientId, clientName, clientVersion, capabilities);
        hello.ProtocolVersion = protocolVersion;
        connection.Enqueue(hello);

        var error = await connection.WaitForOutboundAsync(message => message.Type == MessageTypes.Error);
        Assert.Equal(expectedCode, error.Code);
        Assert.Equal(MessageTypes.Hello, error.RequestType);
        await connection.WaitForDisposedAsync();
        await connection.WaitForHandlerAsync();
        Assert.Empty(harness.Service.GetPendingRequests());
        Assert.Empty(harness.Service.GetGrants());
    }

    [Fact]
    public async Task FirstMessageNotHello_ReturnsHelloRequiredAndCloses()
    {
        await using var harness = new Harness();
        await EnableAsync(harness);
        var connection = harness.Transport.Connect();
        connection.Enqueue(IntegrationWireMessage.Ping(5));

        var error = await connection.WaitForOutboundAsync(message => message.Type == MessageTypes.Error);
        Assert.Equal(ErrorCodes.HelloRequired, error.Code);
        Assert.Equal(MessageTypes.Ping, error.RequestType);
        await connection.WaitForDisposedAsync();
    }

    [Fact]
    public async Task HelloTimeout_ClosesSilently()
    {
        await using var harness = new Harness(helloTimeoutMs: 5000);
        await EnableAsync(harness);
        var silent = harness.Transport.Connect();
        await WaitUntilAsync(() => harness.Service.GetStatus().ConnectedClients == 1);
        harness.Time.Advance(TimeSpan.FromMilliseconds(4999));
        Assert.False(silent.Disposed);
        Assert.Empty(silent.OutboundLines);

        harness.Time.Advance(TimeSpan.FromMilliseconds(1));
        await silent.WaitForDisposedAsync();
        await silent.WaitForHandlerAsync();
        Assert.Empty(silent.OutboundLines);
        Assert.Equal(0, harness.Service.GetStatus().ConnectedClients);
    }

    [Fact]
    public async Task DuplicateHello_ReturnsInvalidMessageAndCloses()
    {
        await using var harness = new Harness();
        harness.SeedGrant("aim-assist", Capabilities.StateRead);
        await EnableAsync(harness);
        var connection = harness.Transport.Connect();
        connection.Enqueue(IntegrationWireMessage.Hello("aim-assist", "Aim", "1.0", new[] { Capabilities.StateRead }));
        await connection.WaitForOutboundAsync(message => message.Type == MessageTypes.HelloOk);

        connection.Enqueue(IntegrationWireMessage.Hello("aim-assist", "Aim", "1.0", new[] { Capabilities.StateRead }));

        var error = await connection.WaitForOutboundAsync(message => message.Type == MessageTypes.Error);
        Assert.Equal(ErrorCodes.InvalidMessage, error.Code);
        Assert.Contains("duplicate hello", error.Message!, StringComparison.OrdinalIgnoreCase);
        await connection.WaitForDisposedAsync();
    }

    // ---- decode / framing errors --------------------------------------------------------

    [Fact]
    public async Task InvalidJson_ReturnsInvalidMessageAndCloses()
    {
        await using var harness = new Harness();
        await EnableAsync(harness);
        var connection = harness.Transport.Connect();
        connection.EnqueueRaw("this is not json");

        var error = await connection.WaitForOutboundAsync(message => message.Type == MessageTypes.Error);
        Assert.Equal(ErrorCodes.InvalidMessage, error.Code);
        await connection.WaitForDisposedAsync();
    }

    [Fact]
    public async Task EnvelopeProtocolVersionMismatch_ReturnsProtocolVersionAndCloses()
    {
        await using var harness = new Harness();
        await EnableAsync(harness);
        var connection = harness.Transport.Connect();
        connection.EnqueueRaw("{\"v\":2,\"type\":\"ping\",\"id\":1}");

        var error = await connection.WaitForOutboundAsync(message => message.Type == MessageTypes.Error);
        Assert.Equal(ErrorCodes.ProtocolVersion, error.Code);
        await connection.WaitForDisposedAsync();
    }

    [Fact]
    public async Task UnknownTypeAndHostOnlyType_ReturnUnsupportedTypeAndKeepConnectionOpen()
    {
        await using var harness = new Harness();
        harness.SeedGrant("aim-assist", Capabilities.StateRead);
        await EnableAsync(harness);
        var connection = harness.Transport.Connect();
        connection.EnqueueRaw("{\"v\":1,\"type\":\"bogus.type\"}");

        var unknown = await connection.WaitForOutboundAsync(
            message => message.Type == MessageTypes.Error && message.RequestType == "bogus.type");
        Assert.Equal(ErrorCodes.UnsupportedType, unknown.Code);
        Assert.False(connection.Disposed);

        connection.EnqueueRaw("{\"v\":1,\"type\":\"pong\",\"id\":1}");
        var hostOnly = await connection.WaitForOutboundAsync(
            message => message.Type == MessageTypes.Error && message.RequestType == MessageTypes.Pong);
        Assert.Equal(ErrorCodes.UnsupportedType, hostOnly.Code);

        connection.Enqueue(IntegrationWireMessage.Hello("aim-assist", "Aim", "1.0", new[] { Capabilities.StateRead }));
        await connection.WaitForOutboundAsync(message => message.Type == MessageTypes.HelloOk);
    }

    [Fact]
    public async Task OversizeLine_ReturnsFrameTooLargeAndCloses()
    {
        await using var harness = new Harness();
        await EnableAsync(harness);
        var connection = harness.Transport.Connect();
        connection.EnqueueRaw(new string('a', IntegrationProtocol.MaxLineBytes + 1));

        var error = await connection.WaitForOutboundAsync(message => message.Type == MessageTypes.Error);
        Assert.Equal(ErrorCodes.FrameTooLarge, error.Code);
        await connection.WaitForDisposedAsync();
    }

    [Fact]
    public async Task Ping_AfterHello_ReturnsPongWithSameId()
    {
        await using var harness = new Harness();
        harness.SeedGrant("aim-assist", Capabilities.StateRead);
        await EnableAsync(harness);
        var connection = harness.Transport.Connect();
        connection.Enqueue(IntegrationWireMessage.Hello("aim-assist", "Aim", "1.0", new[] { Capabilities.StateRead }));
        await connection.WaitForOutboundAsync(message => message.Type == MessageTypes.HelloOk);

        var pong = await PingAsync(connection, 42);
        Assert.Equal(42, pong.Id);

        connection.EnqueueRaw("{\"v\":1,\"type\":\"ping\"}");
        var error = await connection.WaitForOutboundAsync(message => message.Type == MessageTypes.Error);
        Assert.Equal(ErrorCodes.InvalidMessage, error.Code);
        Assert.Equal(MessageTypes.Ping, error.RequestType);
        Assert.False(connection.Disposed);
    }

    [Fact]
    public async Task WhileAwaitingApproval_PingAnswered_OtherMessagesRejectedWithCapabilityRequired()
    {
        await using var harness = new Harness();
        await EnableAsync(harness);
        var connection = harness.Transport.Connect();
        connection.Enqueue(IntegrationWireMessage.Hello("pending-client", "Pending", "1.0", new[] { Capabilities.PadFull }));
        await connection.WaitForOutboundAsync(message => message.Type == MessageTypes.ApprovalPending);

        var pong = await PingAsync(connection, 9);
        Assert.Equal(9, pong.Id);

        connection.Enqueue(IntegrationWireMessage.StateSet(1, new Dictionary<string, double>()));
        var error = await connection.WaitForOutboundAsync(message => message.Type == MessageTypes.Error);
        Assert.Equal(ErrorCodes.CapabilityRequired, error.Code);
        Assert.Equal(MessageTypes.StateSet, error.RequestType);
        Assert.False(connection.Disposed);
        Assert.Empty(harness.Host.ApplyCalls);
    }

    // ---- state.set ----------------------------------------------------------------------

    [Fact]
    public async Task StateSet_Approved_AppliesToHostAndRenewsLease()
    {
        await using var harness = new Harness();
        await EnableAsync(harness);
        var connection = harness.Transport.Connect();
        await ApproveClientAsync(
            harness,
            connection,
            "aim-assist",
            "Aim Assist",
            new[] { Capabilities.PadFull, Capabilities.StateRead });

        connection.Enqueue(IntegrationWireMessage.StateSet(
            1,
            new Dictionary<string, double> { [Pad.FaceSouth] = 1, [Pad.RightStickX] = 0.5 }));
        await PingAsync(connection, 1);

        var call = Assert.Single(harness.Host.ApplyCalls);
        Assert.Equal("aim-assist", call.ClientId);
        Assert.Equal(new[] { Capabilities.PadFull, Capabilities.StateRead }, call.Capabilities);
        Assert.Equal(1, call.Controls[Pad.FaceSouth]);
        Assert.Equal(0.5, call.Controls[Pad.RightStickX]);

        var status = harness.Service.GetStatus();
        Assert.Equal(1, status.AcceptedStateFrames);
        Assert.Equal(0, status.RejectedStateFrames);
        Assert.Equal(1, status.AppliedClients);
        Assert.Equal(0, status.CoalescedFrames);
    }

    [Fact]
    public async Task StateSet_NotGrantedControl_ReturnsInvalidState_ThenCorrectedFrameWithSameSeqApplies()
    {
        await using var harness = new Harness();
        await EnableAsync(harness);
        var connection = harness.Transport.Connect();
        await ApproveClientAsync(
            harness,
            connection,
            "right-stick",
            "Right Stick",
            new[] { Capabilities.PadAnalogRight, Capabilities.StateRead });

        connection.Enqueue(IntegrationWireMessage.StateSet(1, new Dictionary<string, double> { [Pad.FaceSouth] = 1 }));
        var error = await connection.WaitForOutboundAsync(message => message.Type == MessageTypes.Error);
        Assert.Equal(ErrorCodes.InvalidState, error.Code);
        Assert.Equal(1, error.Seq);
        Assert.Equal(MessageTypes.StateSet, error.RequestType);
        Assert.Contains("Pad.FaceSouth", error.Message!, StringComparison.Ordinal);
        Assert.Empty(harness.Host.ApplyCalls);
        Assert.Equal(1, harness.Service.GetStatus().RejectedStateFrames);

        connection.Enqueue(IntegrationWireMessage.StateSet(1, new Dictionary<string, double> { [Pad.RightStickX] = -1 }));
        await PingAsync(connection, 1);

        var call = Assert.Single(harness.Host.ApplyCalls);
        Assert.Equal(-1, call.Controls[Pad.RightStickX]);
        Assert.Equal(1, harness.Service.GetStatus().AcceptedStateFrames);
    }

    [Fact]
    public async Task StateSet_OutOfRangeValue_ReturnsInvalidState()
    {
        await using var harness = new Harness();
        await EnableAsync(harness);
        var connection = harness.Transport.Connect();
        await ApproveClientAsync(harness, connection, "bad-value", "Bad Value", new[] { Capabilities.PadFull });

        connection.Enqueue(IntegrationWireMessage.StateSet(1, new Dictionary<string, double> { [Pad.LeftStickX] = 1.5 }));

        var error = await connection.WaitForOutboundAsync(message => message.Type == MessageTypes.Error);
        Assert.Equal(ErrorCodes.InvalidState, error.Code);
        Assert.Equal(MessageTypes.StateSet, error.RequestType);
        Assert.Empty(harness.Host.ApplyCalls);
    }

    [Fact]
    public async Task StateSet_ReadOnlyCapability_ReturnsCapabilityRequired()
    {
        await using var harness = new Harness();
        harness.SeedGrant("reader", Capabilities.StateRead);
        await EnableAsync(harness);
        var connection = harness.Transport.Connect();
        connection.Enqueue(IntegrationWireMessage.Hello("reader", "Reader", "1.0", new[] { Capabilities.StateRead }));
        await connection.WaitForOutboundAsync(message => message.Type == MessageTypes.HelloOk);

        connection.Enqueue(IntegrationWireMessage.StateSet(1, new Dictionary<string, double>()));

        var error = await connection.WaitForOutboundAsync(message => message.Type == MessageTypes.Error);
        Assert.Equal(ErrorCodes.CapabilityRequired, error.Code);
        Assert.Equal(MessageTypes.StateSet, error.RequestType);
        Assert.Equal(1, error.Seq);
        Assert.Empty(harness.Host.ApplyCalls);
    }

    [Fact]
    public async Task StateSet_MissingSeqIsInvalidMessage_ZeroOrNegativeSeqIsInvalidState()
    {
        await using var harness = new Harness();
        harness.SeedGrant("aim-assist", Capabilities.PadFull);
        await EnableAsync(harness);
        var connection = harness.Transport.Connect();
        connection.Enqueue(IntegrationWireMessage.Hello("aim-assist", "Aim", "1.0", new[] { Capabilities.PadFull }));
        await connection.WaitForOutboundAsync(message => message.Type == MessageTypes.HelloOk);

        connection.EnqueueRaw("{\"v\":1,\"type\":\"state.set\",\"controls\":{}}");
        var missing = await connection.WaitForOutboundAsync(
            message => message.Type == MessageTypes.Error && message.Seq is null);
        Assert.Equal(ErrorCodes.InvalidMessage, missing.Code);
        Assert.Equal(MessageTypes.StateSet, missing.RequestType);

        connection.Enqueue(IntegrationWireMessage.StateSet(0, new Dictionary<string, double>()));
        var zero = await connection.WaitForOutboundAsync(
            message => message.Type == MessageTypes.Error && message.Seq == 0);
        Assert.Equal(ErrorCodes.InvalidState, zero.Code);
        Assert.Equal(MessageTypes.StateSet, zero.RequestType);
        Assert.Equal("state.set seq must be 1 or greater.", zero.Message);

        connection.Enqueue(IntegrationWireMessage.StateSet(-1, new Dictionary<string, double>()));
        var negative = await connection.WaitForOutboundAsync(
            message => message.Type == MessageTypes.Error && message.Seq == -1);
        Assert.Equal(ErrorCodes.InvalidState, negative.Code);
        Assert.Equal(MessageTypes.StateSet, negative.RequestType);
        Assert.False(connection.Disposed);
        Assert.Empty(harness.Host.ApplyCalls);
        Assert.Equal(0, harness.Service.GetStatus().AcceptedStateFrames);

        // seq 1 is the first accepted frame.
        connection.Enqueue(IntegrationWireMessage.StateSet(1, new Dictionary<string, double>()));
        await PingAsync(connection, 1);
        Assert.Single(harness.Host.ApplyCalls);
        Assert.Equal(1, harness.Service.GetStatus().AcceptedStateFrames);
    }

    [Fact]
    public async Task StateSet_StaleSeq_DroppedSilently()
    {
        await using var harness = new Harness();
        await EnableAsync(harness);
        var connection = harness.Transport.Connect();
        await ApproveClientAsync(harness, connection, "aim-assist", "Aim", new[] { Capabilities.PadFull });

        connection.Enqueue(IntegrationWireMessage.StateSet(5, new Dictionary<string, double> { [Pad.FaceSouth] = 1 }));
        await PingAsync(connection, 1);
        connection.Enqueue(IntegrationWireMessage.StateSet(5, new Dictionary<string, double> { [Pad.FaceEast] = 1 }));
        connection.Enqueue(IntegrationWireMessage.StateSet(4, new Dictionary<string, double> { [Pad.FaceWest] = 1 }));
        await PingAsync(connection, 2);

        Assert.Single(harness.Host.ApplyCalls);
        Assert.Equal(1, harness.Host.ApplyCalls[0].Controls[Pad.FaceSouth]);
        Assert.Equal(2, harness.Service.GetStatus().CoalescedFrames);
    }

    [Fact]
    public async Task StateSet_EmptyControls_AppliesNeutralState()
    {
        await using var harness = new Harness();
        await EnableAsync(harness);
        var connection = harness.Transport.Connect();
        await ApproveClientAsync(harness, connection, "aim-assist", "Aim", new[] { Capabilities.PadFull });

        connection.Enqueue(IntegrationWireMessage.StateSet(1, new Dictionary<string, double>()));
        await PingAsync(connection, 1);

        var call = Assert.Single(harness.Host.ApplyCalls);
        Assert.Empty(call.Controls);
    }

    [Fact]
    public async Task StateSet_HostRejects_ReturnsErrorWithHostCode()
    {
        await using var harness = new Harness();
        harness.Host.ApplyResult = IntegrationApplyResult.Fail(ErrorCodes.AnalogRightBusy, "right stick is owned by another client.");
        await EnableAsync(harness);
        var connection = harness.Transport.Connect();
        await ApproveClientAsync(harness, connection, "aim-assist", "Aim", new[] { Capabilities.PadAnalogRight });

        connection.Enqueue(IntegrationWireMessage.StateSet(3, new Dictionary<string, double> { [Pad.RightStickY] = 0.25 }));

        var error = await connection.WaitForOutboundAsync(message => message.Type == MessageTypes.Error);
        Assert.Equal(ErrorCodes.AnalogRightBusy, error.Code);
        Assert.Equal(3, error.Seq);
        Assert.Equal(MessageTypes.StateSet, error.RequestType);
        Assert.Equal(0, harness.Service.GetStatus().AppliedClients);
        Assert.False(connection.Disposed);
    }

    [Fact]
    public async Task StateSet_StateValueIsCopiedForHost()
    {
        await using var harness = new Harness();
        await EnableAsync(harness);
        var connection = harness.Transport.Connect();
        await ApproveClientAsync(harness, connection, "aim-assist", "Aim", new[] { Capabilities.PadFull });
        var controls = new Dictionary<string, double> { [Pad.LeftTrigger] = 0.75 };

        connection.Enqueue(IntegrationWireMessage.StateSet(1, controls));
        await PingAsync(connection, 1);
        controls[Pad.LeftTrigger] = 0;

        Assert.Equal(0.75, Assert.Single(harness.Host.ApplyCalls).Controls[Pad.LeftTrigger]);
    }

    // ---- lease + rate limit -------------------------------------------------------------

    [Fact]
    public async Task LeaseExpiry_ReleasesHostState_IncrementsCounter_PushesBridgeStatus()
    {
        await using var harness = new Harness(leaseTtlMs: 1000);
        await EnableAsync(harness);
        var connection = harness.Transport.Connect();
        await ApproveClientAsync(harness, connection, "aim-assist", "Aim", new[] { Capabilities.PadFull });
        connection.Enqueue(IntegrationWireMessage.StateSet(1, new Dictionary<string, double> { [Pad.FaceSouth] = 1 }));
        await PingAsync(connection, 1);
        Assert.Equal(1, harness.Service.GetStatus().AppliedClients);
        var releaseCountBefore = harness.Host.ReleaseCalls.Count;

        harness.Time.Advance(TimeSpan.FromMilliseconds(1000));

        await WaitForSweepAsync(harness);
        Assert.True(harness.Service.GetStatus().ExpiredLeases >= 1);
        Assert.True(harness.Host.ReleaseCalls.Count > releaseCountBefore);
        Assert.Contains("aim-assist", harness.Host.ReleaseCalls);
        Assert.Equal(0, harness.Service.GetStatus().AppliedClients);
        var status = await connection.WaitForOutboundAsync(message => message.Type == MessageTypes.BridgeStatus);
        Assert.True(status.BridgeEnabled);
        Assert.True(status.TargetProcessGateOpen);
    }

    [Fact]
    public async Task StateSet_RenewsLease()
    {
        await using var harness = new Harness(leaseTtlMs: 1000);
        await EnableAsync(harness);
        var connection = harness.Transport.Connect();
        await ApproveClientAsync(harness, connection, "aim-assist", "Aim", new[] { Capabilities.PadFull });
        connection.Enqueue(IntegrationWireMessage.StateSet(1, new Dictionary<string, double> { [Pad.FaceSouth] = 1 }));
        await PingAsync(connection, 1);

        harness.Time.Advance(TimeSpan.FromMilliseconds(800));
        connection.Enqueue(IntegrationWireMessage.StateSet(2, new Dictionary<string, double> { [Pad.FaceSouth] = 0 }));
        await PingAsync(connection, 2);
        harness.Time.Advance(TimeSpan.FromMilliseconds(800));

        Assert.Equal(2, harness.Host.ApplyCalls.Count);
        Assert.Equal(0, harness.Service.GetStatus().ExpiredLeases);
        Assert.Equal(1, harness.Service.GetStatus().AppliedClients);
    }

    [Fact]
    public async Task RateLimit_CoalescesLatestFrame_AndAppliesWhenTokensRefill()
    {
        await using var harness = new Harness(maxStateMessagesPerSecond: 10, stateBurst: 2);
        await EnableAsync(harness);
        var connection = harness.Transport.Connect();
        await ApproveClientAsync(harness, connection, "aim-assist", "Aim", new[] { Capabilities.PadFull });

        connection.Enqueue(IntegrationWireMessage.StateSet(1, new Dictionary<string, double> { [Pad.FaceSouth] = 1 }));
        connection.Enqueue(IntegrationWireMessage.StateSet(2, new Dictionary<string, double> { [Pad.FaceEast] = 1 }));
        connection.Enqueue(IntegrationWireMessage.StateSet(3, new Dictionary<string, double> { [Pad.FaceWest] = 1 }));
        connection.Enqueue(IntegrationWireMessage.StateSet(4, new Dictionary<string, double> { [Pad.FaceNorth] = 1 }));
        await PingAsync(connection, 1);

        Assert.Equal(2, harness.Host.ApplyCalls.Count);
        Assert.True(harness.Service.GetStatus().CoalescedFrames >= 2);
        Assert.Equal(1, harness.Service.GetStatus().AppliedClients);

        harness.Time.Advance(TimeSpan.FromMilliseconds(100));

        await WaitForSweepAsync(harness);
        Assert.Equal(3, harness.Host.ApplyCalls.Count);
        var latest = harness.Host.ApplyCalls[^1];
        Assert.True(latest.Controls.ContainsKey(Pad.FaceNorth));
        Assert.False(latest.Controls.ContainsKey(Pad.FaceWest));
        Assert.Equal(1, harness.Service.GetStatus().AppliedClients);
    }

    // ---- state.get / release ------------------------------------------------------------

    [Fact]
    public async Task StateGet_WithoutStateRead_ReturnsCapabilityRequired()
    {
        await using var harness = new Harness();
        harness.SeedGrant("writer", Capabilities.PadFull);
        await EnableAsync(harness);
        var connection = harness.Transport.Connect();
        connection.Enqueue(IntegrationWireMessage.Hello("writer", "Writer", "1.0", new[] { Capabilities.PadFull }));
        await connection.WaitForOutboundAsync(message => message.Type == MessageTypes.HelloOk);

        connection.Enqueue(IntegrationWireMessage.StateGet(7));

        var error = await connection.WaitForOutboundAsync(message => message.Type == MessageTypes.Error);
        Assert.Equal(ErrorCodes.CapabilityRequired, error.Code);
        Assert.Equal(MessageTypes.StateGet, error.RequestType);
        Assert.False(connection.Disposed);
    }

    [Fact]
    public async Task StateGet_WithStateRead_ReturnsStateResultWithSnapshotAndGrantedCapabilities()
    {
        await using var harness = new Harness();
        harness.SeedGrant("reader", Capabilities.StateRead, Capabilities.PadFull);
        harness.Host.Snapshot = new IntegrationStateSnapshot(true, true, true, 3, 2, 4, false);
        await EnableAsync(harness);
        var connection = harness.Transport.Connect();
        connection.Enqueue(IntegrationWireMessage.Hello("reader", "Reader", "1.0", new[] { Capabilities.StateRead }));
        await connection.WaitForOutboundAsync(message => message.Type == MessageTypes.HelloOk);

        connection.Enqueue(IntegrationWireMessage.StateGet(7));

        var result = await connection.WaitForOutboundAsync(message => message.Type == MessageTypes.StateResult);
        Assert.Equal(7, result.Id);
        Assert.True(result.Applied);
        Assert.Null(result.Seq);
        Assert.True(result.BridgeEnabled);
        Assert.True(result.EmulationRunning);
        Assert.True(result.TranslationPaused);
        Assert.Equal(3, result.LatchedSlot);
        Assert.Equal(2, result.SelectedSlot);
        Assert.Equal(4, result.SlotCount);
        // The bridge's own gate is open because no target process is configured; the snapshot's
        // gate field is the host's copy and is not authoritative for clients.
        Assert.True(result.TargetProcessGateOpen);
        Assert.Equal(new[] { Capabilities.PadFull, Capabilities.StateRead }, result.GrantedCapabilities);

        connection.EnqueueRaw("{\"v\":1,\"type\":\"state.get\"}");
        var error = await connection.WaitForOutboundAsync(message => message.Type == MessageTypes.Error);
        Assert.Equal(ErrorCodes.InvalidMessage, error.Code);
        Assert.Equal(MessageTypes.StateGet, error.RequestType);
    }

    [Fact]
    public async Task StateRelease_ReleasesHostState_AndClearsLease()
    {
        await using var harness = new Harness();
        await EnableAsync(harness);
        var connection = harness.Transport.Connect();
        await ApproveClientAsync(harness, connection, "aim-assist", "Aim", new[] { Capabilities.PadFull });
        connection.Enqueue(IntegrationWireMessage.StateSet(1, new Dictionary<string, double> { [Pad.FaceSouth] = 1 }));
        await PingAsync(connection, 1);
        var releasesBefore = harness.Host.ReleaseCalls.Count;

        connection.Enqueue(IntegrationWireMessage.StateRelease());
        await PingAsync(connection, 2);

        Assert.True(harness.Host.ReleaseCalls.Count > releasesBefore);
        Assert.Contains("aim-assist", harness.Host.ReleaseCalls);
        Assert.Equal(0, harness.Service.GetStatus().AppliedClients);

        harness.Time.Advance(TimeSpan.FromMilliseconds(2000));
        Assert.Equal(0, harness.Service.GetStatus().ExpiredLeases);
        Assert.Single(harness.Host.ApplyCalls);
    }

    // ---- capabilities.request -----------------------------------------------------------

    [Fact]
    public async Task CapabilitiesRequest_AddsGrant_PersistsAndKeepsExistingCapabilitiesWorking()
    {
        await using var harness = new Harness();
        await EnableAsync(harness);
        var connection = harness.Transport.Connect();
        await ApproveClientAsync(harness, connection, "upgrader", "Upgrader", new[] { Capabilities.PadAnalogRight });

        connection.Enqueue(IntegrationWireMessage.StateSet(1, new Dictionary<string, double> { [Pad.RightStickX] = 0.5 }));
        await PingAsync(connection, 1);
        Assert.Single(harness.Host.ApplyCalls);

        connection.Enqueue(IntegrationWireMessage.CapabilitiesRequest(new[] { Capabilities.PadFull }));
        var pending = await connection.WaitForOutboundAsync(message =>
            message.Type == MessageTypes.ApprovalPending
            && message.RequestedCapabilities is not null
            && message.RequestedCapabilities.Contains(Capabilities.PadFull));
        Assert.Equal(new[] { Capabilities.PadFull }, pending.RequestedCapabilities);
        Assert.Equal(new[] { Capabilities.PadAnalogRight }, pending.AlreadyGranted);

        connection.Enqueue(IntegrationWireMessage.StateSet(2, new Dictionary<string, double> { [Pad.RightStickY] = -0.5 }));
        await PingAsync(connection, 2);
        Assert.Equal(2, harness.Host.ApplyCalls.Count);

        Assert.True(await harness.Service.ApproveAsync(pending.RequestId!));
        var approved = await connection.WaitForOutboundAsync(
            message => message.Type == MessageTypes.ApprovalResult && message.RequestId == pending.RequestId);
        Assert.True(approved.Approved);
        Assert.Equal(new[] { Capabilities.PadAnalogRight, Capabilities.PadFull }, approved.GrantedCapabilities);

        // Only one hello.ok was ever sent (on the initial handshake).
        Assert.Single(connection.DecodedOutbound(), message => message.Type == MessageTypes.HelloOk);

        connection.Enqueue(IntegrationWireMessage.StateSet(3, new Dictionary<string, double> { [Pad.FaceSouth] = 1 }));
        await PingAsync(connection, 3);
        var latest = harness.Host.ApplyCalls[^1];
        Assert.Equal(1, latest.Controls[Pad.FaceSouth]);
        Assert.Equal(new[] { Capabilities.PadAnalogRight, Capabilities.PadFull }, latest.Capabilities);

        var grant = Assert.Single(harness.Service.GetGrants());
        Assert.Equal(new[] { Capabilities.PadAnalogRight, Capabilities.PadFull }, grant.Capabilities);
        Assert.Contains("pad.full", harness.ReadGrantsFile(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task CapabilitiesRequest_AlreadyGranted_ReturnsApprovedResultDirectly()
    {
        await using var harness = new Harness();
        harness.SeedGrant("reader", Capabilities.StateRead);
        await EnableAsync(harness);
        var connection = harness.Transport.Connect();
        connection.Enqueue(IntegrationWireMessage.Hello("reader", "Reader", "1.0", new[] { Capabilities.StateRead }));
        await connection.WaitForOutboundAsync(message => message.Type == MessageTypes.HelloOk);

        connection.Enqueue(IntegrationWireMessage.CapabilitiesRequest(new[] { Capabilities.StateRead }));

        var approved = await connection.WaitForOutboundAsync(message => message.Type == MessageTypes.ApprovalResult);
        Assert.True(approved.Approved);
        Assert.Equal(new[] { Capabilities.StateRead }, approved.GrantedCapabilities);
        Assert.Empty(harness.Service.GetPendingRequests());
    }

    [Fact]
    public async Task CapabilitiesRequest_UnknownCapability_ReturnsInvalidCapabilityAndStaysOpen()
    {
        await using var harness = new Harness();
        harness.SeedGrant("reader", Capabilities.StateRead);
        await EnableAsync(harness);
        var connection = harness.Transport.Connect();
        connection.Enqueue(IntegrationWireMessage.Hello("reader", "Reader", "1.0", new[] { Capabilities.StateRead }));
        await connection.WaitForOutboundAsync(message => message.Type == MessageTypes.HelloOk);

        connection.Enqueue(IntegrationWireMessage.CapabilitiesRequest(new[] { "not.a.cap" }));

        var error = await connection.WaitForOutboundAsync(message => message.Type == MessageTypes.Error);
        Assert.Equal(ErrorCodes.InvalidCapability, error.Code);
        Assert.Equal(MessageTypes.CapabilitiesRequest, error.RequestType);
        Assert.False(connection.Disposed);
        Assert.Empty(harness.Service.GetPendingRequests());
    }

    [Fact]
    public async Task Deny_CapabilitiesRequest_KeepsApprovedConnectionOpen()
    {
        await using var harness = new Harness();
        await EnableAsync(harness);
        var connection = harness.Transport.Connect();
        await ApproveClientAsync(harness, connection, "upgrader", "Upgrader", new[] { Capabilities.PadAnalogRight });
        connection.Enqueue(IntegrationWireMessage.CapabilitiesRequest(new[] { Capabilities.PadFull }));
        var pending = await connection.WaitForOutboundAsync(message =>
            message.Type == MessageTypes.ApprovalPending
            && message.RequestedCapabilities is not null
            && message.RequestedCapabilities.Contains(Capabilities.PadFull));

        Assert.True(await harness.Service.DenyAsync(pending.RequestId!));

        var denied = await connection.WaitForOutboundAsync(
            message => message.Type == MessageTypes.ApprovalResult && message.Approved == false);
        Assert.Equal(ApprovalReasons.Denied, denied.Reason);
        Assert.False(connection.Disposed);

        connection.Enqueue(IntegrationWireMessage.StateSet(2, new Dictionary<string, double> { [Pad.RightStickX] = 0.25 }));
        await PingAsync(connection, 1);
        Assert.Equal(0.25, Assert.Single(harness.Host.ApplyCalls).Controls[Pad.RightStickX]);
    }

    [Fact]
    public async Task ApprovalTimeout_CapabilitiesRequest_SendsTimeoutAndKeepsConnectionOpen()
    {
        await using var harness = new Harness(approvalTimeoutMs: 1000);
        await EnableAsync(harness);
        var connection = harness.Transport.Connect();
        await ApproveClientAsync(harness, connection, "upgrader", "Upgrader", new[] { Capabilities.PadAnalogRight });
        connection.Enqueue(IntegrationWireMessage.CapabilitiesRequest(new[] { Capabilities.PadFull }));
        await connection.WaitForOutboundAsync(message =>
            message.Type == MessageTypes.ApprovalPending
            && message.RequestedCapabilities is not null
            && message.RequestedCapabilities.Contains(Capabilities.PadFull));

        harness.Time.Advance(TimeSpan.FromMilliseconds(1000));

        var denied = await connection.WaitForOutboundAsync(
            message => message.Type == MessageTypes.ApprovalResult && message.Approved == false);
        Assert.Equal(ApprovalReasons.Timeout, denied.Reason);
        Assert.False(connection.Disposed);
        Assert.Empty(harness.Service.GetPendingRequests());
    }

    // ---- revoke -------------------------------------------------------------------------

    [Fact]
    public async Task Revoke_RemovesGrantReleasesStateAndClosesConnections()
    {
        await using var harness = new Harness();
        await EnableAsync(harness);
        var connection = harness.Transport.Connect();
        await ApproveClientAsync(harness, connection, "revoked-client", "Revoked", new[] { Capabilities.PadFull });
        connection.Enqueue(IntegrationWireMessage.StateSet(1, new Dictionary<string, double> { [Pad.FaceSouth] = 1 }));
        await PingAsync(connection, 1);
        Assert.Single(harness.Host.ApplyCalls);

        Assert.True(await harness.Service.RevokeAsync("revoked-client"));
        Assert.False(await harness.Service.RevokeAsync("revoked-client"));

        var result = await connection.WaitForOutboundAsync(
            message => message.Type == MessageTypes.ApprovalResult && message.Approved == false);
        Assert.Equal(ApprovalReasons.Revoked, result.Reason);
        await connection.WaitForDisposedAsync();
        await connection.WaitForHandlerAsync();

        Assert.Contains("revoked-client", harness.Host.ReleaseCalls);
        Assert.Empty(harness.Service.GetGrants());
        Assert.DoesNotContain("revoked-client", harness.ReadGrantsFile(), StringComparison.Ordinal);
        Assert.Equal(0, harness.Service.GetStatus().ConnectedClients);
    }

    [Fact]
    public async Task Revoke_PendingRequest_SendsRevokedAndCloses()
    {
        await using var harness = new Harness();
        await EnableAsync(harness);
        var connection = harness.Transport.Connect();
        await ApproveClientAsync(harness, connection, "pending-revoke", "Pending Revoke", new[] { Capabilities.PadAnalogRight });
        connection.Enqueue(IntegrationWireMessage.CapabilitiesRequest(new[] { Capabilities.PadFull }));
        var pending = await connection.WaitForOutboundAsync(message =>
            message.Type == MessageTypes.ApprovalPending
            && message.RequestedCapabilities is not null
            && message.RequestedCapabilities.Contains(Capabilities.PadFull));

        Assert.True(await harness.Service.RevokeAsync("pending-revoke"));

        var denied = await connection.WaitForOutboundAsync(
            message => message.Type == MessageTypes.ApprovalResult && message.Approved == false);
        Assert.Equal(ApprovalReasons.Revoked, denied.Reason);
        Assert.Equal(pending.RequestId, denied.RequestId);
        Assert.Empty(harness.Service.GetPendingRequests());
        await connection.WaitForDisposedAsync();
    }

    // ---- target-process gate ------------------------------------------------------------

    [Fact]
    public async Task TargetProcessGate_ClosesOnProcessExit_ReleasesState_AndReopens()
    {
        await using var harness = new Harness(targetProcess: "game.exe");
        harness.Processes.SetProcesses(new RunningProcessInfo(100, "game"));
        await EnableAsync(harness);
        Assert.True(harness.Service.GetStatus().TargetProcessGateOpen);
        var connection = harness.Transport.Connect();
        await ApproveClientAsync(harness, connection, "aim-assist", "Aim", new[] { Capabilities.PadFull });
        connection.Enqueue(IntegrationWireMessage.StateSet(1, new Dictionary<string, double> { [Pad.FaceSouth] = 1 }));
        await PingAsync(connection, 1);
        Assert.Single(harness.Host.ApplyCalls);

        harness.Processes.SetProcesses();
        harness.Time.Advance(TimeSpan.FromMilliseconds(500));

        Assert.False(harness.Service.GetStatus().TargetProcessGateOpen);
        Assert.Contains("aim-assist", harness.Host.ReleaseCalls);
        var closedStatus = await connection.WaitForOutboundAsync(
            message => message.Type == MessageTypes.BridgeStatus && message.TargetProcessGateOpen == false);
        Assert.False(closedStatus.TargetProcessGateOpen);
        Assert.Equal(0, harness.Service.GetStatus().AppliedClients);

        connection.Enqueue(IntegrationWireMessage.StateSet(2, new Dictionary<string, double> { [Pad.FaceEast] = 1 }));
        await PingAsync(connection, 2);
        Assert.Single(harness.Host.ApplyCalls);
        Assert.Equal(2, harness.Service.GetStatus().AcceptedStateFrames);
        Assert.DoesNotContain(connection.DecodedOutbound(), message => message.Type == MessageTypes.Error);

        harness.Processes.SetProcesses(new RunningProcessInfo(101, "game"));
        harness.Time.Advance(TimeSpan.FromMilliseconds(500));

        Assert.True(harness.Service.GetStatus().TargetProcessGateOpen);
        var openStatus = await connection.WaitForOutboundAsync(
            message => message.Type == MessageTypes.BridgeStatus && message.TargetProcessGateOpen == true);
        Assert.True(openStatus.TargetProcessGateOpen);
        Assert.Single(harness.Host.ApplyCalls);

        connection.Enqueue(IntegrationWireMessage.StateSet(3, new Dictionary<string, double> { [Pad.FaceWest] = 1 }));
        await PingAsync(connection, 3);
        Assert.Equal(2, harness.Host.ApplyCalls.Count);
    }

    [Fact]
    public async Task TargetProcessGate_MatchesExecutablePath_AndKeepsPreviousStateOnSourceFailure()
    {
        await using var harness = new Harness(targetProcess: @"C:\Games\Target.exe");
        harness.Processes.SetProcesses(new RunningProcessInfo(100, "Target", @"C:\Games\Target.exe"));
        await EnableAsync(harness);
        Assert.True(harness.Service.GetStatus().TargetProcessGateOpen);

        harness.Processes.SetProcesses(new RunningProcessInfo(101, "Other", @"C:\Games\Other.exe"));
        harness.Time.Advance(TimeSpan.FromMilliseconds(500));
        Assert.False(harness.Service.GetStatus().TargetProcessGateOpen);

        harness.Processes.ThrowOnGet = new InvalidOperationException("process enumeration failed");
        harness.Time.Advance(TimeSpan.FromMilliseconds(500));
        Assert.False(harness.Service.GetStatus().TargetProcessGateOpen);

        harness.Processes.ThrowOnGet = null;
        harness.Processes.SetProcesses(new RunningProcessInfo(102, "target"));
        harness.Time.Advance(TimeSpan.FromMilliseconds(500));
        Assert.True(harness.Service.GetStatus().TargetProcessGateOpen);
    }

    [Fact]
    public async Task SetTargetProcess_UpdatesStatusAndGate()
    {
        await using var harness = new Harness();
        await EnableAsync(harness);
        Assert.True(harness.Service.GetStatus().TargetProcessGateOpen);
        Assert.Equal(string.Empty, harness.Service.GetStatus().TargetProcess);

        harness.Service.SetTargetProcess("game.exe");
        Assert.Equal("game.exe", harness.Service.GetStatus().TargetProcess);
        Assert.False(harness.Service.GetStatus().TargetProcessGateOpen);

        harness.Service.SetTargetProcess(null);
        Assert.Equal(string.Empty, harness.Service.GetStatus().TargetProcess);
        Assert.True(harness.Service.GetStatus().TargetProcessGateOpen);
    }

    // ---- host state changes -------------------------------------------------------------

    [Fact]
    public async Task NotifyHostStateChanged_SelectedSlotChange_ReleasesStateAndPushesStatus()
    {
        await using var harness = new Harness();
        await EnableAsync(harness);
        var connection = harness.Transport.Connect();
        await ApproveClientAsync(harness, connection, "aim-assist", "Aim", new[] { Capabilities.PadFull });
        connection.Enqueue(IntegrationWireMessage.StateSet(1, new Dictionary<string, double> { [Pad.FaceSouth] = 1 }));
        await PingAsync(connection, 1);
        var releasesBefore = harness.Host.ReleaseCalls.Count;

        harness.Host.Snapshot = harness.Host.Snapshot with { SelectedSlot = 2 };
        harness.Service.NotifyHostStateChanged();

        Assert.True(harness.Host.ReleaseCalls.Count > releasesBefore);
        Assert.Equal(0, harness.Service.GetStatus().AppliedClients);
        var status = await connection.WaitForOutboundAsync(
            message => message.Type == MessageTypes.BridgeStatus && message.SelectedSlot == 2);
        Assert.Equal(2, status.SelectedSlot);
        Assert.True(status.BridgeEnabled);
    }

    [Fact]
    public async Task NotifyHostStateChanged_EmulationStoppedOrTranslationPaused_ReleasesState()
    {
        await using var harness = new Harness();
        await EnableAsync(harness);
        var connection = harness.Transport.Connect();
        await ApproveClientAsync(harness, connection, "aim-assist", "Aim", new[] { Capabilities.PadFull });

        connection.Enqueue(IntegrationWireMessage.StateSet(1, new Dictionary<string, double> { [Pad.FaceSouth] = 1 }));
        await PingAsync(connection, 1);
        var releasesBefore = harness.Host.ReleaseCalls.Count;
        harness.Host.Snapshot = harness.Host.Snapshot with { EmulationRunning = false };
        harness.Service.NotifyHostStateChanged();
        Assert.True(harness.Host.ReleaseCalls.Count > releasesBefore);
        Assert.Equal(0, harness.Service.GetStatus().AppliedClients);
        await connection.WaitForOutboundAsync(
            message => message.Type == MessageTypes.BridgeStatus && message.EmulationRunning == false);

        harness.Host.Snapshot = harness.Host.Snapshot with { EmulationRunning = true, TranslationPaused = true };
        harness.Service.NotifyHostStateChanged();
        await connection.WaitForOutboundAsync(
            message => message.Type == MessageTypes.BridgeStatus && message.TranslationPaused == true);

        releasesBefore = harness.Host.ReleaseCalls.Count;
        connection.Enqueue(IntegrationWireMessage.StateSet(2, new Dictionary<string, double> { [Pad.FaceSouth] = 1 }));
        await PingAsync(connection, 2);
        Assert.Equal(2, harness.Host.ApplyCalls.Count);
        harness.Host.Snapshot = harness.Host.Snapshot with { TranslationPaused = false, SlotCount = 2 };
        harness.Service.NotifyHostStateChanged();
        Assert.True(harness.Host.ReleaseCalls.Count > releasesBefore);
    }

    [Fact]
    public async Task NotifyHostStateChanged_NoChange_DoesNotPushOrRelease()
    {
        await using var harness = new Harness();
        await EnableAsync(harness);
        var connection = harness.Transport.Connect();
        await ApproveClientAsync(harness, connection, "aim-assist", "Aim", new[] { Capabilities.PadFull });
        connection.Enqueue(IntegrationWireMessage.StateSet(1, new Dictionary<string, double> { [Pad.FaceSouth] = 1 }));
        await PingAsync(connection, 1);
        var linesBefore = connection.OutboundLines.Count;
        var releasesBefore = harness.Host.ReleaseCalls.Count;

        harness.Service.NotifyHostStateChanged();
        await PingAsync(connection, 99);

        Assert.Equal(releasesBefore, harness.Host.ReleaseCalls.Count);
        Assert.DoesNotContain(
            connection.DecodedOutbound().Skip(linesBefore + 1),
            message => message.Type == MessageTypes.BridgeStatus);
        Assert.Equal(1, harness.Service.GetStatus().AppliedClients);
    }

    // ---- disable cleanup ----------------------------------------------------------------

    [Fact]
    public async Task Disable_ResolvesPending_ReleasesAppliedState_ClosesConnections()
    {
        await using var harness = new Harness();
        await EnableAsync(harness);
        var approved = harness.Transport.Connect();
        await ApproveClientAsync(harness, approved, "aim-assist", "Aim", new[] { Capabilities.PadFull });
        approved.Enqueue(IntegrationWireMessage.StateSet(1, new Dictionary<string, double> { [Pad.FaceSouth] = 1 }));
        await PingAsync(approved, 1);

        var pendingConnection = harness.Transport.Connect();
        pendingConnection.Enqueue(IntegrationWireMessage.Hello("pending-client", "Pending", "1.0", new[] { Capabilities.PadFull }));
        var pending = await pendingConnection.WaitForOutboundAsync(message => message.Type == MessageTypes.ApprovalPending);

        await harness.Service.DisableAsync();

        var denied = await pendingConnection.WaitForOutboundAsync(message => message.Type == MessageTypes.ApprovalResult);
        Assert.False(denied.Approved);
        Assert.Equal(ApprovalReasons.BridgeDisabled, denied.Reason);
        Assert.Equal(pending.RequestId, denied.RequestId);
        await pendingConnection.WaitForDisposedAsync();
        await approved.WaitForDisposedAsync();
        await approved.WaitForHandlerAsync();
        await pendingConnection.WaitForHandlerAsync();

        Assert.Contains("aim-assist", harness.Host.ReleaseCalls);
        Assert.Empty(harness.Service.GetPendingRequests());
        Assert.Equal(1, harness.Transport.StopCount);
        var status = harness.Service.GetStatus();
        Assert.False(status.Enabled);
        Assert.Equal(0, status.ConnectedClients);
        Assert.Equal(0, status.AppliedClients);
        Assert.Equal(0, status.PendingCount);
    }

    [Fact]
    public async Task Disconnect_ApprovedClient_ReleasesHostState()
    {
        await using var harness = new Harness();
        await EnableAsync(harness);
        var connection = harness.Transport.Connect();
        await ApproveClientAsync(harness, connection, "aim-assist", "Aim", new[] { Capabilities.PadFull });
        connection.Enqueue(IntegrationWireMessage.StateSet(1, new Dictionary<string, double> { [Pad.FaceSouth] = 1 }));
        await PingAsync(connection, 1);

        await connection.DisposeAsync();
        await connection.WaitForHandlerAsync();

        Assert.Contains("aim-assist", harness.Host.ReleaseCalls);
        var status = harness.Service.GetStatus();
        Assert.Equal(0, status.ConnectedClients);
        Assert.Equal(0, status.AppliedClients);
    }

    [Fact]
    public async Task Dispose_DisablesBridge()
    {
        var harness = new Harness();
        await EnableAsync(harness);
        await harness.Service.DisposeAsync();
        Assert.False(harness.Service.IsEnabled);
        Assert.Equal(1, harness.Transport.StopCount);
        await harness.Service.DisposeAsync();
        Assert.Equal(1, harness.Transport.StopCount);
        harness.Temp.Dispose();
    }

    [Fact]
    public async Task Dispose_SyncPath_DisablesBridgeOnce()
    {
        var harness = new Harness();
        await EnableAsync(harness);

        harness.Service.Dispose();
        harness.Service.Dispose();

        Assert.False(harness.Service.IsEnabled);
        Assert.Equal(1, harness.Transport.StopCount);
        await harness.Service.DisposeAsync();
        Assert.Equal(1, harness.Transport.StopCount);
        harness.Temp.Dispose();
    }

    // ---- M1: revoke / supersede request ids ---------------------------------------------

    [Fact]
    public async Task Revoke_AutoApprovedSession_SendsRevokedWithGeneratedRequestIdAndCloses()
    {
        await using var harness = new Harness();
        harness.SeedGrant("auto-client", Capabilities.PadFull);
        await EnableAsync(harness);
        var connection = harness.Transport.Connect();
        connection.Enqueue(IntegrationWireMessage.Hello("auto-client", "Auto", "1.0", new[] { Capabilities.PadFull }));
        await connection.WaitForOutboundAsync(message => message.Type == MessageTypes.HelloOk);
        Assert.DoesNotContain(connection.DecodedOutbound(), message => message.Type == MessageTypes.ApprovalResult);

        Assert.True(await harness.Service.RevokeAsync("auto-client"));

        var result = await connection.WaitForOutboundAsync(
            message => message.Type == MessageTypes.ApprovalResult && message.Approved == false);
        Assert.Equal(ApprovalReasons.Revoked, result.Reason);
        Assert.False(string.IsNullOrEmpty(result.RequestId));
        await connection.WaitForDisposedAsync();
        await connection.WaitForHandlerAsync();

        Assert.Single(
            connection.DecodedOutbound(),
            message => message.Type == MessageTypes.ApprovalResult && message.Approved == false);
        Assert.Equal(0, harness.Service.GetStatus().ConnectedClients);
        Assert.Empty(harness.Service.GetGrants());
    }

    [Fact]
    public async Task Supersede_AutoApprovedOwner_SendsSupersededWithGeneratedRequestIdAndCloses()
    {
        await using var harness = new Harness();
        harness.SeedGrant("owner-client", Capabilities.PadFull);
        await EnableAsync(harness);
        var first = harness.Transport.Connect();
        first.Enqueue(IntegrationWireMessage.Hello("owner-client", "Owner", "1.0", new[] { Capabilities.PadFull }));
        await first.WaitForOutboundAsync(message => message.Type == MessageTypes.HelloOk);

        var second = harness.Transport.Connect();
        second.Enqueue(IntegrationWireMessage.Hello("owner-client", "Owner", "2.0", new[] { Capabilities.PadFull }));
        await second.WaitForOutboundAsync(message => message.Type == MessageTypes.HelloOk);

        var superseded = await first.WaitForOutboundAsync(
            message => message.Type == MessageTypes.ApprovalResult && message.Approved == false);
        Assert.Equal(ApprovalReasons.Superseded, superseded.Reason);
        Assert.False(string.IsNullOrEmpty(superseded.RequestId));
        await first.WaitForDisposedAsync();
        await first.WaitForHandlerAsync();
        Assert.Single(
            first.DecodedOutbound(),
            message => message.Type == MessageTypes.ApprovalResult && message.Approved == false);
    }

    // ---- M2: host rejection does not consume seq or renew the lease ---------------------

    [Fact]
    public async Task StateSet_HostRejectsFirst_RetrySameSeqSucceeds_AndLeaseNotStarted()
    {
        await using var harness = new Harness(leaseTtlMs: 1000);
        var reject = true;
        harness.Host.ApplyHandler = (_, _, _) => reject
            ? IntegrationApplyResult.Fail(ErrorCodes.SlotUnavailable, "no slot available.")
            : IntegrationApplyResult.Ok;
        await EnableAsync(harness);
        var connection = harness.Transport.Connect();
        await ApproveClientAsync(harness, connection, "aim-assist", "Aim", new[] { Capabilities.PadFull });

        var controls = new Dictionary<string, double> { [Pad.FaceSouth] = 1 };
        connection.Enqueue(IntegrationWireMessage.StateSet(1, controls));
        var error = await connection.WaitForOutboundAsync(message => message.Type == MessageTypes.Error);
        Assert.Equal(ErrorCodes.SlotUnavailable, error.Code);
        Assert.Equal(1, error.Seq);
        Assert.Equal(MessageTypes.StateSet, error.RequestType);

        var status = harness.Service.GetStatus();
        Assert.Equal(1, status.RejectedStateFrames);
        Assert.Equal(0, status.AcceptedStateFrames);
        Assert.Equal(0, status.AppliedClients);
        var releaseCallsBefore = harness.Host.ReleaseCalls.Count;

        harness.Time.Advance(TimeSpan.FromMilliseconds(2000));
        await PingAsync(connection, 1);
        Assert.Equal(0, harness.Service.GetStatus().ExpiredLeases);
        Assert.Equal(releaseCallsBefore, harness.Host.ReleaseCalls.Count);
        Assert.Single(harness.Host.ApplyCalls);

        reject = false;
        connection.Enqueue(IntegrationWireMessage.StateSet(1, controls));
        await PingAsync(connection, 2);

        Assert.Equal(2, harness.Host.ApplyCalls.Count);
        Assert.Equal(1, harness.Host.ApplyCalls[^1].Controls[Pad.FaceSouth]);
        status = harness.Service.GetStatus();
        Assert.Equal(1, status.RejectedStateFrames);
        Assert.Equal(1, status.AcceptedStateFrames);
        Assert.Equal(1, status.AppliedClients);
        Assert.Equal(0, status.ExpiredLeases);
        Assert.Single(connection.DecodedOutbound(), message => message.Type == MessageTypes.Error);
    }

    // ---- M3: gate close racing an in-flight host apply ----------------------------------

    [Fact]
    public async Task GateClose_DuringInFlightHostApply_ReleasesContributedState()
    {
        await using var harness = new Harness(targetProcess: "game.exe");
        harness.Processes.SetProcesses(new RunningProcessInfo(100, "game"));
        var applyStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseApply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gateClosedInsideApply = false;
        harness.Host.ApplyHandler = (_, _, _) =>
        {
            applyStarted.TrySetResult();

            // Close the gate while the bridge is inside the host call: the poll timer
            // normally runs EvaluateGate on its own schedule.
            if (!gateClosedInsideApply)
            {
                gateClosedInsideApply = true;
                harness.Processes.SetProcesses();
                harness.Time.Advance(TimeSpan.FromMilliseconds(500));
            }

            releaseApply.Task.Wait(TimeSpan.FromSeconds(5));
            return IntegrationApplyResult.Ok;
        };
        await EnableAsync(harness);
        var connection = harness.Transport.Connect();
        await ApproveClientAsync(harness, connection, "aim-assist", "Aim", new[] { Capabilities.PadFull });

        connection.Enqueue(IntegrationWireMessage.StateSet(1, new Dictionary<string, double> { [Pad.FaceSouth] = 1 }));
        await applyStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        releaseApply.TrySetResult();
        await PingAsync(connection, 1);

        Assert.False(harness.Service.GetStatus().TargetProcessGateOpen);
        Assert.Contains("aim-assist", harness.Host.ReleaseCalls);
        Assert.Equal(0, harness.Service.GetStatus().AppliedClients);
        Assert.Equal(1, harness.Service.GetStatus().AcceptedStateFrames);
        Assert.False(connection.Disposed);
        Assert.DoesNotContain(connection.DecodedOutbound(), message => message.Type == MessageTypes.Error);
    }

    // ---- M4: coalesced sweep apply ordering ---------------------------------------------

    [Fact]
    public async Task CoalescedSweepApply_WhileBlockedInHost_NewerStateSetAppliesAfterIt()
    {
        await using var harness = new Harness(maxStateMessagesPerSecond: 1, stateBurst: 1);
        var applyCount = 0;
        var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Host.ApplyHandler = (_, _, _) =>
        {
            var call = Interlocked.Increment(ref applyCount);
            if (call == 2)
            {
                secondStarted.TrySetResult();
                releaseSecond.Task.Wait(TimeSpan.FromSeconds(10));
            }

            return IntegrationApplyResult.Ok;
        };
        await EnableAsync(harness);
        var connection = harness.Transport.Connect();
        await ApproveClientAsync(harness, connection, "aim-assist", "Aim", new[] { Capabilities.PadFull });

        // seq 1 consumes the only token; seq 2 and seq 3 are rate limited and coalesce to seq 3.
        connection.Enqueue(IntegrationWireMessage.StateSet(1, new Dictionary<string, double> { [Pad.FaceSouth] = 1 }));
        await PingAsync(connection, 1);
        connection.Enqueue(IntegrationWireMessage.StateSet(2, new Dictionary<string, double> { [Pad.FaceEast] = 1 }));
        connection.Enqueue(IntegrationWireMessage.StateSet(3, new Dictionary<string, double> { [Pad.FaceWest] = 1 }));
        await PingAsync(connection, 2);
        Assert.Single(harness.Host.ApplyCalls);

        // Refill the bucket and let the sweep flush the coalesced seq 3; it blocks in the host.
        harness.Time.Advance(TimeSpan.FromMilliseconds(1100));
        await secondStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // A newer state.set (seq 4) arrives while the sweep apply is still in flight.
        harness.Time.Advance(TimeSpan.FromMilliseconds(1100));
        connection.Enqueue(IntegrationWireMessage.StateSet(4, new Dictionary<string, double> { [Pad.FaceNorth] = 1 }));
        releaseSecond.TrySetResult();
        await PingAsync(connection, 3);

        await WaitUntilAsync(() => harness.Host.ApplyCalls.Count == 3);
        var calls = harness.Host.ApplyCalls;
        Assert.True(calls[1].Controls.ContainsKey(Pad.FaceWest));
        Assert.True(calls[2].Controls.ContainsKey(Pad.FaceNorth));
        Assert.False(calls[2].Controls.ContainsKey(Pad.FaceWest));
        Assert.Equal(1, harness.Service.GetStatus().AppliedClients);
    }

    // ---- M5: lifecycle serialisation ----------------------------------------------------

    [Fact]
    public async Task Enable_ConcurrentCalls_StartTransportOnceAndAllComplete()
    {
        await using var harness = new Harness();

        var tasks = Enumerable.Range(0, 5).Select(_ => harness.Service.EnableAsync()).ToArray();
        await Task.WhenAll(tasks);

        Assert.True(harness.Service.IsEnabled);
        Assert.Equal(1, harness.Transport.StartCount);
        Assert.Null(harness.Service.GetStatus().LastError);
    }

    [Fact]
    public async Task Enable_DisposeWhileStartBlocked_StopsTransportAndStaysDisabled()
    {
        var harness = new Harness();
        try
        {
            harness.Transport.StartBlocker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var enableTask = harness.Service.EnableAsync();
            await harness.Transport.StartEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var disposeTask = harness.Service.DisposeAsync().AsTask();
            harness.Transport.StartBlocker.TrySetResult();
            await enableTask.WaitAsync(TimeSpan.FromSeconds(5));
            await disposeTask.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.False(harness.Service.IsEnabled);
            Assert.True(harness.Transport.StopCount >= 1);
            Assert.Equal(0, harness.Service.GetStatus().ConnectedClients);
        }
        finally
        {
            harness.Temp.Dispose();
        }
    }

    [Fact]
    public async Task Connection_DuringStartWindow_IsAcceptedAndHelloWorksAfterEnable()
    {
        await using var harness = new Harness();
        harness.SeedGrant("early-client", Capabilities.StateRead);
        harness.Transport.StartBlocker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var enableTask = harness.Service.EnableAsync();
        await harness.Transport.StartEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var connection = harness.Transport.Connect();
        await WaitUntilAsync(() => harness.Service.GetStatus().ConnectedClients == 1);

        harness.Transport.StartBlocker.TrySetResult();
        await enableTask.WaitAsync(TimeSpan.FromSeconds(5));

        connection.Enqueue(IntegrationWireMessage.Hello("early-client", "Early", "1.0", new[] { Capabilities.StateRead }));
        var helloOk = await connection.WaitForOutboundAsync(message => message.Type == MessageTypes.HelloOk);
        Assert.True(helloOk.BridgeEnabled);
        Assert.DoesNotContain(
            connection.DecodedOutbound(),
            message => message.Type == MessageTypes.Error && message.Code == ErrorCodes.BridgeDisabled);
        Assert.False(connection.Disposed);
    }

    // ---- L5: latchedSlot null -----------------------------------------------------------

    [Fact]
    public async Task LatchedSlot_NullSnapshot_IsNullInHelloOkStateResultAndBridgeStatus()
    {
        await using var harness = new Harness(targetProcess: "game.exe");
        harness.Processes.SetProcesses(new RunningProcessInfo(100, "game"));
        harness.SeedGrant("reader", Capabilities.StateRead);
        harness.Host.Snapshot = new IntegrationStateSnapshot(true, true, false, null, 1, 4, true);
        await EnableAsync(harness);
        var connection = harness.Transport.Connect();
        connection.Enqueue(IntegrationWireMessage.Hello("reader", "Reader", "1.0", new[] { Capabilities.StateRead }));
        var helloOk = await connection.WaitForOutboundAsync(message => message.Type == MessageTypes.HelloOk);
        Assert.Null(helloOk.LatchedSlot);

        connection.Enqueue(IntegrationWireMessage.StateGet(1));
        var stateResult = await connection.WaitForOutboundAsync(message => message.Type == MessageTypes.StateResult);
        Assert.Null(stateResult.LatchedSlot);

        harness.Processes.SetProcesses();
        harness.Time.Advance(TimeSpan.FromMilliseconds(500));
        var bridgeStatus = await connection.WaitForOutboundAsync(
            message => message.Type == MessageTypes.BridgeStatus && message.TargetProcessGateOpen == false);
        Assert.Null(bridgeStatus.LatchedSlot);
        Assert.Null(harness.Service.GetStatus().LatchedSlot);
    }

    [Fact]
    public async Task LatchedSlot_ValueSnapshot_IsPassedThrough()
    {
        await using var harness = new Harness();
        harness.SeedGrant("reader", Capabilities.StateRead);
        harness.Host.Snapshot = new IntegrationStateSnapshot(true, true, false, 2, 1, 4, true);
        await EnableAsync(harness);
        var connection = harness.Transport.Connect();
        connection.Enqueue(IntegrationWireMessage.Hello("reader", "Reader", "1.0", new[] { Capabilities.StateRead }));
        var helloOk = await connection.WaitForOutboundAsync(message => message.Type == MessageTypes.HelloOk);
        Assert.Equal(2, helloOk.LatchedSlot);
    }

    // ---- L6: sweep timer single-flight --------------------------------------------------

    [Fact]
    public async Task SweepTimer_WhileSweepApplyBlocked_DoesNotReenterAndResumesAfterRelease()
    {
        await using var harness = new Harness(maxStateMessagesPerSecond: 1, stateBurst: 1);
        var applyCount = 0;
        var blockedStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseBlocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Host.ApplyHandler = (_, _, _) =>
        {
            var call = Interlocked.Increment(ref applyCount);
            if (call == 2)
            {
                blockedStarted.TrySetResult();
                releaseBlocked.Task.Wait(TimeSpan.FromSeconds(10));
            }

            return IntegrationApplyResult.Ok;
        };
        await EnableAsync(harness);
        var connection = harness.Transport.Connect();
        await ApproveClientAsync(harness, connection, "aim-assist", "Aim", new[] { Capabilities.PadFull });

        connection.Enqueue(IntegrationWireMessage.StateSet(1, new Dictionary<string, double> { [Pad.FaceSouth] = 1 }));
        await PingAsync(connection, 1);
        connection.Enqueue(IntegrationWireMessage.StateSet(2, new Dictionary<string, double> { [Pad.FaceWest] = 1 }));
        await PingAsync(connection, 2);

        harness.Time.Advance(TimeSpan.FromMilliseconds(1100));
        await blockedStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Several more ticks fire while the first sweep is still blocked. Advance must not
        // hang, the callback must not re-enter, and the blocked apply stays the only one.
        harness.Time.Advance(TimeSpan.FromMilliseconds(2000));
        Assert.Equal(2, Volatile.Read(ref applyCount));

        // A newer frame waits on the per-clientId apply gate behind the blocked sweep apply.
        connection.Enqueue(IntegrationWireMessage.StateSet(3, new Dictionary<string, double> { [Pad.FaceNorth] = 1 }));
        releaseBlocked.TrySetResult();
        await WaitForSweepAsync(harness);
        await PingAsync(connection, 3);
        Assert.Equal(3, harness.Host.ApplyCalls.Count);
        Assert.True(harness.Host.ApplyCalls[1].Controls.ContainsKey(Pad.FaceWest));
        Assert.True(harness.Host.ApplyCalls[2].Controls.ContainsKey(Pad.FaceNorth));
    }

    // ---- M7: transport fault ------------------------------------------------------------

    [Fact]
    public async Task TransportFault_RecordsLastErrorDisablesClosesSessionsAndCanRestart()
    {
        await using var harness = new Harness();
        await EnableAsync(harness);
        var connection = harness.Transport.Connect();
        await WaitUntilAsync(() => harness.Service.GetStatus().ConnectedClients == 1);

        harness.Transport.RaiseFaulted(new IOException("listener lost"));

        await harness.Service.PendingFaultTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(harness.Service.IsEnabled);
        var status = harness.Service.GetStatus();
        Assert.Contains("pipe unavailable", status.LastError, StringComparison.Ordinal);
        Assert.Contains("listener lost", status.LastError!, StringComparison.Ordinal);
        await connection.WaitForDisposedAsync();
        Assert.Equal(0, status.ConnectedClients);

        await EnableAsync(harness);
        Assert.True(harness.Service.IsEnabled);
        Assert.Null(harness.Service.GetStatus().LastError);
        Assert.Equal(2, harness.Transport.StartCount);
    }

    // ---- H1: per-clientId host-state ownership ------------------------------------------

    [Fact]
    public async Task Supersede_BlockedOldApply_DoesNotReleaseOrOverwriteNewSessionState()
    {
        await using var harness = new Harness();
        harness.SeedGrant("shared-client", Capabilities.PadFull);
        await EnableAsync(harness);
        var applyStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseApply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var applyCalls = 0;
        harness.Host.ApplyHandler = (_, _, _) =>
        {
            if (Interlocked.Increment(ref applyCalls) == 1)
            {
                applyStarted.TrySetResult();
                releaseApply.Task.Wait(TimeSpan.FromSeconds(10));
            }

            return IntegrationApplyResult.Ok;
        };

        var first = harness.Transport.Connect();
        first.Enqueue(IntegrationWireMessage.Hello("shared-client", "First", "1.0", new[] { Capabilities.PadFull }));
        await first.WaitForOutboundAsync(message => message.Type == MessageTypes.HelloOk);
        first.Enqueue(IntegrationWireMessage.StateSet(1, new Dictionary<string, double> { [Pad.FaceSouth] = 1 }));
        await applyStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Second session for the same clientId arrives while the first session's host apply
        // is still blocked, and pipelines its first state.set behind the hello. Wait until the
        // second connection's session exists and the hello has detached the first session
        // (ConnectedClients goes 2 then 1), so the release cannot race ahead of the hello.
        var second = harness.Transport.Connect();
        await WaitUntilAsync(() => harness.Service.GetStatus().ConnectedClients == 2);
        second.Enqueue(IntegrationWireMessage.Hello("shared-client", "Second", "1.0", new[] { Capabilities.PadFull }));
        second.Enqueue(IntegrationWireMessage.StateSet(1, new Dictionary<string, double> { [Pad.FaceNorth] = 1 }));
        await WaitUntilAsync(() => harness.Service.GetStatus().ConnectedClients == 1);

        // The new session's hello.ok is only sent after the old apply has drained and been
        // released; the pipelined state.set then applies on top.
        releaseApply.TrySetResult();
        var helloOk = await second.WaitForOutboundAsync(message => message.Type == MessageTypes.HelloOk);
        Assert.Equal("shared-client", helloOk.ClientId);
        var superseded = await first.WaitForOutboundAsync(
            message => message.Type == MessageTypes.ApprovalResult && message.Approved == false);
        Assert.Equal(ApprovalReasons.Superseded, superseded.Reason);
        await first.WaitForDisposedAsync();
        await PingAsync(second, 1);

        var applied = harness.Host.AppliedControlsFor("shared-client");
        Assert.NotNull(applied);
        Assert.True(applied!.ContainsKey(Pad.FaceNorth));
        Assert.False(applied.ContainsKey(Pad.FaceSouth));
        Assert.Equal(1, harness.Host.ReleaseCallCountFor("shared-client"));
        Assert.Equal(
            new[] { "apply:shared-client", "release:shared-client", "apply:shared-client" },
            harness.Host.Calls);
        var status = harness.Service.GetStatus();
        Assert.Equal(1, status.AppliedClients);
        Assert.Equal(0, status.ExpiredLeases);
        Assert.Equal(1, status.AcceptedStateFrames);
    }

    [Fact]
    public async Task Revoke_WhileApplyBlocked_DrainsApplyBeforeReleasingAndCloses()
    {
        await using var harness = new Harness();
        harness.SeedGrant("revoke-client", Capabilities.PadFull);
        await EnableAsync(harness);
        var applyStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseApply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Host.ApplyHandler = (_, _, _) =>
        {
            applyStarted.TrySetResult();
            releaseApply.Task.Wait(TimeSpan.FromSeconds(10));
            return IntegrationApplyResult.Ok;
        };

        var connection = harness.Transport.Connect();
        connection.Enqueue(IntegrationWireMessage.Hello("revoke-client", "Revoke", "1.0", new[] { Capabilities.PadFull }));
        await connection.WaitForOutboundAsync(message => message.Type == MessageTypes.HelloOk);
        connection.Enqueue(IntegrationWireMessage.StateSet(1, new Dictionary<string, double> { [Pad.FaceSouth] = 1 }));
        await applyStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var revokeTask = harness.Service.RevokeAsync("revoke-client");
        await WaitUntilAsync(() => harness.Service.GetGrants().Count == 0);
        Assert.False(revokeTask.IsCompleted);

        releaseApply.TrySetResult();
        Assert.True(await revokeTask.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Null(harness.Host.AppliedControlsFor("revoke-client"));
        Assert.Equal(1, harness.Host.ReleaseCallCountFor("revoke-client"));
        var revoked = await connection.WaitForOutboundAsync(
            message => message.Type == MessageTypes.ApprovalResult && message.Approved == false);
        Assert.Equal(ApprovalReasons.Revoked, revoked.Reason);
        await connection.WaitForDisposedAsync();
        var status = harness.Service.GetStatus();
        Assert.Equal(0, status.AppliedClients);
        Assert.Equal(0, status.AcceptedStateFrames);
    }

    // ---- H2: release paths invalidate in-flight applies ---------------------------------

    [Fact]
    public async Task NotifyHostStateChanged_WhileApplyBlocked_ReleasesReturnedApplyAndCommitsNothing()
    {
        await using var harness = new Harness();
        harness.SeedGrant("pause-client", Capabilities.PadFull);
        await EnableAsync(harness);
        var applyStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseApply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Host.ApplyHandler = (_, _, _) =>
        {
            applyStarted.TrySetResult();
            releaseApply.Task.Wait(TimeSpan.FromSeconds(10));
            return IntegrationApplyResult.Ok;
        };

        var connection = harness.Transport.Connect();
        connection.Enqueue(IntegrationWireMessage.Hello("pause-client", "Pause", "1.0", new[] { Capabilities.PadFull }));
        await connection.WaitForOutboundAsync(message => message.Type == MessageTypes.HelloOk);
        connection.Enqueue(IntegrationWireMessage.StateSet(1, new Dictionary<string, double> { [Pad.FaceSouth] = 1 }));
        await applyStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        harness.Host.Snapshot = new IntegrationStateSnapshot(true, false, false, 1, 1, 4, true);
        harness.Service.NotifyHostStateChanged();

        releaseApply.TrySetResult();
        await PingAsync(connection, 1);

        var status = harness.Service.GetStatus();
        Assert.Equal(0, status.AppliedClients);
        Assert.Equal(0, status.AcceptedStateFrames);
        Assert.Null(harness.Host.AppliedControlsFor("pause-client"));
        Assert.Contains("pause-client", harness.Host.ReleaseCalls);
        Assert.Equal(1, harness.Host.ReleaseCallCountFor("pause-client"));
    }

    [Fact]
    public async Task LeaseExpiry_WhileNewerApplyBlocked_DoesNotResurrectAppliedOrLease()
    {
        await using var harness = new Harness(leaseTtlMs: 1000);
        harness.SeedGrant("lease-client", Capabilities.PadFull);
        await EnableAsync(harness);
        var secondApplyStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var applyCalls = 0;
        harness.Host.ApplyHandler = (_, _, _) =>
        {
            if (Interlocked.Increment(ref applyCalls) == 2)
            {
                secondApplyStarted.TrySetResult();
                releaseSecond.Task.Wait(TimeSpan.FromSeconds(10));
            }

            return IntegrationApplyResult.Ok;
        };

        var connection = harness.Transport.Connect();
        connection.Enqueue(IntegrationWireMessage.Hello("lease-client", "Lease", "1.0", new[] { Capabilities.PadFull }));
        await connection.WaitForOutboundAsync(message => message.Type == MessageTypes.HelloOk);
        connection.Enqueue(IntegrationWireMessage.StateSet(1, new Dictionary<string, double> { [Pad.FaceSouth] = 1 }));
        await PingAsync(connection, 1);
        Assert.Equal(1, harness.Service.GetStatus().AppliedClients);

        connection.Enqueue(IntegrationWireMessage.StateSet(2, new Dictionary<string, double> { [Pad.FaceNorth] = 1 }));
        await secondApplyStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // A sweep tick expires the lease; that sweep then blocks on the per-clientId gate
        // held by the blocked apply.
        harness.Time.Advance(TimeSpan.FromMilliseconds(1000));
        await WaitUntilAsync(() => harness.Service.GetStatus().ExpiredLeases == 1);

        releaseSecond.TrySetResult();
        await WaitForSweepAsync(harness);
        await PingAsync(connection, 2);

        var status = harness.Service.GetStatus();
        Assert.Equal(0, status.AppliedClients);
        Assert.Equal(1, status.ExpiredLeases);
        Assert.Equal(1, status.AcceptedStateFrames);
        Assert.Null(harness.Host.AppliedControlsFor("lease-client"));
        Assert.Equal(1, harness.Host.ReleaseCallCountFor("lease-client"));
    }

    // ---- M1: transport fault run generation and lifecycle serialisation -----------------

    [Fact]
    public async Task TransportFault_StaleRunGeneration_IsIgnored()
    {
        await using var harness = new Harness();
        await EnableAsync(harness);
        var connection = harness.Transport.Connect();
        await ApproveClientAsync(harness, connection, "stale-fault", "Stale", new[] { Capabilities.PadFull });

        await harness.Service.HandleTransportFaultAsync(0, "stale fault").WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(harness.Service.IsEnabled);
        Assert.Null(harness.Service.GetStatus().LastError);
        Assert.Equal(1, harness.Service.GetStatus().ConnectedClients);
        Assert.False(connection.Disposed);
        await PingAsync(connection, 1);
    }

    [Fact]
    public async Task TransportFault_DuringStart_IsSerializedWithEnableAndDisablesTheRun()
    {
        await using var harness = new Harness();
        harness.Transport.StartBlocker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var enableTask = harness.Service.EnableAsync();
        await harness.Transport.StartEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        harness.Transport.RaiseFaulted(new IOException("listener lost"));
        harness.Transport.StartBlocker.TrySetResult();
        await enableTask.WaitAsync(TimeSpan.FromSeconds(5));
        await harness.Service.PendingFaultTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(harness.Service.IsEnabled);
        Assert.Contains("listener lost", harness.Service.GetStatus().LastError!, StringComparison.Ordinal);

        // A new run starts cleanly and is not disabled by the old run's fault.
        await EnableAsync(harness);
        Assert.True(harness.Service.IsEnabled);
        Assert.Null(harness.Service.GetStatus().LastError);
        Assert.Equal(2, harness.Transport.StartCount);
    }

    // ---- M2: process enumeration outside _gate and timer rollback -----------------------

    [Fact]
    public async Task Enable_ProcessEnumerationFailure_KeepsPreviousGateAndTimersStillRun()
    {
        await using var harness = new Harness(targetProcess: "game", pollMs: 500);
        harness.Processes.ThrowOnGet = new InvalidOperationException("enumeration failed");

        await harness.Service.EnableAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(harness.Service.IsEnabled);
        Assert.True(harness.Service.GetStatus().TargetProcessGateOpen);

        // Once the source recovers, the poll timer updates the gate normally.
        harness.Processes.ThrowOnGet = null;
        harness.Processes.SetProcesses(new RunningProcessInfo(200, "other"));
        harness.Time.Advance(TimeSpan.FromMilliseconds(500));
        Assert.False(harness.Service.GetStatus().TargetProcessGateOpen);

        harness.Processes.SetProcesses(new RunningProcessInfo(201, "game"));
        harness.Time.Advance(TimeSpan.FromMilliseconds(500));
        Assert.True(harness.Service.GetStatus().TargetProcessGateOpen);
    }

    // ---- L2: Changed raised after lifecycle gate release --------------------------------

    [Fact]
    public async Task Changed_HandlerCallingDisableAsync_DoesNotDeadlock()
    {
        await using var harness = new Harness();
        var raised = 0;
        harness.Service.Changed += (_, _) =>
        {
            if (Interlocked.Increment(ref raised) == 1)
            {
                harness.Service.DisableAsync().GetAwaiter().GetResult();
            }
        };

        await Task.Run(() => harness.Service.EnableAsync()).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(harness.Service.IsEnabled);
        Assert.Equal(2, Volatile.Read(ref raised));
    }

    // ---- L6: dispose task shared between Dispose and DisposeAsync -----------------------

    [Fact]
    public async Task Dispose_WhileTransportStopBlocked_DisposeAsyncAwaitsTheSameCleanup()
    {
        var harness = new Harness();
        try
        {
            await EnableAsync(harness);
            harness.Transport.StopBlocker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var first = harness.Service.DisposeAsync().AsTask();
            await harness.Transport.StopEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var second = harness.Service.DisposeAsync().AsTask();
            Assert.False(second.IsCompleted);

            harness.Transport.StopBlocker.TrySetResult();
            await first.WaitAsync(TimeSpan.FromSeconds(5));
            await second.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, harness.Transport.StopCount);
        }
        finally
        {
            harness.Temp.Dispose();
        }
    }

    // ---- H3: owner-checked release and dispose/fault ordering ---------------------------

    [Fact]
    public async Task CleanupRelease_BlockedWhileReconnectApplies_DoesNotWipeNewSessionState()
    {
        await using var harness = new Harness();
        harness.SeedGrant("shared-client", Capabilities.PadFull);
        var releaseEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Host.ReleaseHandler = _ =>
        {
            releaseEntered.TrySetResult();
            releaseGate.Task.Wait(TimeSpan.FromSeconds(10));
            return true;
        };
        await EnableAsync(harness);

        var first = harness.Transport.Connect();
        first.Enqueue(IntegrationWireMessage.Hello("shared-client", "First", "1.0", new[] { Capabilities.PadFull }));
        await first.WaitForOutboundAsync(message => message.Type == MessageTypes.HelloOk);
        first.Enqueue(IntegrationWireMessage.StateSet(1, new Dictionary<string, double> { [Pad.FaceSouth] = 1 }));
        await PingAsync(first, 1);
        Assert.NotNull(harness.Host.AppliedControlsFor("shared-client"));

        // Disconnect the first session; its cleanup release blocks in the host while holding
        // the per-clientId gate.
        var firstDispose = first.DisposeAsync().AsTask();
        await releaseEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // The reconnect's hello.ok goes out (the old session is already detached) and its
        // state.set queues on the client gate behind the blocked release.
        var second = harness.Transport.Connect();
        second.Enqueue(IntegrationWireMessage.Hello("shared-client", "Second", "1.0", new[] { Capabilities.PadFull }));
        var helloOk = await second.WaitForOutboundAsync(message => message.Type == MessageTypes.HelloOk);
        Assert.Equal("shared-client", helloOk.ClientId);
        second.Enqueue(IntegrationWireMessage.StateSet(1, new Dictionary<string, double> { [Pad.FaceNorth] = 1 }));

        releaseGate.TrySetResult();
        await PingAsync(second, 2);
        await firstDispose.WaitAsync(TimeSpan.FromSeconds(5));
        await first.WaitForHandlerAsync();

        var applied = harness.Host.AppliedControlsFor("shared-client");
        Assert.NotNull(applied);
        Assert.True(applied!.ContainsKey(Pad.FaceNorth));
        Assert.False(applied.ContainsKey(Pad.FaceSouth));
        Assert.Equal(1, harness.Host.ReleaseCallCountFor("shared-client"));
        Assert.Equal(
            new[] { "apply:shared-client", "release:shared-client", "apply:shared-client" },
            harness.Host.Calls);
    }

    [Fact]
    public async Task NotifyFallbackRelease_QueuedBehindBlockedApply_ReleasesOnceAndLeavesReconnectStateIntact()
    {
        await using var harness = new Harness();
        harness.SeedGrant("pause-client", Capabilities.PadFull);
        var secondApplyStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var applyCalls = 0;
        harness.Host.ApplyHandler = (_, _, _) =>
        {
            if (Interlocked.Increment(ref applyCalls) == 2)
            {
                secondApplyStarted.TrySetResult();
                releaseSecond.Task.Wait(TimeSpan.FromSeconds(10));
            }

            return IntegrationApplyResult.Ok;
        };
        await EnableAsync(harness);

        var first = harness.Transport.Connect();
        first.Enqueue(IntegrationWireMessage.Hello("pause-client", "First", "1.0", new[] { Capabilities.PadFull }));
        await first.WaitForOutboundAsync(message => message.Type == MessageTypes.HelloOk);
        first.Enqueue(IntegrationWireMessage.StateSet(1, new Dictionary<string, double> { [Pad.FaceSouth] = 1 }));
        await PingAsync(first, 1);
        Assert.Equal(1, harness.Service.GetStatus().AppliedClients);

        first.Enqueue(IntegrationWireMessage.StateSet(2, new Dictionary<string, double> { [Pad.FaceNorth] = 1 }));
        await secondApplyStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Host stop while the apply is blocked: the synchronous release request cannot take
        // the held client gate, so it is handed to a worker tracked by PendingReleaseTask.
        harness.Host.Snapshot = new IntegrationStateSnapshot(true, false, false, 1, 1, 4, true);
        harness.Service.NotifyHostStateChanged();
        Assert.False(harness.Service.PendingReleaseTask.IsCompleted);

        releaseSecond.TrySetResult();
        await harness.Service.PendingReleaseTask.WaitAsync(TimeSpan.FromSeconds(5));
        await PingAsync(first, 2);

        Assert.Equal(1, harness.Host.ReleaseCallCountFor("pause-client"));
        Assert.Null(harness.Host.AppliedControlsFor("pause-client"));
        Assert.Equal(1, harness.Service.GetStatus().AcceptedStateFrames);

        // A reconnect applies after the queued release has run; the queued release must not
        // wipe the reconnect's state or fire a second host release.
        var second = harness.Transport.Connect();
        second.Enqueue(IntegrationWireMessage.Hello("pause-client", "Second", "1.0", new[] { Capabilities.PadFull }));
        await second.WaitForOutboundAsync(message => message.Type == MessageTypes.HelloOk);
        second.Enqueue(IntegrationWireMessage.StateSet(1, new Dictionary<string, double> { [Pad.FaceNorth] = 1 }));
        await PingAsync(second, 2);

        var applied = harness.Host.AppliedControlsFor("pause-client");
        Assert.NotNull(applied);
        Assert.True(applied!.ContainsKey(Pad.FaceNorth));
        Assert.Equal(
            new[] { "apply:pause-client", "apply:pause-client", "release:pause-client", "apply:pause-client" },
            harness.Host.Calls);
        Assert.Equal(1, harness.Host.ReleaseCallCountFor("pause-client"));
    }

    [Fact]
    public async Task Revoke_WithNewerSessionApplyBlocked_ReleasesEachAppliedStateOnceAndCloses()
    {
        await using var harness = new Harness();
        harness.SeedGrant("revoke-client", Capabilities.PadFull);
        await EnableAsync(harness);
        var secondApplyStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var applyCalls = 0;
        harness.Host.ApplyHandler = (_, _, _) =>
        {
            if (Interlocked.Increment(ref applyCalls) == 2)
            {
                secondApplyStarted.TrySetResult();
                releaseSecond.Task.Wait(TimeSpan.FromSeconds(10));
            }

            return IntegrationApplyResult.Ok;
        };

        var first = harness.Transport.Connect();
        first.Enqueue(IntegrationWireMessage.Hello("revoke-client", "First", "1.0", new[] { Capabilities.PadFull }));
        await first.WaitForOutboundAsync(message => message.Type == MessageTypes.HelloOk);
        first.Enqueue(IntegrationWireMessage.StateSet(1, new Dictionary<string, double> { [Pad.FaceSouth] = 1 }));
        await PingAsync(first, 1);

        // Supersede releases the first session's state exactly once.
        var second = harness.Transport.Connect();
        second.Enqueue(IntegrationWireMessage.Hello("revoke-client", "Second", "1.0", new[] { Capabilities.PadFull }));
        await second.WaitForOutboundAsync(message => message.Type == MessageTypes.HelloOk);
        Assert.Equal(1, harness.Host.ReleaseCallCountFor("revoke-client"));

        second.Enqueue(IntegrationWireMessage.StateSet(1, new Dictionary<string, double> { [Pad.FaceNorth] = 1 }));
        await secondApplyStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var revokeTask = harness.Service.RevokeAsync("revoke-client");
        await WaitUntilAsync(() => harness.Service.GetGrants().Count == 0);
        Assert.False(revokeTask.IsCompleted);

        releaseSecond.TrySetResult();
        Assert.True(await revokeTask.WaitAsync(TimeSpan.FromSeconds(5)));

        // The blocked apply undoes itself inline (second release), and the revoke's own
        // owner-checked release is a no-op because the owner was already cleared.
        Assert.Equal(2, harness.Host.ReleaseCallCountFor("revoke-client"));
        Assert.Null(harness.Host.AppliedControlsFor("revoke-client"));
        var revoked = await second.WaitForOutboundAsync(
            message => message.Type == MessageTypes.ApprovalResult && message.Approved == false);
        Assert.Equal(ApprovalReasons.Revoked, revoked.Reason);
        Assert.Equal(1, harness.Service.GetStatus().AcceptedStateFrames);
    }

    [Fact]
    public async Task Supersede_PipelinedStateSet_WaitsForOldReleaseBeforeApplying()
    {
        await using var harness = new Harness();
        harness.SeedGrant("shared-client", Capabilities.PadFull);
        var releaseEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Host.ReleaseHandler = _ =>
        {
            releaseEntered.TrySetResult();
            releaseGate.Task.Wait(TimeSpan.FromSeconds(10));
            return true;
        };
        await EnableAsync(harness);

        var first = harness.Transport.Connect();
        first.Enqueue(IntegrationWireMessage.Hello("shared-client", "First", "1.0", new[] { Capabilities.PadFull }));
        await first.WaitForOutboundAsync(message => message.Type == MessageTypes.HelloOk);
        first.Enqueue(IntegrationWireMessage.StateSet(1, new Dictionary<string, double> { [Pad.FaceSouth] = 1 }));
        await PingAsync(first, 1);

        // The new session pipelines its first state.set behind the hello; the supersede
        // release blocks in the host, so hello.ok must wait and the pipelined apply must not
        // run before the release completes.
        var second = harness.Transport.Connect();
        second.Enqueue(IntegrationWireMessage.Hello("shared-client", "Second", "1.0", new[] { Capabilities.PadFull }));
        second.Enqueue(IntegrationWireMessage.StateSet(1, new Dictionary<string, double> { [Pad.FaceNorth] = 1 }));
        await releaseEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, harness.Host.ApplyCallCountFor("shared-client"));
        Assert.DoesNotContain(second.DecodedOutbound(), message => message.Type == MessageTypes.HelloOk);

        releaseGate.TrySetResult();
        var helloOk = await second.WaitForOutboundAsync(message => message.Type == MessageTypes.HelloOk);
        Assert.Equal("shared-client", helloOk.ClientId);
        await PingAsync(second, 2);

        var applied = harness.Host.AppliedControlsFor("shared-client");
        Assert.NotNull(applied);
        Assert.True(applied!.ContainsKey(Pad.FaceNorth));
        Assert.False(applied.ContainsKey(Pad.FaceSouth));
        Assert.Equal(1, harness.Host.ReleaseCallCountFor("shared-client"));
        Assert.Equal(
            new[] { "apply:shared-client", "release:shared-client", "apply:shared-client" },
            harness.Host.Calls);
    }

    [Fact]
    public async Task Dispose_DuringActiveFaultHandler_WaitsForFaultCleanup()
    {
        await using var harness = new Harness();
        harness.SeedGrant("fault-client", Capabilities.PadFull);
        var releaseEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Host.ReleaseHandler = _ =>
        {
            releaseEntered.TrySetResult();
            releaseGate.Task.Wait(TimeSpan.FromSeconds(10));
            return true;
        };
        await EnableAsync(harness);

        var connection = harness.Transport.Connect();
        connection.Enqueue(IntegrationWireMessage.Hello("fault-client", "Fault", "1.0", new[] { Capabilities.PadFull }));
        await connection.WaitForOutboundAsync(message => message.Type == MessageTypes.HelloOk);
        connection.Enqueue(IntegrationWireMessage.StateSet(1, new Dictionary<string, double> { [Pad.FaceSouth] = 1 }));
        await PingAsync(connection, 1);
        Assert.Equal(1, harness.Service.GetStatus().AppliedClients);

        harness.Transport.RaiseFaulted(new IOException("listener lost"));
        await releaseEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var changesBefore = harness.Changes;

        // Dispose must wait for the in-flight fault cleanup (the blocked host release)
        // before completing and before raising Changed.
        var disposeTask = harness.Service.DisposeAsync().AsTask();
        Assert.False(disposeTask.IsCompleted);

        releaseGate.TrySetResult();
        await disposeTask.WaitAsync(TimeSpan.FromSeconds(5));
        await harness.Service.PendingFaultTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(harness.Changes > changesBefore);
        Assert.Equal(1, harness.Host.ReleaseCallCountFor("fault-client"));
        await connection.WaitForDisposedAsync();
        Assert.False(harness.Service.IsEnabled);
    }

    [Fact]
    public async Task Dispose_FromChangedHandler_DoesNotDeadlockAndRaisesChangedOnce()
    {
        await using var harness = new Harness();
        var calls = 0;
        var secondRaised = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Service.Changed += (_, _) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                harness.Service.DisposeAsync().AsTask().GetAwaiter().GetResult();
                harness.Service.Dispose();
            }
            else
            {
                secondRaised.TrySetResult();
            }
        };

        await Task.Run(() => harness.Service.EnableAsync()).WaitAsync(TimeSpan.FromSeconds(5));
        await secondRaised.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(harness.Service.IsEnabled);
        Assert.Equal(1, harness.Transport.StopCount);
        Assert.Equal(2, Volatile.Read(ref calls));
    }

    [Fact]
    public async Task Enable_SecondTimerCreationFails_RollsBackFirstTimerAndRetrySucceeds()
    {
        await using var harness = new Harness();
        harness.Time.ThrowOnCreateTimerCall = 2;

        await harness.Service.EnableAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(harness.Service.IsEnabled);
        Assert.Equal(1, harness.Transport.StartCount);
        Assert.Equal(1, harness.Transport.StopCount);
        Assert.Equal(1, harness.Time.CreatedTimerCount);
        Assert.Equal(1, harness.Time.DisposedTimerCount);
        Assert.Contains("timer start failed", harness.Service.GetStatus().LastError!, StringComparison.Ordinal);

        harness.Time.ThrowOnCreateTimerCall = 0;
        await EnableAsync(harness);

        Assert.True(harness.Service.IsEnabled);
        Assert.Equal(2, harness.Transport.StartCount);
        Assert.Equal(3, harness.Time.CreatedTimerCount);
        Assert.Equal(1, harness.Time.DisposedTimerCount);
        Assert.Null(harness.Service.GetStatus().LastError);
    }

    [Fact]
    public async Task Ownership_DistinctClientsDisconnect_EntriesArePruned()
    {
        await using var harness = new Harness();
        for (var i = 0; i < 10; i++)
        {
            harness.SeedGrant("client-" + i, Capabilities.PadFull);
        }

        await EnableAsync(harness);

        for (var i = 0; i < 10; i++)
        {
            var clientId = "client-" + i;
            var connection = harness.Transport.Connect();
            connection.Enqueue(IntegrationWireMessage.Hello(clientId, "Client " + i, "1.0", new[] { Capabilities.PadFull }));
            await connection.WaitForOutboundAsync(message => message.Type == MessageTypes.HelloOk);
            connection.Enqueue(IntegrationWireMessage.StateSet(1, new Dictionary<string, double> { [Pad.FaceSouth] = 1 }));
            await PingAsync(connection, 1);
            Assert.Equal(1, harness.Service.OwnershipCount);

            await connection.DisposeAsync();
            await connection.WaitForHandlerAsync();
            Assert.Equal(0, harness.Service.OwnershipCount);
        }
    }

    [Fact]
    public async Task TransportFault_StaleHandlerFromPreviousRun_IsIgnored()
    {
        await using var harness = new Harness();
        await EnableAsync(harness);
        var stale = Assert.Single(harness.Transport.FaultHandlers);

        await harness.Service.DisableAsync();
        await EnableAsync(harness);
        var current = Assert.Single(harness.Transport.FaultHandlers);
        Assert.NotSame(stale, current);

        stale(new IOException("stale listener lost"));
        await harness.Service.PendingFaultTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(harness.Service.IsEnabled);
        Assert.Null(harness.Service.GetStatus().LastError);

        harness.Transport.RaiseFaulted(new IOException("current listener lost"));
        await harness.Service.PendingFaultTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(harness.Service.IsEnabled);
        Assert.Contains("current listener lost", harness.Service.GetStatus().LastError!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GateClose_ThenHostStopDuringBlockedApply_DiscardsFrame()
    {
        await using var harness = new Harness(targetProcess: "game.exe");
        harness.SeedGrant("gate-client", Capabilities.PadFull);
        harness.Processes.SetProcesses(new RunningProcessInfo(100, "game"));
        await EnableAsync(harness);
        var secondApplyStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var applyCalls = 0;
        harness.Host.ApplyHandler = (_, _, _) =>
        {
            if (Interlocked.Increment(ref applyCalls) == 2)
            {
                secondApplyStarted.TrySetResult();
                releaseSecond.Task.Wait(TimeSpan.FromSeconds(10));
            }

            return IntegrationApplyResult.Ok;
        };

        var connection = harness.Transport.Connect();
        connection.Enqueue(IntegrationWireMessage.Hello("gate-client", "Gate", "1.0", new[] { Capabilities.PadFull }));
        await connection.WaitForOutboundAsync(message => message.Type == MessageTypes.HelloOk);
        connection.Enqueue(IntegrationWireMessage.StateSet(1, new Dictionary<string, double> { [Pad.FaceSouth] = 1 }));
        await PingAsync(connection, 1);
        Assert.Equal(1, harness.Service.GetStatus().AcceptedStateFrames);
        Assert.Equal(1, harness.Service.GetStatus().AppliedClients);

        connection.Enqueue(IntegrationWireMessage.StateSet(2, new Dictionary<string, double> { [Pad.FaceNorth] = 1 }));
        await secondApplyStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Close the target-process gate, then raise a host stop, both while the apply is
        // blocked. The gate-close epoch is no longer the latest bump, so the apply must be
        // discarded rather than accepted-without-apply.
        harness.Processes.SetProcesses();
        harness.Time.Advance(TimeSpan.FromMilliseconds(500));
        Assert.False(harness.Service.GetStatus().TargetProcessGateOpen);
        harness.Host.Snapshot = new IntegrationStateSnapshot(true, false, false, 1, 1, 4, true);
        harness.Service.NotifyHostStateChanged();

        releaseSecond.TrySetResult();
        await PingAsync(connection, 2);

        var status = harness.Service.GetStatus();
        Assert.Equal(1, status.AcceptedStateFrames);
        Assert.Equal(0, status.AppliedClients);
        Assert.Null(harness.Host.AppliedControlsFor("gate-client"));
        Assert.Equal(1, harness.Host.ReleaseCallCountFor("gate-client"));
    }

    // ---- third pass: ownership prune, host release failure, sweep vs dispose ------------

    [Fact]
    public async Task NotifyFallbackRelease_WhileGateBusyWithBlockedApply_ReleasesOnceAndPrunesOwnership()
    {
        await using var harness = new Harness();
        harness.SeedGrant("prune-client", Capabilities.PadFull);
        await EnableAsync(harness);
        var secondApplyStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var applyCalls = 0;
        harness.Host.ApplyHandler = (_, _, _) =>
        {
            if (Interlocked.Increment(ref applyCalls) == 2)
            {
                secondApplyStarted.TrySetResult();
                releaseSecond.Task.Wait(TimeSpan.FromSeconds(10));
            }

            return IntegrationApplyResult.Ok;
        };

        var connection = harness.Transport.Connect();
        connection.Enqueue(IntegrationWireMessage.Hello("prune-client", "Prune", "1.0", new[] { Capabilities.PadFull }));
        await connection.WaitForOutboundAsync(message => message.Type == MessageTypes.HelloOk);
        connection.Enqueue(IntegrationWireMessage.StateSet(1, new Dictionary<string, double> { [Pad.FaceSouth] = 1 }));
        await PingAsync(connection, 1);
        Assert.Equal(1, harness.Service.GetStatus().AppliedClients);

        // Second apply holds the per-clientId gate and blocks in the host.
        connection.Enqueue(IntegrationWireMessage.StateSet(2, new Dictionary<string, double> { [Pad.FaceNorth] = 1 }));
        await secondApplyStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Host stop while the gate is busy hands the release to a worker that keeps its
        // ownership reference until the release completes.
        harness.Host.Snapshot = new IntegrationStateSnapshot(true, false, false, 1, 1, 4, true);
        harness.Service.NotifyHostStateChanged();
        Assert.False(harness.Service.PendingReleaseTask.IsCompleted);

        releaseSecond.TrySetResult();
        await harness.Service.PendingReleaseTask.WaitAsync(TimeSpan.FromSeconds(5));
        await PingAsync(connection, 2);

        Assert.Equal(1, harness.Host.ReleaseCallCountFor("prune-client"));
        Assert.Null(harness.Host.AppliedControlsFor("prune-client"));
        Assert.Equal(1, harness.Service.OwnershipCount);
        Assert.Equal(0, harness.Service.OwnershipReferencesFor("prune-client"));

        // Disconnecting the last session prunes the entry; no further host release happens.
        await connection.DisposeAsync();
        await connection.WaitForHandlerAsync();
        Assert.Equal(1, harness.Host.ReleaseCallCountFor("prune-client"));
        Assert.Equal(0, harness.Service.OwnershipCount);
        Assert.Equal(0, harness.Service.OwnershipReferencesFor("prune-client"));
    }

    [Fact]
    public async Task HostReleaseThrows_OwnerRetainedAndLaterReleaseRetriesAndSucceeds()
    {
        await using var harness = new Harness();
        harness.SeedGrant("throw-client", Capabilities.PadFull);
        var releaseCalls = 0;
        harness.Host.ReleaseHandler = _ =>
        {
            if (Interlocked.Increment(ref releaseCalls) == 1)
            {
                throw new InvalidOperationException("host release failed.");
            }

            return true;
        };
        await EnableAsync(harness);

        var first = harness.Transport.Connect();
        first.Enqueue(IntegrationWireMessage.Hello("throw-client", "First", "1.0", new[] { Capabilities.PadFull }));
        await first.WaitForOutboundAsync(message => message.Type == MessageTypes.HelloOk);
        first.Enqueue(IntegrationWireMessage.StateSet(1, new Dictionary<string, double> { [Pad.FaceSouth] = 1 }));
        await PingAsync(first, 1);
        Assert.NotNull(harness.Host.AppliedControlsFor("throw-client"));

        // The first release attempt throws inside the host; the exception is swallowed and the
        // owner is kept (with zero references) so the entry is not pruned and a later release
        // path can retry.
        harness.Host.Snapshot = new IntegrationStateSnapshot(true, false, false, 1, 1, 4, true);
        harness.Service.NotifyHostStateChanged();

        Assert.Equal(1, harness.Host.ReleaseCallCountFor("throw-client"));
        Assert.NotNull(harness.Host.AppliedControlsFor("throw-client"));
        Assert.Equal(1, harness.Service.OwnershipCount);
        Assert.Equal(0, harness.Service.OwnershipReferencesFor("throw-client"));

        // A reconnect for the same clientId supersedes the first session; its release retries
        // the host call, which now succeeds and clears the applied state.
        var second = harness.Transport.Connect();
        second.Enqueue(IntegrationWireMessage.Hello("throw-client", "Second", "1.0", new[] { Capabilities.PadFull }));
        var helloOk = await second.WaitForOutboundAsync(message => message.Type == MessageTypes.HelloOk);
        Assert.Equal("throw-client", helloOk.ClientId);

        Assert.Equal(2, harness.Host.ReleaseCallCountFor("throw-client"));
        Assert.Null(harness.Host.AppliedControlsFor("throw-client"));
        Assert.Equal(1, harness.Service.OwnershipCount);
        Assert.Equal(0, harness.Service.OwnershipReferencesFor("throw-client"));

        await first.WaitForDisposedAsync();
        await second.DisposeAsync();
        await second.WaitForHandlerAsync();
        Assert.Equal(0, harness.Service.OwnershipCount);
        Assert.Equal(0, harness.Service.OwnershipReferencesFor("throw-client"));
    }

    [Fact]
    public async Task Dispose_WhileSweepBlockedInHostApply_WaitsForSweepAndRaisesNoChangedAfter()
    {
        await using var harness = new Harness(maxStateMessagesPerSecond: 1, stateBurst: 1);
        harness.SeedGrant("sweep-client", Capabilities.PadFull);
        await EnableAsync(harness);
        var secondApplyStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var applyCalls = 0;
        harness.Host.ApplyHandler = (_, _, _) =>
        {
            if (Interlocked.Increment(ref applyCalls) == 2)
            {
                secondApplyStarted.TrySetResult();
                releaseSecond.Task.Wait(TimeSpan.FromSeconds(10));
            }

            return IntegrationApplyResult.Ok;
        };

        var connection = harness.Transport.Connect();
        connection.Enqueue(IntegrationWireMessage.Hello("sweep-client", "Sweep", "1.0", new[] { Capabilities.PadFull }));
        await connection.WaitForOutboundAsync(message => message.Type == MessageTypes.HelloOk);
        connection.Enqueue(IntegrationWireMessage.StateSet(1, new Dictionary<string, double> { [Pad.FaceSouth] = 1 }));
        await PingAsync(connection, 1);
        connection.Enqueue(IntegrationWireMessage.StateSet(2, new Dictionary<string, double> { [Pad.FaceEast] = 1 }));
        connection.Enqueue(IntegrationWireMessage.StateSet(3, new Dictionary<string, double> { [Pad.FaceWest] = 1 }));
        await PingAsync(connection, 2);
        Assert.Single(harness.Host.ApplyCalls);

        // Refill the bucket and let the sweep flush the coalesced seq 3; it blocks in the host.
        harness.Time.Advance(TimeSpan.FromMilliseconds(1100));
        await secondApplyStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var changesBefore = harness.Changes;
        var disposeTask = harness.Service.DisposeAsync().AsTask();
        Assert.False(disposeTask.IsCompleted);

        releaseSecond.TrySetResult();
        await disposeTask.WaitAsync(TimeSpan.FromSeconds(5));

        // Only dispose's own Changed (enabled -> disabled) may be raised after disposal began;
        // the sweep pass that was in flight when disposal started must not raise one.
        await WaitUntilAsync(() => harness.Changes == changesBefore + 1);
        Assert.Equal(changesBefore + 1, harness.Changes);
        Assert.False(harness.Service.IsEnabled);
    }

    // ---- identity binding ----------------------------------------------------------------

    [Fact]
    public async Task Hello_IdentityUnavailable_SendsErrorAndCloses()
    {
        await using var harness = new Harness();
        harness.SeedLegacyGrant("ghost-client", Capabilities.PadFull);
        await EnableAsync(harness);
        var connection = harness.Transport.Connect(null);

        connection.Enqueue(IntegrationWireMessage.Hello("ghost-client", "Ghost", "1.0", new[] { Capabilities.PadFull }));

        var error = await connection.WaitForOutboundAsync(message => message.Type == MessageTypes.Error);
        Assert.Equal(ErrorCodes.IdentityUnavailable, error.Code);
        Assert.Equal(MessageTypes.Hello, error.RequestType);
        Assert.DoesNotContain(connection.DecodedOutbound(), message => message.Type == MessageTypes.HelloOk);
        await connection.WaitForDisposedAsync();
        await connection.WaitForHandlerAsync();
        Assert.Empty(harness.Service.GetPendingRequests());
        Assert.Empty(harness.Service.GetConnections());
        Assert.Equal(0, harness.Service.GetStatus().ConnectedClients);
    }

    [Fact]
    public async Task Hello_LegacyGrantWithoutIdentity_RequiresReapprovalAndRebindsGrantToRequestedCapabilities()
    {
        await using var harness = new Harness();
        harness.SeedLegacyGrant("legacy-client", Capabilities.PadFull, Capabilities.StateRead);
        await EnableAsync(harness);
        var identity = IntegrationClientIdentity.TryCreate(
            @"C:\Tools\legacy-client.exe",
            new string('c', IntegrationClientIdentity.Sha256HexLength),
            4096)!;
        var connection = harness.Transport.Connect(identity);

        connection.Enqueue(IntegrationWireMessage.Hello(
            "legacy-client",
            "Legacy",
            "1.0",
            new[] { Capabilities.PadFull }));

        var pending = await connection.WaitForOutboundAsync(message => message.Type == MessageTypes.ApprovalPending);
        Assert.Equal(new[] { Capabilities.PadFull }, pending.RequestedCapabilities);
        Assert.Empty(pending.AlreadyGranted!);
        Assert.DoesNotContain(connection.DecodedOutbound(), message => message.Type == MessageTypes.HelloOk);

        var request = Assert.Single(harness.Service.GetPendingRequests());
        Assert.Equal(pending.RequestId, request.RequestId);
        Assert.NotNull(request.ClientIdentity);
        Assert.True(identity.Matches(request.ClientIdentity));

        Assert.True(await harness.Service.ApproveAsync(pending.RequestId!));
        var result = await connection.WaitForOutboundAsync(message => message.Type == MessageTypes.ApprovalResult);
        Assert.True(result.Approved);
        Assert.Equal(new[] { Capabilities.PadFull }, result.GrantedCapabilities);
        var helloOk = await connection.WaitForOutboundAsync(message => message.Type == MessageTypes.HelloOk);
        Assert.Equal(new[] { Capabilities.PadFull }, helloOk.Capabilities);

        // The legacy grant is replaced by one bound to the approved executable and containing
        // only what was requested and approved now (StateRead was not requested).
        var grant = Assert.Single(harness.Service.GetGrants());
        Assert.Equal(new[] { Capabilities.PadFull }, grant.Capabilities);
        Assert.NotNull(grant.ClientIdentity);
        Assert.True(identity.Matches(grant.ClientIdentity));
        var reloaded = new IntegrationGrantStore(harness.Options.GrantsFilePath);
        var persisted = Assert.Single(reloaded.Load());
        Assert.NotNull(persisted.ClientIdentity);
        Assert.True(identity.Matches(persisted.ClientIdentity));
        Assert.Contains(identity.ExecutablePath, harness.ReadGrantsFile().Replace("\\\\", "\\", StringComparison.Ordinal), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Hello_GrantWithDifferentIdentity_RequiresReapproval()
    {
        await using var harness = new Harness();
        var original = IntegrationClientIdentity.TryCreate(
            @"C:\Tools\aim-assist.exe",
            new string('d', IntegrationClientIdentity.Sha256HexLength),
            1000)!;
        harness.SeedGrantWithIdentity("aim-assist", original, Capabilities.PadFull);
        await EnableAsync(harness);

        // The genuine executable keeps auto-approving with the stored grant.
        var genuine = harness.Transport.Connect(original);
        genuine.Enqueue(IntegrationWireMessage.Hello("aim-assist", "Aim Assist", "1.0", new[] { Capabilities.PadFull }));
        var genuineHello = await genuine.WaitForOutboundAsync(message => message.Type == MessageTypes.HelloOk);
        Assert.Equal(new[] { Capabilities.PadFull }, genuineHello.Capabilities);

        // Same path and size but a different image hash: the grant must not be inherited.
        var impostor = IntegrationClientIdentity.TryCreate(
            @"C:\Tools\aim-assist.exe",
            new string('e', IntegrationClientIdentity.Sha256HexLength),
            1000)!;
        var connection = harness.Transport.Connect(impostor);
        connection.Enqueue(IntegrationWireMessage.Hello("aim-assist", "Aim Assist", "1.0", new[] { Capabilities.PadFull }));

        var pending = await connection.WaitForOutboundAsync(message => message.Type == MessageTypes.ApprovalPending);
        Assert.Empty(pending.AlreadyGranted!);
        Assert.Equal(new[] { Capabilities.PadFull }, pending.RequestedCapabilities);
        Assert.DoesNotContain(connection.DecodedOutbound(), message => message.Type == MessageTypes.HelloOk);
        var request = Assert.Single(harness.Service.GetPendingRequests());
        Assert.True(impostor.Matches(request.ClientIdentity));
        Assert.False(genuine.Disposed);

        // Denying the newcomer leaves the original grant bound to the original executable.
        Assert.True(await harness.Service.DenyAsync(pending.RequestId!));
        var denied = await connection.WaitForOutboundAsync(message => message.Type == MessageTypes.ApprovalResult);
        Assert.False(denied.Approved);
        Assert.Equal(ApprovalReasons.Denied, denied.Reason);
        var stillOriginal = Assert.Single(harness.Service.GetGrants());
        Assert.True(original.Matches(stillOriginal.ClientIdentity));
        Assert.Equal(new[] { Capabilities.PadFull }, stillOriginal.Capabilities);
    }

    // ---- fail-closed approval ------------------------------------------------------------

    [Fact]
    public async Task Approve_SaveFailure_DoesNotGrantAndKeepsPending_ThenRetrySucceeds()
    {
        await using var harness = new Harness();
        await EnableAsync(harness);
        var connection = harness.Transport.Connect();
        connection.Enqueue(IntegrationWireMessage.Hello("new-client", "New Client", "1.0", new[] { Capabilities.PadFull }));
        var pending = await connection.WaitForOutboundAsync(message => message.Type == MessageTypes.ApprovalPending);

        // A directory at the grants path makes the atomic save fail.
        Directory.CreateDirectory(harness.Options.GrantsFilePath);
        try
        {
            Assert.False(await harness.Service.ApproveAsync(pending.RequestId!));

            Assert.DoesNotContain(connection.DecodedOutbound(), message => message.Type == MessageTypes.ApprovalResult);
            Assert.DoesNotContain(connection.DecodedOutbound(), message => message.Type == MessageTypes.HelloOk);
            Assert.False(connection.Disposed);
            var restored = Assert.Single(harness.Service.GetPendingRequests());
            Assert.Equal(pending.RequestId, restored.RequestId);
            Assert.Empty(harness.Service.GetGrants());
            var status = harness.Service.GetStatus();
            Assert.Equal(1, status.PendingCount);
            Assert.Contains("grant save failed", status.LastError, StringComparison.Ordinal);
            Assert.Equal(0, status.ApprovalsGranted);
        }
        finally
        {
            Directory.Delete(harness.Options.GrantsFilePath);
        }

        Assert.True(await harness.Service.ApproveAsync(pending.RequestId!));

        var result = await connection.WaitForOutboundAsync(message => message.Type == MessageTypes.ApprovalResult);
        Assert.True(result.Approved);
        Assert.Equal(pending.RequestId, result.RequestId);
        Assert.Equal(new[] { Capabilities.PadFull }, result.GrantedCapabilities);
        var helloOk = await connection.WaitForOutboundAsync(message => message.Type == MessageTypes.HelloOk);
        Assert.Equal(new[] { Capabilities.PadFull }, helloOk.Capabilities);
        Assert.Single(harness.Service.GetGrants());
        Assert.Empty(harness.Service.GetPendingRequests());
        Assert.Equal(1, harness.Service.GetStatus().ApprovalsGranted);
        Assert.Null(harness.Service.GetStatus().LastError);
    }

    // ---- approve supersede / deny cooldown -----------------------------------------------

    [Fact]
    public async Task Supersede_PendingWhileApprovedOwner_KeepsOwnerUntilApproval()
    {
        await using var harness = new Harness();
        await EnableAsync(harness);
        var first = harness.Transport.Connect();
        await ApproveClientAsync(harness, first, "owner-client", "Owner", new[] { Capabilities.PadAnalogRight });
        first.Enqueue(IntegrationWireMessage.StateSet(1, new Dictionary<string, double> { [Pad.RightStickX] = 0.5 }));
        await PingAsync(first, 1);
        Assert.Equal(0.5, Assert.Single(harness.Host.ApplyCalls).Controls[Pad.RightStickX]);

        // Same executable and client id, but asks for a capability the grant does not hold:
        // the newcomer waits for the user while the approved owner keeps running.
        var second = harness.Transport.Connect();
        second.Enqueue(IntegrationWireMessage.Hello("owner-client", "Owner Newcomer", "2.0", new[] { Capabilities.PadFull }));
        var pending = await second.WaitForOutboundAsync(message => message.Type == MessageTypes.ApprovalPending);
        Assert.Equal(new[] { Capabilities.PadFull }, pending.RequestedCapabilities);
        Assert.Equal(new[] { Capabilities.PadAnalogRight }, pending.AlreadyGranted);

        Assert.False(first.Disposed);
        await PingAsync(first, 2);
        Assert.DoesNotContain(
            first.DecodedOutbound(),
            message => message.Type == MessageTypes.ApprovalResult && message.Approved == false);

        var connections = harness.Service.GetConnections();
        Assert.Equal(2, connections.Count);
        Assert.True(connections[0].Approved);
        Assert.Equal(new[] { Capabilities.PadAnalogRight }, connections[0].GrantedCapabilities);
        Assert.False(connections[1].Approved);
        Assert.Equal("Owner Newcomer", connections[1].ClientName);
        Assert.Equal(2, harness.Service.GetStatus().ConnectedClients);
        Assert.Equal(1, harness.Service.GetStatus().PendingCount);

        first.Enqueue(IntegrationWireMessage.StateSet(2, new Dictionary<string, double> { [Pad.RightStickY] = -0.25 }));
        await PingAsync(first, 3);
        Assert.Equal(2, harness.Host.ApplyCalls.Count);

        // Approving the newcomer only now supersedes and closes the old owner.
        Assert.True(await harness.Service.ApproveAsync(pending.RequestId!));
        var approved = await second.WaitForOutboundAsync(message => message.Type == MessageTypes.ApprovalResult);
        Assert.True(approved.Approved);
        Assert.Equal(new[] { Capabilities.PadAnalogRight, Capabilities.PadFull }, approved.GrantedCapabilities);
        var helloOk = await second.WaitForOutboundAsync(message => message.Type == MessageTypes.HelloOk);
        Assert.Equal(new[] { Capabilities.PadAnalogRight, Capabilities.PadFull }, helloOk.Capabilities);

        var superseded = await first.WaitForOutboundAsync(
            message => message.Type == MessageTypes.ApprovalResult && message.Approved == false);
        Assert.Equal(ApprovalReasons.Superseded, superseded.Reason);
        await first.WaitForDisposedAsync();
        await first.WaitForHandlerAsync();
        Assert.Contains("owner-client", harness.Host.ReleaseCalls);

        var remaining = Assert.Single(harness.Service.GetConnections());
        Assert.True(remaining.Approved);
        Assert.Equal("Owner Newcomer", remaining.ClientName);
        Assert.Equal(new[] { Capabilities.PadAnalogRight, Capabilities.PadFull }, remaining.GrantedCapabilities);
        Assert.Equal(1, harness.Service.GetStatus().ConnectedClients);
        Assert.Equal(0, harness.Service.GetStatus().PendingCount);

        var grant = Assert.Single(harness.Service.GetGrants());
        Assert.Equal(new[] { Capabilities.PadAnalogRight, Capabilities.PadFull }, grant.Capabilities);
    }

    [Fact]
    public async Task Deny_Cooldown_AutoDeniesRepeatedHelloWithoutPending()
    {
        await using var harness = new Harness(denyCooldownMs: 30000);
        await EnableAsync(harness);
        var first = harness.Transport.Connect();
        first.Enqueue(IntegrationWireMessage.Hello("spam-client", "Spam", "1.0", new[] { Capabilities.PadFull }));
        var pending = await first.WaitForOutboundAsync(message => message.Type == MessageTypes.ApprovalPending);
        Assert.True(await harness.Service.DenyAsync(pending.RequestId!));
        var denied = await first.WaitForOutboundAsync(message => message.Type == MessageTypes.ApprovalResult);
        Assert.False(denied.Approved);
        Assert.Equal(ApprovalReasons.Denied, denied.Reason);
        await first.WaitForDisposedAsync();
        await first.WaitForHandlerAsync();

        harness.Time.Advance(TimeSpan.FromSeconds(10));
        var second = harness.Transport.Connect();
        second.Enqueue(IntegrationWireMessage.Hello("spam-client", "Spam", "1.0", new[] { Capabilities.PadFull }));

        var autoDenied = await second.WaitForOutboundAsync(message => message.Type == MessageTypes.ApprovalResult);
        Assert.False(autoDenied.Approved);
        Assert.Equal(ApprovalReasons.Denied, autoDenied.Reason);
        Assert.False(string.IsNullOrEmpty(autoDenied.RequestId));
        Assert.DoesNotContain(second.DecodedOutbound(), message => message.Type == MessageTypes.ApprovalPending);
        await second.WaitForDisposedAsync();
        await second.WaitForHandlerAsync();
        Assert.Empty(harness.Service.GetPendingRequests());
        Assert.Equal(2, harness.Service.GetStatus().ApprovalsDenied);

        harness.Time.Advance(TimeSpan.FromSeconds(21));
        var third = harness.Transport.Connect();
        third.Enqueue(IntegrationWireMessage.Hello("spam-client", "Spam", "1.0", new[] { Capabilities.PadFull }));
        var pendingAgain = await third.WaitForOutboundAsync(message => message.Type == MessageTypes.ApprovalPending);
        Assert.Equal(new[] { Capabilities.PadFull }, pendingAgain.RequestedCapabilities);
        Assert.Empty(pendingAgain.AlreadyGranted!);
    }

    [Fact]
    public async Task DenyCooldown_Zero_AllowsImmediateReRequest()
    {
        await using var harness = new Harness(denyCooldownMs: 0);
        await EnableAsync(harness);
        var first = harness.Transport.Connect();
        first.Enqueue(IntegrationWireMessage.Hello("spam-client", "Spam", "1.0", new[] { Capabilities.PadFull }));
        var pending = await first.WaitForOutboundAsync(message => message.Type == MessageTypes.ApprovalPending);
        Assert.True(await harness.Service.DenyAsync(pending.RequestId!));
        await first.WaitForDisposedAsync();

        var second = harness.Transport.Connect();
        second.Enqueue(IntegrationWireMessage.Hello("spam-client", "Spam", "1.0", new[] { Capabilities.PadFull }));
        var pendingAgain = await second.WaitForOutboundAsync(message => message.Type == MessageTypes.ApprovalPending);
        Assert.NotEqual(pending.RequestId, pendingAgain.RequestId);
        Assert.Single(harness.Service.GetPendingRequests());
    }

    [Fact]
    public async Task DenyCooldown_CapabilitiesRequest_AutoDeniesAndKeepsSessionOpen()
    {
        await using var harness = new Harness(denyCooldownMs: 30000);
        await EnableAsync(harness);
        var connection = harness.Transport.Connect();
        await ApproveClientAsync(harness, connection, "upgrader", "Upgrader", new[] { Capabilities.PadAnalogRight });

        connection.Enqueue(IntegrationWireMessage.CapabilitiesRequest(new[] { Capabilities.PadFull }));
        var pending = await connection.WaitForOutboundAsync(message =>
            message.Type == MessageTypes.ApprovalPending
            && message.RequestedCapabilities is not null
            && message.RequestedCapabilities.Contains(Capabilities.PadFull));
        var request = Assert.Single(harness.Service.GetPendingRequests());
        Assert.NotNull(request.ClientIdentity);
        Assert.True(FakeExternalInputConnection.DefaultIdentity.Matches(request.ClientIdentity));

        Assert.True(await harness.Service.DenyAsync(pending.RequestId!));
        await connection.WaitForOutboundAsync(
            message => message.Type == MessageTypes.ApprovalResult && message.RequestId == pending.RequestId);

        connection.Enqueue(IntegrationWireMessage.CapabilitiesRequest(new[] { Capabilities.PadFull }));
        var autoDenied = await connection.WaitForOutboundAsync(message =>
            message.Type == MessageTypes.ApprovalResult
            && message.Approved == false
            && message.RequestId != pending.RequestId);
        Assert.Equal(ApprovalReasons.Denied, autoDenied.Reason);
        Assert.Single(
            connection.DecodedOutbound(),
            message => message.Type == MessageTypes.ApprovalResult
                && message.Approved == false
                && message.RequestId == autoDenied.RequestId);
        Assert.Empty(harness.Service.GetPendingRequests());
        Assert.False(connection.Disposed);
        Assert.Equal(2, harness.Service.GetStatus().ApprovalsDenied);

        // The approved session keeps its existing capability while in cooldown.
        connection.Enqueue(IntegrationWireMessage.StateSet(1, new Dictionary<string, double> { [Pad.RightStickX] = 0.25 }));
        await PingAsync(connection, 1);
        Assert.Equal(0.25, Assert.Single(harness.Host.ApplyCalls).Controls[Pad.RightStickX]);

        harness.Time.Advance(TimeSpan.FromSeconds(31));
        connection.Enqueue(IntegrationWireMessage.CapabilitiesRequest(new[] { Capabilities.PadFull }));
        var pendingAgain = await connection.WaitForOutboundAsync(message =>
            message.Type == MessageTypes.ApprovalPending
            && message.RequestId != pending.RequestId
            && message.RequestedCapabilities is not null
            && message.RequestedCapabilities.Contains(Capabilities.PadFull));
        Assert.Equal(new[] { Capabilities.PadFull }, pendingAgain.RequestedCapabilities);
        Assert.Equal(new[] { Capabilities.PadAnalogRight }, pendingAgain.AlreadyGranted);
    }

    // ---- connected clients + last-seen persistence ---------------------------------------

    [Fact]
    public async Task GetConnections_ListsIdentifiedHelloSessionsOldestFirst()
    {
        await using var harness = new Harness();
        harness.SeedGrant("beta-client", Capabilities.StateRead);
        await EnableAsync(harness);

        // A connection that has not completed hello is not listed.
        var silent = harness.Transport.Connect();
        await WaitUntilAsync(() => harness.Service.GetStatus().ConnectedClients == 1);
        Assert.Empty(harness.Service.GetConnections());

        var first = harness.Transport.Connect();
        first.Enqueue(IntegrationWireMessage.Hello("alpha-client", "Alpha", "1.0", new[] { Capabilities.PadFull }));
        var alphaPending = await first.WaitForOutboundAsync(message => message.Type == MessageTypes.ApprovalPending);

        var second = harness.Transport.Connect();
        second.Enqueue(IntegrationWireMessage.Hello("beta-client", "Beta", "1.0", new[] { Capabilities.StateRead }));
        await second.WaitForOutboundAsync(message => message.Type == MessageTypes.HelloOk);

        var listed = harness.Service.GetConnections();
        Assert.Equal(2, listed.Count);
        Assert.Equal("alpha-client", listed[0].ClientId);
        Assert.Equal("Alpha", listed[0].ClientName);
        Assert.False(listed[0].Approved);
        Assert.Empty(listed[0].GrantedCapabilities);
        Assert.Equal(harness.Time.GetUtcNow(), listed[0].ConnectedAtUtc);
        Assert.NotNull(listed[0].ClientIdentity);
        Assert.True(FakeExternalInputConnection.DefaultIdentity.Matches(listed[0].ClientIdentity));
        Assert.Equal("beta-client", listed[1].ClientId);
        Assert.True(listed[1].Approved);
        Assert.Equal(new[] { Capabilities.StateRead }, listed[1].GrantedCapabilities);

        Assert.True(await harness.Service.ApproveAsync(alphaPending.RequestId!));
        listed = harness.Service.GetConnections();
        Assert.Equal(2, listed.Count);
        Assert.True(listed[0].Approved);
        Assert.Equal(new[] { Capabilities.PadFull }, listed[0].GrantedCapabilities);

        await silent.DisposeAsync();
        await second.DisposeAsync();
        await second.WaitForHandlerAsync();
        listed = harness.Service.GetConnections();
        Assert.Equal("alpha-client", Assert.Single(listed).ClientId);
    }

    [Fact]
    public async Task TouchLastSeen_PersistsOnInterval_AndFlushesOnDisable()
    {
        await using var harness = new Harness(lastSeenPersistIntervalMs: 30000);
        var seededAt = new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero);
        harness.SeedGrantAt("seen-client", seededAt, Capabilities.PadFull);
        await EnableAsync(harness);
        var connection = harness.Transport.Connect();
        connection.Enqueue(IntegrationWireMessage.Hello("seen-client", "Seen", "1.0", new[] { Capabilities.PadFull }));
        await connection.WaitForOutboundAsync(message => message.Type == MessageTypes.HelloOk);

        DateTimeOffset PersistedLastSeen()
        {
            var store = new IntegrationGrantStore(harness.Options.GrantsFilePath);
            return Assert.Single(store.Load()).LastSeenUtc;
        }

        var t0 = harness.Time.GetUtcNow();
        connection.Enqueue(IntegrationWireMessage.StateSet(1, new Dictionary<string, double> { [Pad.FaceSouth] = 1 }));
        await PingAsync(connection, 1);
        Assert.Equal(t0, harness.Service.GetGrants().Single().LastSeenUtc);
        Assert.Equal(seededAt, PersistedLastSeen());

        harness.Time.Advance(TimeSpan.FromSeconds(10));
        connection.Enqueue(IntegrationWireMessage.StateSet(2, new Dictionary<string, double> { [Pad.FaceSouth] = 0 }));
        await PingAsync(connection, 2);
        Assert.Equal(t0 + TimeSpan.FromSeconds(10), harness.Service.GetGrants().Single().LastSeenUtc);
        Assert.Equal(seededAt, PersistedLastSeen());

        harness.Time.Advance(TimeSpan.FromSeconds(25));
        connection.Enqueue(IntegrationWireMessage.StateSet(3, new Dictionary<string, double> { [Pad.FaceSouth] = 1 }));
        await PingAsync(connection, 3);
        Assert.Equal(t0 + TimeSpan.FromSeconds(35), harness.Service.GetGrants().Single().LastSeenUtc);
        Assert.Equal(t0 + TimeSpan.FromSeconds(35), PersistedLastSeen());

        harness.Time.Advance(TimeSpan.FromSeconds(5));
        connection.Enqueue(IntegrationWireMessage.StateSet(4, new Dictionary<string, double> { [Pad.FaceSouth] = 0 }));
        await PingAsync(connection, 4);
        Assert.Equal(t0 + TimeSpan.FromSeconds(40), harness.Service.GetGrants().Single().LastSeenUtc);
        Assert.Equal(t0 + TimeSpan.FromSeconds(35), PersistedLastSeen());

        await harness.Service.DisableAsync();
        Assert.Equal(t0 + TimeSpan.FromSeconds(40), PersistedLastSeen());
        Assert.Null(harness.Service.GetStatus().LastError);
    }

    [Fact]
    public async Task TouchLastSeen_PersistFailure_RecordsTransientError_ThenClearsOnNextSuccessfulSave()
    {
        await using var harness = new Harness(lastSeenPersistIntervalMs: 30000);
        var seededAt = new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero);
        harness.SeedGrantAt("seen-client", seededAt, Capabilities.PadFull);
        await EnableAsync(harness);
        var connection = harness.Transport.Connect();
        connection.Enqueue(IntegrationWireMessage.Hello("seen-client", "Seen", "1.0", new[] { Capabilities.PadFull }));
        await connection.WaitForOutboundAsync(message => message.Type == MessageTypes.HelloOk);

        var t0 = harness.Time.GetUtcNow();
        connection.Enqueue(IntegrationWireMessage.StateSet(1, new Dictionary<string, double> { [Pad.FaceSouth] = 1 }));
        await PingAsync(connection, 1);

        // A directory at the grants path makes the interval save fail.
        File.Delete(harness.Options.GrantsFilePath);
        Directory.CreateDirectory(harness.Options.GrantsFilePath);
        try
        {
            harness.Time.Advance(TimeSpan.FromSeconds(30));
            connection.Enqueue(IntegrationWireMessage.StateSet(2, new Dictionary<string, double> { [Pad.FaceSouth] = 0 }));
            await PingAsync(connection, 2);

            var failedStatus = harness.Service.GetStatus();
            Assert.Contains("grant save failed", failedStatus.LastError, StringComparison.Ordinal);
            Assert.True(failedStatus.Enabled);
        }
        finally
        {
            Directory.Delete(harness.Options.GrantsFilePath);
        }

        // The failed update stays dirty, so the next interval save persists it and clears
        // the stale transient error.
        harness.Time.Advance(TimeSpan.FromSeconds(30));
        connection.Enqueue(IntegrationWireMessage.StateSet(3, new Dictionary<string, double> { [Pad.FaceSouth] = 1 }));
        await PingAsync(connection, 3);

        Assert.Null(harness.Service.GetStatus().LastError);
        var store = new IntegrationGrantStore(harness.Options.GrantsFilePath);
        var entry = Assert.Single(store.Load());
        Assert.Equal(t0 + TimeSpan.FromSeconds(60), entry.LastSeenUtc);
    }

    // ---- session-scoped approvals (BreadBox Aim) -------------------------------------------

    [Fact]
    public void SessionScopedOptions_DefaultPrefixMatchesOnlyAimIds()
    {
        var options = new IntegrationBridgeOptions();

        Assert.True(options.IsSessionScopedClientId("breadbox.aim"));
        Assert.True(options.IsSessionScopedClientId("breadbox.aim.0123456789ab"));
        Assert.True(options.IsSessionScopedClientId("BREADBOX.AIM.0123456789AB"));
        Assert.False(options.IsSessionScopedClientId("breadbox.aimless"));
        Assert.False(options.IsSessionScopedClientId("breadbox.aim-assist"));
        Assert.False(options.IsSessionScopedClientId("aim-assist"));
        Assert.False(options.IsSessionScopedClientId(" "));
        Assert.False(options.IsSessionScopedClientId(null));
    }

    [Fact]
    public async Task SessionScopedClient_SeededGrant_DoesNotAutoApprove_AndStaleGrantIsRemovedOnApproval()
    {
        const string clientId = "breadbox.aim.0123456789ab";
        await using var harness = new Harness();
        harness.SeedGrant(clientId, Capabilities.PadFull);
        await EnableAsync(harness);
        var connection = harness.Transport.Connect();
        connection.Enqueue(IntegrationWireMessage.Hello(
            clientId,
            "BreadBox Aim (0123456789ab)",
            "1.0",
            new[] { Capabilities.PadFull }));

        var pending = await connection.WaitForOutboundAsync(message => message.Type == MessageTypes.ApprovalPending);
        Assert.Equal(new[] { Capabilities.PadFull }, pending.RequestedCapabilities);
        Assert.Empty(pending.AlreadyGranted!);
        Assert.DoesNotContain(connection.DecodedOutbound(), message => message.Type == MessageTypes.HelloOk);
        Assert.Single(harness.Service.GetGrants());
        Assert.Equal(1, harness.Service.GetStatus().GrantCount);

        Assert.True(await harness.Service.ApproveAsync(pending.RequestId!));
        var approved = await connection.WaitForOutboundAsync(message => message.Type == MessageTypes.ApprovalResult);
        Assert.True(approved.Approved);
        Assert.Equal(new[] { Capabilities.PadFull }, approved.GrantedCapabilities);
        var helloOk = await connection.WaitForOutboundAsync(message => message.Type == MessageTypes.HelloOk);
        Assert.Equal(new[] { Capabilities.PadFull }, helloOk.Capabilities);

        Assert.Empty(harness.Service.GetGrants());
        var status = harness.Service.GetStatus();
        Assert.Equal(0, status.GrantCount);
        Assert.Equal(1, status.ApprovalsGranted);
        var store = new IntegrationGrantStore(harness.Options.GrantsFilePath);
        Assert.Empty(store.Load());
        Assert.DoesNotContain(clientId, harness.ReadGrantsFile(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task SessionScopedClient_ApprovalIsNotPersisted_AndReconnectRequiresFreshApproval()
    {
        const string clientId = "breadbox.aim.abcdef012345";
        await using var harness = new Harness();
        await EnableAsync(harness);
        var first = harness.Transport.Connect();
        await ApproveClientAsync(
            harness,
            first,
            clientId,
            "BreadBox Aim (abcdef012345)",
            new[] { Capabilities.PadAnalogRight });

        Assert.Empty(harness.Service.GetGrants());
        Assert.False(File.Exists(harness.Options.GrantsFilePath));
        Assert.Equal(0, harness.Service.GetStatus().GrantCount);

        await first.DisposeAsync();
        await first.WaitForHandlerAsync();

        var second = harness.Transport.Connect();
        second.Enqueue(IntegrationWireMessage.Hello(
            clientId,
            "BreadBox Aim (abcdef012345)",
            "1.0",
            new[] { Capabilities.PadAnalogRight }));
        var pending = await second.WaitForOutboundAsync(message => message.Type == MessageTypes.ApprovalPending);
        Assert.Equal(new[] { Capabilities.PadAnalogRight }, pending.RequestedCapabilities);
        Assert.Empty(pending.AlreadyGranted!);
        Assert.DoesNotContain(second.DecodedOutbound(), message => message.Type == MessageTypes.HelloOk);
        Assert.Equal(1, harness.Service.GetStatus().PendingCount);
    }

    [Fact]
    public async Task SessionScopedClient_StaleGrantRemovalFailure_StillApprovesLiveSessionAndRecordsTransientError()
    {
        const string clientId = "breadbox.aim.feedfacecafe";
        await using var harness = new Harness();
        harness.SeedGrant(clientId, Capabilities.PadFull);
        await EnableAsync(harness);
        var connection = harness.Transport.Connect();
        connection.Enqueue(IntegrationWireMessage.Hello(
            clientId,
            "BreadBox Aim (feedfacecafe)",
            "1.0",
            new[] { Capabilities.PadFull }));
        var pending = await connection.WaitForOutboundAsync(message => message.Type == MessageTypes.ApprovalPending);

        // A reader that denies write/delete access to the grants file lets the stale grant load
        // but makes the revocation save fail.
        using (new FileStream(
                   harness.Options.GrantsFilePath,
                   FileMode.Open,
                   FileAccess.Read,
                   FileShare.Read))
        {
            Assert.True(await harness.Service.ApproveAsync(pending.RequestId!));
            var approved = await connection.WaitForOutboundAsync(message => message.Type == MessageTypes.ApprovalResult);
            Assert.True(approved.Approved);
            var helloOk = await connection.WaitForOutboundAsync(message => message.Type == MessageTypes.HelloOk);
            Assert.Equal(new[] { Capabilities.PadFull }, helloOk.Capabilities);
            Assert.False(connection.Disposed);
            await PingAsync(connection, 1);

            var status = harness.Service.GetStatus();
            Assert.Equal(1, status.ApprovalsGranted);
            Assert.Contains("grant save failed", status.LastError, StringComparison.Ordinal);
            Assert.Equal(0, status.GrantCount);
            Assert.Empty(harness.Service.GetGrants());
        }

        // The stale grant remains on disk only because the write failed; it is still never
        // auto-approved for a session-scoped client.
        Assert.Contains(clientId, harness.ReadGrantsFile(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task SessionScopedClient_CustomPrefixAndPredicate_AreHonoredAndNotPersisted()
    {
        await using var harness = new Harness(
            sessionScopedClientIdPrefixes: new[] { "Custom.Session." },
            sessionScopedClientPredicate: id => id.StartsWith("special-", StringComparison.Ordinal));
        Assert.True(harness.Options.IsSessionScopedClientId("custom.session"));
        Assert.True(harness.Options.IsSessionScopedClientId("custom.session.abc"));
        Assert.True(harness.Options.IsSessionScopedClientId("special-1"));
        Assert.False(harness.Options.IsSessionScopedClientId("breadbox.aim.0123456789ab"));

        await EnableAsync(harness);
        var custom = harness.Transport.Connect();
        await ApproveClientAsync(harness, custom, "custom.session.one", "Custom", new[] { Capabilities.PadFull });
        var special = harness.Transport.Connect();
        await ApproveClientAsync(harness, special, "special-1", "Special", new[] { Capabilities.StateRead });
        Assert.Empty(harness.Service.GetGrants());
        Assert.False(File.Exists(harness.Options.GrantsFilePath));

        // Replacing the prefix list means the default Aim prefix is no longer session-scoped.
        var aim = harness.Transport.Connect();
        await ApproveClientAsync(harness, aim, "breadbox.aim.0123456789ab", "Aim", new[] { Capabilities.StateRead });
        Assert.Single(harness.Service.GetGrants());
        Assert.Equal(1, harness.Service.GetStatus().GrantCount);
    }

    [Fact]
    public async Task Revoke_SessionScopedLiveClientWithoutStoredGrant_ClosesConnectionAndReleasesState()
    {
        const string clientId = "breadbox.aim.revoke000001";
        await using var harness = new Harness();
        await EnableAsync(harness);
        var connection = harness.Transport.Connect();
        await ApproveClientAsync(harness, connection, clientId, "BreadBox Aim", new[] { Capabilities.PadFull });
        connection.Enqueue(IntegrationWireMessage.StateSet(1, new Dictionary<string, double> { [Pad.FaceSouth] = 1 }));
        await PingAsync(connection, 1);
        Assert.Single(harness.Host.ApplyCalls);
        Assert.Empty(harness.Service.GetGrants());

        Assert.True(await harness.Service.RevokeAsync(clientId));

        var revoked = await connection.WaitForOutboundAsync(
            message => message.Type == MessageTypes.ApprovalResult && message.Approved == false);
        Assert.Equal(ApprovalReasons.Revoked, revoked.Reason);
        await connection.WaitForDisposedAsync();
        await connection.WaitForHandlerAsync();
        Assert.Contains(clientId, harness.Host.ReleaseCalls);
        Assert.Equal(0, harness.Service.GetStatus().ConnectedClients);
        Assert.Equal(0, harness.Service.GetStatus().AppliedClients);
        Assert.False(await harness.Service.RevokeAsync(clientId));
        Assert.False(await harness.Service.RevokeAsync("never-seen"));
    }
}
