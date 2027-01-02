using System.Reflection;
using Bread.Aim.Core;
using Bread.Aim.Other;

namespace Bread.Aim.Input;

/// <summary>
///     Owns the single Bread integration client and its output pump for the whole process. The UI reads
///     <see cref="Snapshot"/> and listens to <see cref="StatusChanged"/>; nothing else talks to the bridge.
/// </summary>
public static class BreadBridgeService
{
    private static readonly object Gate = new();
    private static BreadBridge? _bridge;
    private static BreadOutputPump? _pump;
    private static BridgeSnapshot _snapshot = new();
    private static bool _started;

    public static BreadPadSender Pad { get; } = new();

    public static BridgeSnapshot Snapshot => Volatile.Read(ref _snapshot);

    public static bool IsRunning => _started && _bridge != null;

    public static int RateHz { get; private set; } = BreadOutputPump.DefaultRateHz;

    /// <summary>Per-process client id presented to Bread, when started.</summary>
    public static string? SessionClientId => _bridge?.ClientId;

    /// <summary>Per-process client display name presented to Bread, when started.</summary>
    public static string? SessionClientName => _bridge?.ClientName;

    /// <summary>Raised from a background thread whenever the bridge state changes.</summary>
    public static event Action<BridgeSnapshot>? StatusChanged;

    public static void Start(int rateHz = BreadOutputPump.DefaultRateHz)
    {
        lock (Gate)
        {
            if (_started) return;
            _started = true;
            RateHz = Math.Clamp(rateHz, BreadOutputPump.MinRateHz, BreadOutputPump.MaxRateHz);
            var version = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "1.0.0";
            var identity = BreadBridgeDefaults.CreateSessionIdentity();
            var bridge = new BreadBridge(identity.ClientId, identity.ClientName, version,
                BreadBridgeDefaults.Capabilities, autoReconnect: true);
            _bridge = bridge;
            bridge.Changed += OnBridgeChanged;
            _pump = new BreadOutputPump(bridge, _ => InputSender.ComposeFrame(), RateHz);
            _pump.Start();
        }
        _ = ConnectCoreAsync();
    }

    private static void OnBridgeChanged(BridgeSnapshot snapshot)
    {
        Volatile.Write(ref _snapshot, snapshot);
        try { StatusChanged?.Invoke(snapshot); }
        catch { /* UI subscribers marshal themselves */ }
    }

    /// <summary>Start (or retry) the connection to Bread. Never throws; failures land in the snapshot.</summary>
    public static Task ConnectAsync()
    {
        if (!_started) Start();
        return ConnectCoreAsync();
    }

    private static async Task ConnectCoreAsync()
    {
        var bridge = _bridge;
        if (bridge == null) return;
        try
        {
            await bridge.ConnectAsync().ConfigureAwait(false);
            if (bridge.Snapshot.IsApproved) await bridge.RefreshAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            AppDebugLog.Info("Bread", "Connect failed: " + ex.Message);
        }
    }

    public static async Task DisconnectAsync()
    {
        Pad.ReleaseAll();
        var bridge = _bridge;
        if (bridge == null) return;
        try { await bridge.DisconnectAsync().ConfigureAwait(false); } catch { /* ignored */ }
    }

    /// <summary>Round-trip state.get and update the snapshot (approval / emulation status may change on the host).</summary>
    public static async Task RefreshAsync()
    {
        var bridge = _bridge;
        if (bridge == null) return;
        try { await bridge.RefreshAsync().ConfigureAwait(false); } catch { /* ignored */ }
    }

    public static async Task ShutdownAsync()
    {
        lock (Gate)
        {
            if (!_started) return;
            _started = false;
        }
        Pad.ReleaseAll();
        var pump = _pump;
        _pump = null;
        if (pump != null)
        {
            try { await pump.StopAsync().ConfigureAwait(false); } catch { /* ignored */ }
        }
        var bridge = _bridge;
        _bridge = null;
        if (bridge != null)
        {
            bridge.Changed -= OnBridgeChanged;
            try { await bridge.DisposeAsync().ConfigureAwait(false); } catch { /* ignored */ }
        }
        OnBridgeChanged(new BridgeSnapshot { State = BridgeState.Disconnected });
    }
}
