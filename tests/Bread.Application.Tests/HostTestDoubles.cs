namespace Bread.Application.Tests;

using Bread.Core.Domain;
using Bread.Core.Emulation;
using Bread.Core.Input;
using Bread.Core.Masking;
using Bread.Core.Preset;
using Bread.Core.Profiles;
using Bread.Integrations.Protocol;
using Microsoft.Extensions.Logging;

internal sealed class FakeInputMonitor : IInputMonitor, IMouseMoveDeadZoneConfigurable
{
    public int MouseMoveDeadZone { get; set; }

    public event EventHandler<InputEventArgs>? InputActivity;

    public event EventHandler<InputDeviceChangedEventArgs>? InputDeviceChanged;

    public event EventHandler<MouseMovementEventArgs>? MouseMovement;

    public List<Keyboard> KeyboardsList { get; } = new();

    public List<Mouse> MiceList { get; } = new();

    public IReadOnlyList<Keyboard> Keyboards => KeyboardsList;

    public IReadOnlyList<Mouse> Mice => MiceList;

    public bool IsRunning { get; private set; }

    public int StartCount { get; private set; }

    public int StopCount { get; private set; }

    public int DisposeCount { get; private set; }

    public bool ThrowOnStart { get; set; }

    public void Start()
    {
        StartCount++;
        if (ThrowOnStart)
        {
            throw new InvalidOperationException("monitor start failed");
        }

        IsRunning = true;
    }

    public void Stop()
    {
        StopCount++;
        IsRunning = false;
    }

    public Func<InputDevice, InputKey, bool>? KeyDownProvider { get; set; }

    /// <summary>
    /// Optional clock used when an event carries no explicit timestamp. Hosts with a manual
    /// time provider wire this so synthetic input shares the deterministic timeline.
    /// </summary>
    public Func<long>? TimestampProvider { get; set; }

    public bool IsKeyDown(InputDevice device, InputKey key)
    {
        ArgumentNullException.ThrowIfNull(device);
        return KeyDownProvider?.Invoke(device, key) ?? false;
    }

    public bool? IsPhysicallyDown(InputDevice device, InputKey key)
    {
        ArgumentNullException.ThrowIfNull(device);
        return null;
    }

    public void RaiseInput(InputDevice device, InputKey key, bool isDown, long? timestampTicks = null)
    {
        InputActivity?.Invoke(this, new InputEventArgs(device, key, isDown, false)
        {
            Timestamp = timestampTicks ?? TimestampProvider?.Invoke() ?? global::System.Diagnostics.Stopwatch.GetTimestamp(),
        });
    }

    public void RaiseDeviceChanged(InputDevice device, bool isRemoved)
    {
        InputDeviceChanged?.Invoke(this, new InputDeviceChangedEventArgs(device, isRemoved));
    }

    public void RaiseMouseMovement(InputDevice device, int deltaX, int deltaY, long? timestampTicks = null)
    {
        MouseMovement?.Invoke(this, new MouseMovementEventArgs(device, deltaX, deltaY, timestampTicks ?? TimestampProvider?.Invoke()));
    }

    public void Dispose()
    {
        DisposeCount++;
        IsRunning = false;
    }
}

internal sealed class FakeGamepadInputSource : IGamepadInputSource
{
    public event EventHandler<GamepadInputSnapshotEventArgs>? SnapshotAvailable;

    public bool IsRunning { get; private set; }

    public string? ActiveDeviceId { get; private set; }

    public int StartCount { get; private set; }

    public int StopCount { get; private set; }

    public int DisposeCount { get; private set; }

    public bool Disposed { get; private set; }

    public void Start()
    {
        StartCount++;
        IsRunning = true;
        ActiveDeviceId = "controller";
    }

    public void Stop()
    {
        StopCount++;
        IsRunning = false;
        ActiveDeviceId = null;
    }

    public void RaiseSnapshot(GamepadInputSnapshot snapshot)
    {
        ActiveDeviceId = snapshot.IsConnected ? snapshot.DeviceId : null;
        SnapshotAvailable?.Invoke(this, new GamepadInputSnapshotEventArgs(snapshot));
    }

    public void Dispose()
    {
        DisposeCount++;
        Disposed = true;
        IsRunning = false;
        ActiveDeviceId = null;
    }
}

internal sealed class FakeKeyboardOutput : IKeyboardOutput, IDisposable
{
    private readonly Dictionary<InputKey, bool> _states = new();

    public List<(InputKey Key, bool Pressed)> Calls { get; } = new();

    public bool Disposed { get; private set; }

    public bool IsPressed(InputKey key) => _states.GetValueOrDefault(key);

    public void SetKeyState(InputKey key, bool isPressed)
    {
        _states[key] = isPressed;
        Calls.Add((key, isPressed));
    }

    public void Dispose()
    {
        Disposed = true;
    }
}

internal sealed class FakeInputBus : IXInputBus, IVirtualControllerDriver, IDisposable
{
    public int MaxControllers { get; set; } = 4;

    public int EmptySlotsCount { get; set; } = 4;

    public int ClearAllTagsCount { get; private set; }

    public List<uint> ClearedLeds { get; } = new();

    public bool Disposed { get; private set; }

    public bool DriverInstalled { get; set; } = true;

    public int InstallDriverCount { get; private set; }

    public int RefreshDriverStateCount { get; private set; }

    public bool IsDriverInstalled => DriverInstalled;

    public void InstallDriver()
    {
        InstallDriverCount++;
        DriverInstalled = true;
    }

    public void RefreshDriverState() => RefreshDriverStateCount++;

    public void ClearAllTags() => ClearAllTagsCount++;

    public void ClearTagForLed(uint ledNumber) => ClearedLeds.Add(ledNumber);

    public void Dispose() => Disposed = true;
}

internal sealed class FakeVirtualGamepad : IVirtualGamepad
{
    private readonly Dictionary<uint, bool> _buttons = new();
    private readonly Dictionary<uint, byte> _triggers = new();
    private readonly Dictionary<uint, short> _axes = new();
    private int _dpad;
    private readonly List<(uint Button, bool Value)> _buttonWrites = new();

    public FakeVirtualGamepad(uint userIndex)
    {
        UserIndex = userIndex;
        FriendlyName = $"Fake Gamepad #{userIndex}";
    }

    public event EventHandler? Disconnected;

    public uint UserIndex { get; }

    public string FriendlyName { get; }

    public bool Exists { get; set; }

    public bool IsOwned { get; set; }

    public uint LedNumber { get; set; }

    public int PlugInCount { get; private set; }

    public int UnplugCount { get; private set; }

    public bool PlugIn()
    {
        PlugInCount++;
        if (PlugInException is not null)
        {
            throw PlugInException;
        }

        IsOwned = true;
        Exists = true;
        return true;
    }

    public Exception? PlugInException { get; set; }

    public bool Unplug(bool isForced)
    {
        UnplugCount++;
        IsOwned = false;
        Exists = false;
        return true;
    }

    /// <summary>Every button write pushed to the virtual controller, in order (tests only).</summary>
    public IReadOnlyList<(uint Button, bool Value)> ButtonWrites => _buttonWrites;

    public bool SetButtonState(uint button, bool value)
    {
        _buttons[button] = value;
        _buttonWrites.Add((button, value));
        return true;
    }

    public bool SetTriggerState(uint trigger, byte value)
    {
        _triggers[trigger] = value;
        return true;
    }

    public bool SetDpadState(int value)
    {
        _dpad = value;
        return true;
    }

    public bool SetAxisState(uint axis, short value)
    {
        _axes[axis] = value;
        return true;
    }

    public bool SetCustomFunctionState(uint function, bool value) =>
        CustomFunctionHelper.SetFunctionState(this, (XboxCustomFunction)function, value);

    public bool GetButtonState(uint button) => _buttons.GetValueOrDefault(button);

    public byte GetTriggerState(uint trigger) => _triggers.GetValueOrDefault(trigger);

    public int GetDpadState() => _dpad;

    public short GetAxisState(uint axis) => _axes.GetValueOrDefault(axis);

    public bool GetCustomFunctionState(uint function)
    {
        var customFunction = (XboxCustomFunction)function;
        return CustomFunctionHelper.GetFunctionType(customFunction) switch
        {
            FunctionType.Button => GetButtonState((uint)CustomFunctionHelper.GetXboxButton(customFunction)),
            FunctionType.Trigger => GetTriggerState((uint)CustomFunctionHelper.GetXboxTrigger(customFunction)) != 0,
            FunctionType.Axis => GetAxisState((uint)CustomFunctionHelper.GetXboxAxis(customFunction, out _)) != 0,
            FunctionType.Dpad => (GetDpadState() & (int)CustomFunctionHelper.GetDpadDirection(customFunction)) != 0,
            _ => false
        };
    }

    public void RaiseDisconnected() => Disconnected?.Invoke(this, EventArgs.Empty);
}

internal sealed class FakeMaskingService : IHidMaskingService
{
    private readonly List<HidMaskingRule> _rules = new();

    public event EventHandler? RulesChanged;

    public bool IsAvailable { get; set; } = true;

    public string? ProxyPath { get; set; } = @"C:\fake\hidshim.exe";

    public IReadOnlyList<HidMaskingRule> Rules => _rules;

    public IReadOnlyList<HidShimProcessCandidate> ProcessSuggestions { get; set; } =
        Array.Empty<HidShimProcessCandidate>();

    public int ApplyCount { get; private set; }

    public int RefreshProxyPathCount { get; private set; }

    public bool Disposed { get; private set; }

    public void RefreshProxyPath() => RefreshProxyPathCount++;

    public IReadOnlyList<HidShimProcessCandidate> FindRunningProcessSuggestions() => ProcessSuggestions;

    public void SetRules(IEnumerable<HidMaskingRule> rules)
    {
        ArgumentNullException.ThrowIfNull(rules);
        _rules.Clear();
        _rules.AddRange(rules.Select(rule => rule.Normalize()));
        RulesChanged?.Invoke(this, EventArgs.Empty);
    }

    public HidMaskingResult Apply()
    {
        ApplyCount++;
        return new HidMaskingResult(true, @"C:\fake\rules.json", new[] { 1 }, "applied");
    }

    public IReadOnlyList<int> FindTargetProcessIds() => Array.Empty<int>();

    public void Clear()
    {
        _rules.Clear();
        RulesChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose() => Disposed = true;
}

internal sealed class FakeDeviceCleanupService : IDeviceCleanupService
{
    public DeviceInventorySnapshot Inventory { get; set; } = DeviceInventorySnapshot.Empty;

    public DeviceRemovalResult? GhostResult { get; set; }

    public DeviceRemovalResult? DuplicateResult { get; set; }

    public string? DuplicateBackupPath { get; set; }

    public Exception? ScanException { get; set; }

    public Exception? RemovalException { get; set; }

    public int ScanCount { get; private set; }

    public List<DeviceInventoryEntry> RemovedGhosts { get; } = new();

    public List<(DeviceInventoryEntry Entry, bool Confirmed)> RemovedDuplicates { get; } = new();

    public DeviceInventorySnapshot Scan()
    {
        ScanCount++;
        if (ScanException is not null)
        {
            throw ScanException;
        }

        return Inventory;
    }

    public DeviceInventorySnapshot GetInventory() => Scan();

    public DeviceRemovalResult RemoveGhost(DeviceInventoryEntry entry)
    {
        RemovedGhosts.Add(entry);
        if (RemovalException is not null)
        {
            throw RemovalException;
        }

        if (GhostResult is not null)
        {
            return GhostResult;
        }

        Inventory = DeviceInventorySnapshot.Classify(
            Inventory.Entries.Where(candidate =>
                !string.Equals(candidate.InstanceId, entry.InstanceId, StringComparison.OrdinalIgnoreCase)));
        return DeviceRemovalResult.Ok($"Removed ghost device '{entry.DisplayName}'.");
    }

    public DeviceRemovalResult RemoveActiveDuplicate(DeviceInventoryEntry entry, bool confirmed)
    {
        RemovedDuplicates.Add((entry, confirmed));
        if (RemovalException is not null)
        {
            throw RemovalException;
        }

        if (!confirmed)
        {
            return DeviceRemovalResult.Fail("Active duplicate removal requires explicit confirmation.");
        }

        if (DuplicateResult is not null)
        {
            return DuplicateResult;
        }

        Inventory = DeviceInventorySnapshot.Classify(
            Inventory.Entries.Where(candidate =>
                !string.Equals(candidate.InstanceId, entry.InstanceId, StringComparison.OrdinalIgnoreCase)));
        return DeviceRemovalResult.Ok(
            $"Removed active duplicate '{entry.DisplayName}'.",
            DuplicateBackupPath);
    }
}

internal sealed class FakeProcessSource : IRunningProcessDetailsSource
{
    public List<string> ProcessNames { get; } = new();

    public List<RunningProcessInfo> ProcessInfos { get; } = new();

    public int Calls { get; private set; }

    public IReadOnlyList<string> GetRunningProcessNames()
    {
        Calls++;
        return ProcessNames.ToArray();
    }

    public IReadOnlyList<RunningProcessInfo> GetRunningProcesses()
    {
        Calls++;
        return ProcessInfos
            .Concat(ProcessNames.Select((name, index) => new RunningProcessInfo(10000 + index, name)))
            .ToArray();
    }
}

internal sealed class ManualTimerProvider : TimeProvider
{
    public DateTimeOffset UtcNow { get; set; } = new(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>Deterministic monotonic timestamp returned by <see cref="GetTimestamp"/>.</summary>
    public long Timestamp { get; set; } = global::System.Diagnostics.Stopwatch.GetTimestamp();

    public List<ManualTimer> Timers { get; } = new();

    public override DateTimeOffset GetUtcNow() => UtcNow;

    public override long GetTimestamp() => Timestamp;

    public void Advance(TimeSpan delta)
    {
        UtcNow += delta;
        Timestamp += (long)(delta.TotalSeconds * global::System.Diagnostics.Stopwatch.Frequency);
    }

    public IEnumerable<ManualTimer> ActiveTimers => Timers.Where(timer => !timer.Disposed);

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new ManualTimer(callback, state, dueTime, period);
        Timers.Add(timer);
        return timer;
    }

    public void FireAll()
    {
        foreach (var timer in Timers.ToArray())
        {
            timer.Fire();
        }
    }
}

internal sealed class ManualTimer : ITimer
{
    private readonly TimerCallback _callback;
    private readonly object? _state;

    public ManualTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        _callback = callback;
        _state = state;
        DueTime = dueTime;
        Period = period;
    }

    public TimeSpan DueTime { get; }

    public TimeSpan Period { get; }

    public bool Disposed { get; private set; }

    public bool Change(TimeSpan dueTime, TimeSpan period) => !Disposed;

    public void Fire()
    {
        if (!Disposed)
        {
            _callback(_state);
        }
    }

    public void Dispose() => Disposed = true;

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }
}

internal sealed class TempDirectory : IDisposable
{
    public TempDirectory()
    {
        Path = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            "Bread.ApplicationTests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public string File(string name) => System.IO.Path.Combine(Path, name);

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(Path))
            {
                Directory.Delete(Path, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}

internal static class TestDevices
{
    public static Keyboard CreateKeyboard(uint deviceId = 1) =>
        new(deviceId, $@"HID\VID_KBD_{deviceId}", $"Keyboard_{deviceId:D2}", $"Test Keyboard {deviceId}");

    public static Mouse CreateMouse(uint deviceId = 11) =>
        new(deviceId, $@"HID\VID_MOUSE_{deviceId}", $"Mouse_{deviceId - 10:D2}", $"Test Mouse {deviceId - 10}");
}

internal sealed class HostFixture : IDisposable
{
    private readonly List<FakeVirtualGamepad> _gamepads = new();

    public HostFixture()
    {
        Temp = new TempDirectory();
        Monitor = new FakeInputMonitor();
        Bus = new FakeInputBus();
        Masking = new FakeMaskingService();
        DeviceCleanup = new FakeDeviceCleanupService();
        Processes = new FakeProcessSource();
        Time = new ManualTimerProvider();
        Monitor.TimestampProvider = () => Time.GetTimestamp();
        Options = new BreadHostOptions
        {
            PresetsFilePath = Temp.File("splitter_presets.xml"),
            GameProfilesFilePath = Temp.File("game_profiles.yaml"),
            MappingProfilesFilePath = Temp.File("mapping_profiles.json"),
            TrajectoriesFilePath = Temp.File("trajectories.json"),
            MacrosFilePath = Temp.File("macros.json"),
            GameProfilePollInterval = TimeSpan.FromSeconds(2),
            IntegrationGrantsFilePath = Temp.File(Path.Combine("integrations", "grants.json")),
            IntegrationPipeName = BreadPipeName.ForUser(Environment.UserName, Guid.NewGuid().ToString("N")),
            EmulationManagerOptions = new EmulationManagerOptions
            {
                SuggestInputDevicesForNewSlots = true,
                MinimumStartStopInterval = TimeSpan.Zero
            }
        };
    }

    public TempDirectory Temp { get; }

    public FakeInputMonitor Monitor { get; }

    public FakeInputBus Bus { get; }

    public FakeMaskingService Masking { get; }

    public FakeDeviceCleanupService DeviceCleanup { get; }

    public FakeProcessSource Processes { get; }

    public ManualTimerProvider Time { get; }

    public BreadHostOptions Options { get; set; }

    public IReadOnlyList<FakeVirtualGamepad> Gamepads => _gamepads;

    public BreadHost CreateHost(
        BreadHostOptions? options = null,
        bool includeMasking = true,
        ILoggerFactory? loggerFactory = null,
        IGamepadInputSource? gamepadSource = null,
        IKeyboardOutput? keyboardOutput = null,
        Bread.Application.Integrations.IExternalInputTransport? integrationTransport = null,
        IHidShimInstaller? hidShimInstaller = null,
        IDeviceCleanupService? deviceCleanupService = null,
        bool includeDeviceCleanup = true)
    {
        return new BreadHost(
            options ?? Options,
            Monitor,
            Bus,
            CreateGamepad,
            includeMasking ? Masking : null,
            Processes,
            Time,
            loggerFactory,
            gamepadSource,
            keyboardOutput,
            integrationTransport,
            hidShimInstaller,
            deviceCleanupService ?? (includeDeviceCleanup ? DeviceCleanup : null));
    }

    public FakeVirtualGamepad CreateGamepad(uint userIndex)
    {
        var gamepad = new FakeVirtualGamepad(userIndex);
        _gamepads.Add(gamepad);
        return gamepad;
    }

    public void Dispose() => Temp.Dispose();
}
