namespace Bread.Application;

using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Xml;
using Bread.Core.Analog;
using Bread.Core.Common;
using Bread.Core.Diagnostics;
using Bread.Core.Domain;
using Bread.Core.Emulation;
using Bread.Core.Input;
using Bread.Core.Macros;
using Bread.Core.Masking;
using Bread.Core.Preset;
using Bread.Core.Profiles;
using Bread.Core.Services;
using Bread.Core.Testing;
using Bread.Application.Integrations;
using Bread.Core.Translation;
using Bread.Infrastructure.Devices;
using Bread.Infrastructure.HidMaestro;
using Bread.Infrastructure.Keyboard;
using Bread.Infrastructure.Masking;
using Bread.Infrastructure.RawInput;
using Bread.Infrastructure.XInput;
using Bread.Integrations.Protocol;
using Microsoft.Extensions.Logging;

/// <summary>
/// UI-agnostic composition root wiring the Raw Input monitor, input/emulation managers, the
/// translation pipeline, preset and game-profile persistence and optional HID masking.
/// The WPF desktop client consumes this facade plus the underlying observables.
/// </summary>
public sealed class BreadHost : ObservableObject, IDisposable, IPresetAxisSink, IIntegrationHost
{
    private readonly BreadHostOptions _options;
    private readonly IInputMonitor _monitor;
    private readonly IXInputBus _xinputBus;
    private readonly IHidMaskingService? _maskingService;
    private readonly IHidShimInstaller? _hidShimInstaller;
    private readonly IDeviceCleanupService? _deviceCleanupService;
    private readonly IRunningProcessSource _processSource;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<BreadHost>? _logger;
    private readonly InputManager _inputManager;
    private readonly IGamepadInputSource? _gamepadSource;
    private readonly object _gamepadPassthroughSync = new();
    private IEmulationSlot[] _gamepadPassthroughSlots = Array.Empty<IEmulationSlot>();
    private GamepadInputSnapshot? _lastGamepadSnapshot;
    private bool _gamepadPassthroughEnabled;
    private readonly IKeyboardOutput? _keyboardOutput;
    private readonly MappingProfileStore _mappingProfileStore;
    private readonly MappingExecutor _mappingExecutor;
    private readonly AnalogControlRuntime _analogRuntime;
    private readonly MappingContextController _contextController;
    private readonly List<MappingProfile> _mappingProfiles;
    private readonly List<MappingGroup> _mappingGroups;
    private readonly List<AnalogConfigDefinition> _analogConfigs;
    private readonly TrajectoryLibraryStore _trajectoryStore;
    private readonly List<AnalogTrajectoryDefinition> _trajectories;
    private readonly TrajectoryPlaybackController _trajectoryPlayback = new();
    private readonly MotionTimelineRecorder _timeline = new();
    private readonly MacroLibraryStore _macroStore;
    private readonly List<MacroDefinition> _macros;
    private readonly MacroScheduler _macroScheduler;
    private readonly MacroRecorder _macroRecorder = new();
    private InputSnapshot? _lastMappingSnapshot;
    private int _lastAppliedMacroOverlayVersion;
    private readonly Dictionary<uint, string> _slotMappingProfiles = new();
    private readonly Dictionary<(uint Slot, string DeviceKey), DeviceLayerExecutor> _deviceLayerExecutors = new();
    private readonly ControllerTestStudio _controllerTestStudio = new();
    private DeviceAssignmentSet _deviceAssignments = new();
    private DeviceAssignmentSet _deviceRoutingSnapshot = new();
    private const double TimelineAnalogEpsilon = 0.002;
    private string _timelineLastActivatedSignature = string.Empty;
    private readonly HashSet<uint> _timelineLastControllerButtons = new();
    private readonly Dictionary<uint, byte> _timelineLastControllerTriggers = new();
    private int _timelineLastControllerDpad;
    private readonly TimelineAnalogCache[] _timelineAnalogCache = { new(), new() };
    private readonly long[] _timelineLastTrajectoryProgressTicks = new long[2];
    private static readonly long TimelineAnalogThrottleTicks = (long)(System.Diagnostics.Stopwatch.Frequency * 0.04);
    private static readonly long TimelineTrajectoryProgressTicks = (long)(System.Diagnostics.Stopwatch.Frequency * 0.25);
    private MappingProfile _activeCompositionAuthored = null!;
    private MappingCompositionResolution _activeCompositionResolution = null!;
    private readonly object _sync = new();
    private readonly object _mappingSync = new();
    private readonly object _mouseAccumSync = new();

    // Integrations bridge state. _integrationSync is the outermost host lock: it may be
    // taken before _mappingSync, never while holding _mappingSync/_gamepadPassthroughSync,
    // and it is never held across bridge async/pipe I/O or NotifyHostStateChanged.
    private readonly object _integrationSync = new();
    private readonly IntegrationBridgeService _integrations;

    // Serialises the host latch and every bridge enable/disable so a slot invalidation can
    // never race an enable and leave the host flag and the bridge disagreeing. Acquired before
    // _integrationSync. It is held across bridge EnableAsync/DisableAsync by design: the
    // bridge raises Changed after releasing its own lifecycle gate, so OnIntegrationsChanged
    // runs synchronously on the enabling/disabling thread while this gate is still held.
    // Subscribers to Integrations.Changed must therefore never call host integration
    // enable/disable synchronously (they would deadlock on this gate); OnIntegrationsChanged
    // itself never takes the gate and only reconciles under _integrationSync.
    private readonly SemaphoreSlim _integrationLifecycleGate = new(1, 1);
    private readonly Dictionary<string, AppliedIntegrationState> _integrationApplied = new(StringComparer.Ordinal);
    private bool _integrationBridgeEnabled;
    private bool _integrationEnableInFlight;
    private uint? _integrationLatchedSlot;
    private string? _integrationAnalogRightOwner;
    private bool _integrationsAutoStart;
    private string _integrationsTargetProcess = string.Empty;
    private Task? _pendingIntegrationEnable;
    private Task? _pendingIntegrationDisable;
    private readonly Dictionary<uint, Preset> _basePresets = new();
    private readonly Dictionary<uint, GameProfile> _slotGameProfiles = new();
    private readonly Dictionary<uint, Preset> _slotProfilePresets = new();

    private Preset? _preferredPreset;
    private GameProfile? _activeGameProfile;
    private Preset? _activeProfilePreset;
    private ITimer? _profileTimer;
    private ITimer? _analogTimer;
    private MappingContextResolution _contextResolution = MappingContextResolution.CreateBase(Array.Empty<InputMapping>());
    private string _contextSignature = string.Empty;
    private bool _isApplicationFocused = true;
    private string? _lastPresetError;
    private string? _lastProfileError;
    private TimeSpan _profilePollInterval;
    private bool _automaticProfileSwitchingEnabled = true;
    private volatile bool _translationPaused;
    private IReadOnlyList<HidMaskingRule>? _suspendedMaskingRules;
    private bool _disposed;
    private long _lastAnalogTimestamp;
    private uint _selectedSlot = 1;

    // Coalesced mouse movement pending between the capture thread and the analogue runtime.
    private double _pendingMouseX;
    private double _pendingMouseY;
    private long _pendingMouseTimestamp;
    private string? _pendingMouseKey;

    public BreadHost(
        BreadHostOptions options,
        IInputMonitor monitor,
        IXInputBus xinputBus,
        Func<uint, IVirtualGamepad>? gamepadFactory = null,
        IHidMaskingService? maskingService = null,
        IRunningProcessSource? processSource = null,
        TimeProvider? timeProvider = null,
        ILoggerFactory? loggerFactory = null,
        IGamepadInputSource? gamepadSource = null,
        IKeyboardOutput? keyboardOutput = null,
        IExternalInputTransport? integrationTransport = null,
        IHidShimInstaller? hidShimInstaller = null,
        IDeviceCleanupService? deviceCleanupService = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(monitor);
        ArgumentNullException.ThrowIfNull(xinputBus);

        var emulationOptions = options.EmulationManagerOptions
            ?? throw new ArgumentException("Emulation options are required.", nameof(options));
        if (emulationOptions.MaxSlotsCount is < 1 or > 4)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "MaxSlotsCount must be between 1 and 4.");
        }

        if (options.InitialSlotCount < 1 || options.InitialSlotCount > emulationOptions.MaxSlotsCount)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                $"InitialSlotCount must be between 1 and {emulationOptions.MaxSlotsCount}.");
        }

        if (string.IsNullOrWhiteSpace(options.PresetsFilePath))
        {
            throw new ArgumentException("A presets file path is required.", nameof(options));
        }

        if (string.IsNullOrWhiteSpace(options.GameProfilesFilePath))
        {
            throw new ArgumentException("A game profiles file path is required.", nameof(options));
        }

        if (string.IsNullOrWhiteSpace(options.MappingProfilesFilePath))
        {
            throw new ArgumentException("A mapping profiles file path is required.", nameof(options));
        }

        if (string.IsNullOrWhiteSpace(options.TrajectoriesFilePath))
        {
            throw new ArgumentException("A trajectories file path is required.", nameof(options));
        }

        if (string.IsNullOrWhiteSpace(options.MacrosFilePath))
        {
            throw new ArgumentException("A macros file path is required.", nameof(options));
        }

        if (options.MaxConcurrentMacros is < MacroScheduler.MinConcurrentLimit or > MacroScheduler.MaxConcurrentLimit)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                $"MaxConcurrentMacros must be between {MacroScheduler.MinConcurrentLimit} and {MacroScheduler.MaxConcurrentLimit}.");
        }

        if (gamepadFactory is null)
        {
            gamepadFactory = xinputBus is HidMaestroBus bus
                ? bus.CreateGamepadFactory()
                : throw new ArgumentNullException(
                    nameof(gamepadFactory),
                    "A gamepad factory is required unless the bus is a HidMaestroBus.");
        }

        _options = options;
        _monitor = monitor;
        _xinputBus = xinputBus;
        _maskingService = maskingService;
        _hidShimInstaller = hidShimInstaller ?? maskingService as IHidShimInstaller;
        _deviceCleanupService = deviceCleanupService;
        _processSource = processSource ?? new RunningProcessSource(loggerFactory?.CreateLogger<RunningProcessSource>());
        _timeProvider = timeProvider ?? TimeProvider.System;
        _logger = loggerFactory?.CreateLogger<BreadHost>();
        _gamepadSource = gamepadSource;
        _keyboardOutput = keyboardOutput;
        _profilePollInterval = options.GameProfilePollInterval;

        PresetManager = new PresetManager(options.PresetsFilePath, loggerFactory?.CreateLogger<PresetManager>());
        PresetManager.LoadFailed += OnPresetLoadFailed;

        GameProfiles = new GameProfileStore();

        InputStateStore = new InputStateStore();
        _mappingProfileStore = new MappingProfileStore(options.MappingProfilesFilePath);
        var mappingDocument = LoadMappingProfilesDocumentCore();
        _mappingProfiles = mappingDocument.Profiles.ToList();
        _mappingGroups = mappingDocument.MappingGroups.ToList();
        _analogConfigs = mappingDocument.AnalogConfigs.ToList();
        _deviceAssignments = new DeviceAssignmentSet(
            mappingDocument.DeviceAssignments,
            mappingDocument.DeviceGroups,
            mappingDocument.DeviceAssignmentConfigurations);
        foreach (var pair in mappingDocument.SlotProfiles)
        {
            if (_mappingProfiles.Any(profile =>
                    string.Equals(profile.ProfileId, pair.Value, StringComparison.OrdinalIgnoreCase)))
            {
                _slotMappingProfiles[pair.Key] = pair.Value;
            }
        }

        _trajectoryStore = new TrajectoryLibraryStore(options.TrajectoriesFilePath);
        var trajectoryDocument = LoadTrajectoryDocumentCore();
        _trajectories = trajectoryDocument.Trajectories.ToList();

        _macroStore = new MacroLibraryStore(options.MacrosFilePath);
        var macroDocument = LoadMacroDocumentCore();
        _macros = macroDocument.Macros.ToList();
        _macroScheduler = new MacroScheduler(options.MaxConcurrentMacros);

        _selectedSlot = mappingDocument.SelectedSlot is >= 1 and <= 4 ? mappingDocument.SelectedSlot.Value : 1;
        if (_mappingProfiles.Count == 0)
        {
            _mappingProfiles.Add(new MappingProfile(
                profileId: "default",
                name: "Default Profile",
                keyboardLayoutId: AnsiKeyboardLayout.LayoutId,
                controllerVisualLayoutId: XboxControllerLayout.LayoutId));
        }

        var activeMapping = ResolveActiveProfileLocked();
        _activeCompositionAuthored = activeMapping;
        _activeCompositionResolution = MappingCompositionResolver.Resolve(
            activeMapping,
            _mappingProfiles,
            _mappingGroups,
            _analogConfigs);
        var runtimeMapping = SelectRuntimeProfile(activeMapping, _activeCompositionResolution);
        _mappingExecutor = new MappingExecutor(runtimeMapping);
        _analogRuntime = new AnalogControlRuntime(
            runtimeMapping,
            backendId: _xinputBus is HidMaestroBus ? "hidmaestro" : null);
        _contextController = new MappingContextController(runtimeMapping);
        _contextResolution = _contextController.Cancel();
        _contextSignature = BuildContextSignature(_contextResolution);

        _inputManager = new InputManager(monitor, loggerFactory?.CreateLogger<InputManager>());
        InputManager = _inputManager;
        EmulationManager = new EmulationManager(
            new ObservableCollection<IEmulationSlot>(),
            gamepadFactory,
            InputManager,
            xinputBus,
            emulationOptions,
            loggerFactory?.CreateLogger<EmulationManager>(),
            _timeProvider);
        Splitter = new Splitter(
            InputManager,
            EmulationManager,
            loggerFactory?.CreateLogger<Splitter>(),
            options.SplitterOptions,
            _timeProvider)
        {
            SlotDeviceMatcher = IsDeviceRoutedToSlot,
            SlotDeviceKeyResolver = ResolveAssignmentKey,
            AssignedDeviceProvider = GetRoutedAssignedDevices,
        };

        IRunningProcessDetailsSource integrationProcessSource = _processSource as IRunningProcessDetailsSource
            ?? new NameOnlyProcessDetailsSource(_processSource);
        var transport = integrationTransport ?? new NamedPipeExternalInputTransport(
            options.IntegrationPipeName,
            options.IntegrationMaxConnections);
        var integrationOptions = new IntegrationBridgeOptions
        {
            PipeName = options.IntegrationPipeName,
            GrantsFilePath = options.IntegrationGrantsFilePath,
            LeaseTtlMs = options.IntegrationLeaseTtlMs,
            ApprovalTimeoutMs = options.IntegrationApprovalTimeoutMs,
            MaxStateMessagesPerSecond = options.IntegrationMaxStateMessagesPerSecond,
            StateBurst = options.IntegrationStateBurst,
            MaxConnections = options.IntegrationMaxConnections,
            TargetProcess = options.IntegrationsTargetProcess,
            SessionScopedClientIdPrefixes = options.IntegrationSessionScopedClientIdPrefixes,
            SessionScopedClientPredicate = options.IntegrationSessionScopedClientPredicate,
        };
        _integrations = new IntegrationBridgeService(
            integrationOptions,
            this,
            transport,
            integrationProcessSource,
            _timeProvider);
        _integrationsAutoStart = options.IntegrationsAutoStart;
        _integrationsTargetProcess = (options.IntegrationsTargetProcess ?? string.Empty).Trim();

        // The bridge raises Changed after releasing its own lifecycle gate. The host uses it
        // to reconcile when the bridge disables itself (transport fault) so the host flag and
        // latch never claim an enable the bridge no longer holds.
        _integrations.Changed += OnIntegrationsChanged;

        _inputManager.PropertyChanged += OnInputManagerPropertyChanged;
        _inputManager.EmergencyStop += OnEmergencyStop;
        _inputManager.InputActivity += OnInputActivity;
        _inputManager.InputDeviceChanged += OnInputDeviceChanged;
        _monitor.MouseMovement += OnMouseMovement;
        InputStateStore.StateChanged += OnInputStateChanged;
        if (_gamepadSource is not null)
        {
            _gamepadSource.SnapshotAvailable += OnGamepadSnapshot;
        }

        EmulationManager.EmulationStarted += OnEmulationStateChanged;
        EmulationManager.EmulationStopped += OnEmulationStateChanged;
        EmulationManager.Slots.CollectionChanged += OnSlotsCollectionChanged;
        if (_maskingService is not null)
        {
            _maskingService.RulesChanged += OnMaskingRulesChanged;
        }

        // Load persisted presets and create the initial slots before profiles can be applied.
        Splitter.PresetAxisSink = this;

        var succeeded = PresetManager.Load();
        if (!succeeded)
        {
            // OnPresetLoadFailed already captured the error and forwarded the event.
            _lastPresetError ??= "The presets file could not be read; built-in presets were restored.";
        }

        _preferredPreset = ResolvePresetByName(options.DefaultPresetName);
        EmulationManager.ChangeSlotsCountBy(options.InitialSlotCount);
        if (!succeeded)
        {
            // PresetManager.Load only invalidates slots passed to it; the initial slots are
            // created afterwards, so apply the legacy startup invalidation here.
            foreach (var slot in EmulationManager.Slots)
            {
                slot.InvalidateReason = SlotInvalidationReason.Presets_Parse_Failed;
            }
        }

        if (FindSlot(_selectedSlot) is null && EmulationManager.Slots.FirstOrDefault() is { } firstSlot)
        {
            _selectedSlot = firstSlot.SlotNumber;
        }

        _deviceAssignments.PruneSlots(EmulationManager.Slots.Select(slot => slot.SlotNumber));
        _deviceRoutingSnapshot = _deviceAssignments.Clone();
        Splitter.RefreshAssignedDevices();

        RefreshActiveRuntimeProfileLocked(_mappingExecutor.Profile, slot: null, forceCompositionRefresh: true);

        ReloadProfilesCore();
        RefreshActiveGameProfile();
        PublishIdleTestFrames(InputStateStore.CreateSnapshot(), _timeProvider.GetTimestamp());
    }

    /// <summary>Raised when capture, emulation, profiles, presets or masking state changes.</summary>
    public event EventHandler? StateChanged;

    /// <summary>Raised after presets were added, removed or reloaded.</summary>
    public event EventHandler? PresetsChanged;

    /// <summary>Raised after the game profile list was loaded from disk.</summary>
    public event EventHandler? ProfilesChanged;

    /// <summary>Raised when the persisted presets file could not be parsed.</summary>
    public event EventHandler<PresetLoadFailedEventArgs>? PresetLoadFailed;

    /// <summary>Raised after persisted multi-device assignments, groups or configurations change.</summary>
    public event EventHandler? DeviceAssignmentsChanged;

    /// <summary>Raised after the persisted trajectory library was saved or changed.</summary>
    public event EventHandler? TrajectoriesChanged;

    /// <summary>Raised after trajectory playback starts or stops on a stick.</summary>
    public event EventHandler<TrajectoryPlaybackChangedEventArgs>? TrajectoryPlaybackChanged;

    /// <summary>Raised after the persisted macro library was saved, deleted or imported.</summary>
    public event EventHandler? MacrosChanged;

    /// <summary>Raised after macro runs start, pause, resume or stop.</summary>
    public event EventHandler<MacroRunChangedEventArgs>? MacroRunChanged;

    /// <summary>
    /// Raised after a manual or automatic game-profile change takes effect. Diagnostics use
    /// this to build the profile-switching history; handlers run outside host locks.
    /// </summary>
    public event EventHandler<GameProfileSwitchedEventArgs>? GameProfileSwitched;

    /// <summary>Raised when macro recording starts, commits or is cancelled.</summary>
    public event EventHandler? MacroRecordingChanged;

    /// <summary>
    /// Raised for every relative mouse movement reported by the capture layer, before the
    /// emulation/device/slot filters and regardless of whether emulation is running. The
    /// desktop visual mapper subscribes to show live pointer movement while idle.
    /// </summary>
    public event EventHandler<MouseMovementObservedEventArgs>? MouseMovementObserved;

    public BreadHostOptions Options => _options;

    public PresetManager PresetManager { get; }

    public ObservableCollection<Preset> Presets => PresetManager.Presets;

    public GameProfileStore GameProfiles { get; }

    public IInputManager InputManager { get; }

    /// <summary>Physical controller input source, or null when the host was composed without one.</summary>
    public IGamepadInputSource? GamepadInputSource => _gamepadSource;

    /// <summary>Gets the normalized live physical input store (keyboard and gamepad).</summary>
    public InputStateStore InputStateStore { get; }

    /// <summary>Gets the persistence store for visual mapping profiles.</summary>
    public MappingProfileStore MappingProfileStore => _mappingProfileStore;

    /// <summary>Gets all loaded visual mapping profiles.</summary>
    public IReadOnlyList<MappingProfile> MappingProfiles
    {
        get
        {
            lock (_mappingSync)
            {
                return _mappingProfiles.ToList();
            }
        }
    }

    /// <summary>Gets clones of the reusable mapping groups available to profiles.</summary>
    public IReadOnlyList<MappingGroup> MappingGroups
    {
        get
        {
            lock (_mappingSync)
            {
                return _mappingGroups.Select(MappingCompositionResolver.CloneGroup).ToList();
            }
        }
    }

    /// <summary>Gets clones of the reusable software analogue configurations.</summary>
    public IReadOnlyList<AnalogConfigDefinition> AnalogConfigs
    {
        get
        {
            lock (_mappingSync)
            {
                return _analogConfigs.Select(MappingCompositionResolver.CloneAnalogConfig).ToList();
            }
        }
    }

    /// <summary>
    /// Gets whether the last mapping-profile load recovered from the <c>.bak</c> backup.
    /// </summary>
    public bool MappingProfilesRecoveredFromBackup => _mappingProfileStore.LastLoadRecoveredFromBackup;

    /// <summary>Gets the persistence store for the analogue trajectory library.</summary>
    public TrajectoryLibraryStore TrajectoryStore => _trajectoryStore;

    /// <summary>Gets clones of every saved trajectory in library order.</summary>
    public IReadOnlyList<AnalogTrajectoryDefinition> Trajectories
    {
        get
        {
            lock (_mappingSync)
            {
                return _trajectories.Select(trajectory => trajectory.Clone()).ToList();
            }
        }
    }

    /// <summary>Gets whether the last trajectory load recovered from the <c>.bak</c> backup.</summary>
    public bool TrajectoriesRecoveredFromBackup => _trajectoryStore.LastLoadRecoveredFromBackup;

    /// <summary>Gets the trajectories currently playing on either stick.</summary>
    public IReadOnlyList<ActiveTrajectoryState> ActiveTrajectories
    {
        get
        {
            lock (_mappingSync)
            {
                return _trajectoryPlayback.ActiveStates;
            }
        }
    }

    /// <summary>
    /// Validates and persists a trajectory (replacing an existing entry with the same id).
    /// Any active playback of the same id is stopped first.
    /// </summary>
    public bool TrySaveTrajectory(AnalogTrajectoryDefinition definition, out string error)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(definition);
        var errors = definition.Validate();
        if (errors.Count > 0)
        {
            error = string.Join(" ", errors);
            return false;
        }

        var copy = definition.Clone();
        copy.Id = copy.Id.Trim();
        copy.Name = copy.Name.Trim();
        copy.ProfileId = string.IsNullOrWhiteSpace(copy.ProfileId) ? null : copy.ProfileId.Trim();
        List<TrajectoryPlaybackEvent> playbackEvents;
        lock (_mappingSync)
        {
            var candidate = _trajectories.Select(trajectory => trajectory.Clone()).ToList();
            var index = candidate.FindIndex(existing =>
                string.Equals(existing.Id, copy.Id, StringComparison.OrdinalIgnoreCase));
            if (index >= 0)
            {
                candidate[index] = copy;
            }
            else
            {
                candidate.Add(copy);
            }

            try
            {
                _trajectoryStore.SaveDocument(new TrajectoryLibraryDocument { Trajectories = candidate });
            }
            catch (Exception exception)
            {
                _logger?.LogWarning(exception, "Saving trajectory library to {File} failed", _trajectoryStore.FilePath);
                error = $"The trajectory library could not be saved: {exception.Message}";
                return false;
            }

            _trajectories.Clear();
            _trajectories.AddRange(candidate);
            playbackEvents = CancelActiveTrajectoriesForDefinitionLocked(copy.Id, TrajectoryStopReason.Replaced);
        }

        error = string.Empty;
        TrajectoriesChanged?.Invoke(this, EventArgs.Empty);
        RaiseTrajectoryPlaybackChangedIfAny(playbackEvents);
        OnPropertyChanged(nameof(Trajectories));
        RaiseStateChanged();
        return true;
    }

    /// <summary>Deletes a saved trajectory by id. Any active playback of that id stops first.</summary>
    public bool TryDeleteTrajectory(string id, out string error)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        List<TrajectoryPlaybackEvent> playbackEvents;
        lock (_mappingSync)
        {
            var candidate = _trajectories.Where(trajectory =>
                !string.Equals(trajectory.Id, id.Trim(), StringComparison.OrdinalIgnoreCase))
                .Select(trajectory => trajectory.Clone())
                .ToList();
            if (candidate.Count == _trajectories.Count)
            {
                error = $"Trajectory '{id}' was not found.";
                return false;
            }

            try
            {
                _trajectoryStore.SaveDocument(new TrajectoryLibraryDocument { Trajectories = candidate });
            }
            catch (Exception exception)
            {
                _logger?.LogWarning(exception, "Saving trajectory library to {File} failed", _trajectoryStore.FilePath);
                error = $"The trajectory library could not be saved: {exception.Message}";
                return false;
            }

            _trajectories.Clear();
            _trajectories.AddRange(candidate);
            playbackEvents = CancelActiveTrajectoriesForDefinitionLocked(id.Trim(), TrajectoryStopReason.Cancelled);
        }

        error = string.Empty;
        TrajectoriesChanged?.Invoke(this, EventArgs.Empty);
        RaiseTrajectoryPlaybackChangedIfAny(playbackEvents);
        OnPropertyChanged(nameof(Trajectories));
        RaiseStateChanged();
        return true;
    }

    /// <summary>
    /// Starts a trajectory immediately on its stick as a manual playback (Press semantics).
    /// Emulation must already be running; the trajectory replaces any active one on that stick.
    /// </summary>
    public bool TryPlayTrajectory(AnalogTrajectoryDefinition definition, out string error)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(definition);
        var validation = definition.Validate();
        if (validation.Count > 0)
        {
            error = string.Join(" ", validation);
            return false;
        }

        List<TrajectoryPlaybackEvent> playbackEvents;
        lock (_mappingSync)
        {
            if (!EmulationManager.IsEmulationStarted)
            {
                error = "Start emulation before playing a trajectory.";
                return false;
            }

            var slot = GetSelectedSlot();
            if (slot is null)
            {
                error = "No controller slot is available for trajectory playback.";
                return false;
            }

            var timestamp = Math.Max(_timeProvider.GetTimestamp(), _lastAnalogTimestamp);
            playbackEvents = _trajectoryPlayback.Start(definition, timestamp).ToList();
            ApplyTrajectoryEventsLocked(playbackEvents, timestamp);
            PublishAnalogLocked(slot, timestamp);
        }

        error = string.Empty;
        RaiseTrajectoryPlaybackChangedIfAny(playbackEvents);
        return true;
    }

    /// <summary>
    /// Cancels active trajectory playback on one stick or both sticks. Returns whether any
    /// playback was stopped and refreshes the virtual controller output immediately.
    /// </summary>
    public bool CancelActiveTrajectory(AnalogStickId? stick = null)
    {
        ThrowIfDisposed();
        List<TrajectoryPlaybackEvent> playbackEvents;
        lock (_mappingSync)
        {
            var timestamp = Math.Max(_timeProvider.GetTimestamp(), _lastAnalogTimestamp);
            playbackEvents = _trajectoryPlayback.Cancel(stick, TrajectoryStopReason.Cancelled, timestamp).ToList();
            if (playbackEvents.Count == 0)
            {
                return false;
            }

            ApplyTrajectoryEventsLocked(playbackEvents, timestamp);
            if (EmulationManager.IsEmulationStarted && GetSelectedSlot() is { } slot)
            {
                PublishAnalogLocked(slot, timestamp);
            }
        }

        RaiseTrajectoryPlaybackChangedIfAny(playbackEvents);
        return true;
    }

    /// <summary>
    /// Gets the runtime mapping profile actually handed to the executor, context controller and
    /// analogue runtime. This is the resolved composition unless the active composition has
    /// errors, in which case runtime falls back to the authored profile.
    /// </summary>
    public MappingProfile ResolvedActiveMappingProfile
    {
        get
        {
            lock (_mappingSync)
            {
                return _mappingExecutor.Profile;
            }
        }
    }

    /// <summary>Gets the cached composition resolution for the active authored profile.</summary>
    public MappingCompositionResolution ActiveMappingComposition
    {
        get
        {
            lock (_mappingSync)
            {
                return _activeCompositionResolution;
            }
        }
    }

    /// <summary>
    /// Gets the virtual controller slot (1-4) currently selected as the editing and runtime target.
    /// </summary>
    public uint SelectedSlot
    {
        get
        {
            lock (_mappingSync)
            {
                return _selectedSlot;
            }
        }
    }

    /// <summary>
    /// Gets the visual mapping profile bound to the selected slot (or the default profile when
    /// the selected slot has no explicit assignment). Used by the mapper and runtime executor.
    /// </summary>
    public MappingProfile ActiveMappingProfile
    {
        get
        {
            lock (_mappingSync)
            {
                return ResolveActiveProfileLocked();
            }
        }
    }

    /// <summary>Gets the preset currently assigned to the selected slot, when the slot exists.</summary>
    public Preset? SelectedPreset => FindSlot(SelectedSlot)?.Preset as Preset;

    /// <summary>Returns the mapping profile assigned to a slot, falling back to the active profile.</summary>
    public MappingProfile GetMappingProfileForSlot(uint slotNumber)
    {
        lock (_mappingSync)
        {
            if (_slotMappingProfiles.TryGetValue(slotNumber, out var profileId))
            {
                var assigned = _mappingProfiles.FirstOrDefault(profile =>
                    string.Equals(profile.ProfileId, profileId, StringComparison.OrdinalIgnoreCase));
                if (assigned is not null)
                {
                    return assigned;
                }
            }

            return ResolveDefaultProfileLocked();
        }
    }

    /// <summary>Gets the explicitly assigned mapping profile id for a slot, if any.</summary>
    public string? GetAssignedMappingProfileId(uint slotNumber)
    {
        lock (_mappingSync)
        {
            return _slotMappingProfiles.TryGetValue(slotNumber, out var profileId) ? profileId : null;
        }
    }

    /// <summary>
    /// Selects the virtual controller slot that the Visual Mapper and preset editor target.
    /// While emulation is running the runtime immediately starts driving the newly selected
    /// slot and releases the previous slot's mapped outputs.
    /// </summary>
    public bool SetSelectedSlot(uint slotNumber)
    {
        ThrowIfDisposed();
        var slot = FindSlot(slotNumber);
        if (slot is null)
        {
            return false;
        }

        var changed = false;
        lock (_mappingSync)
        {
            if (_selectedSlot == slotNumber)
            {
                return true;
            }

            var previousSlot = FindSlot(_selectedSlot);
            var previousProfile = _mappingExecutor.Profile;
            if (EmulationManager.IsEmulationStarted && previousSlot is not null)
            {
                _mappingExecutor.Reset(previousSlot.Output, _keyboardOutput);
                ResetAnalogLocked(previousSlot, MacroStopReason.ScopeChanged);
            }

            _selectedSlot = slotNumber;
            RefreshActiveRuntimeProfileLocked(previousProfile, slot, forceCompositionRefresh: false);
            changed = true;
        }

        if (changed)
        {
            PersistMappingDocument();
            if (EmulationManager.IsEmulationStarted)
            {
                ApplyMappings(InputStateStore.CreateSnapshot());
            }

            // Passthrough follows the selected slot: release the previous slot and apply the
            // latest snapshot to the new one only while emulation is running. Taken after the
            // mapping lock is released so lock order stays passthrough -> mapping.
            lock (_gamepadPassthroughSync)
            {
                if (_gamepadPassthroughEnabled)
                {
                    ApplyGamepadPassthroughLocked();
                }
                else
                {
                    foreach (var passthroughSlot in _gamepadPassthroughSlots)
                    {
                        GamepadPassthrough.Release(passthroughSlot.Output);
                    }
                }
            }

            // A slot change invalidates the integration latch: release contributed state,
            // disable the bridge and require an explicit re-enable on the new slot.
            HandleIntegrationSlotChange();

            OnPropertyChanged(nameof(SelectedSlot));
            OnPropertyChanged(nameof(ActiveMappingProfile));
            OnPropertyChanged(nameof(ResolvedActiveMappingProfile));
            OnPropertyChanged(nameof(ActiveMappingComposition));
            OnPropertyChanged(nameof(ActiveMappingContext));
            OnPropertyChanged(nameof(ActiveMappingContextId));
            OnPropertyChanged(nameof(EffectiveMappings));
            OnPropertyChanged(nameof(SelectedPreset));
            RaiseStateChanged();
        }

        return true;
    }

    /// <summary>
    /// Binds a mapping profile to a slot. Assigning the selected slot's profile swaps the
    /// active runtime profile immediately.
    /// </summary>
    public bool AssignMappingProfileToSlot(uint slotNumber, string profileId)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(profileId);
        if (FindSlot(slotNumber) is null)
        {
            return false;
        }

        var changed = false;
        lock (_mappingSync)
        {
            var profile = _mappingProfiles.FirstOrDefault(candidate =>
                string.Equals(candidate.ProfileId, profileId, StringComparison.OrdinalIgnoreCase));
            if (profile is null)
            {
                return false;
            }

            if (_slotMappingProfiles.TryGetValue(slotNumber, out var currentId)
                && string.Equals(currentId, profile.ProfileId, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            _slotMappingProfiles[slotNumber] = profile.ProfileId;
            changed = true;

            if (slotNumber == _selectedSlot)
            {
                var previousProfile = _mappingExecutor.Profile;
                var selectedSlot = FindSlot(_selectedSlot);
                if (EmulationManager.IsEmulationStarted && selectedSlot is not null)
                {
                    _mappingExecutor.Reset(selectedSlot.Output, _keyboardOutput);
                    ResetAnalogLocked(selectedSlot, MacroStopReason.ScopeChanged);
                }

                RefreshActiveRuntimeProfileLocked(previousProfile, selectedSlot, forceCompositionRefresh: false);
            }
        }

        if (changed)
        {
            PersistMappingDocument();
            if (EmulationManager.IsEmulationStarted)
            {
                ApplyMappings(InputStateStore.CreateSnapshot());
            }

            OnPropertyChanged(nameof(ActiveMappingProfile));
            OnPropertyChanged(nameof(ResolvedActiveMappingProfile));
            OnPropertyChanged(nameof(ActiveMappingComposition));
            OnPropertyChanged(nameof(ActiveMappingContext));
            OnPropertyChanged(nameof(ActiveMappingContextId));
            OnPropertyChanged(nameof(EffectiveMappings));
            RaiseStateChanged();
        }

        return true;
    }

    /// <summary>Gets clones of the per-slot physical device assignments.</summary>
    public IReadOnlyList<SlotDeviceAssignment> DeviceAssignments
    {
        get
        {
            lock (_mappingSync)
            {
                return _deviceAssignments.Slots.Select(slot => slot.Clone()).ToList();
            }
        }
    }

    /// <summary>Gets clones of the saved reusable device groups.</summary>
    public IReadOnlyList<DeviceGroup> DeviceGroups
    {
        get
        {
            lock (_mappingSync)
            {
                return _deviceAssignments.Groups.Select(group => group.Clone()).ToList();
            }
        }
    }

    /// <summary>Gets clones of the saved reusable assignment configurations.</summary>
    public IReadOnlyList<DeviceAssignmentConfiguration> DeviceAssignmentConfigurations
    {
        get
        {
            lock (_mappingSync)
            {
                return _deviceAssignments.Configurations.Select(configuration => configuration.Clone()).ToList();
            }
        }
    }

    /// <summary>Gets clones of the device bindings directly assigned to one slot.</summary>
    public IReadOnlyList<DeviceAssignment> GetDeviceAssignmentsForSlot(uint slotNumber)
    {
        lock (_mappingSync)
        {
            return _deviceAssignments.GetSlotDevices(slotNumber).Select(device => device.Clone()).ToList();
        }
    }

    /// <summary>Gets a detached copy of the complete multi-device assignment model.</summary>
    public DeviceAssignmentSet CloneDeviceAssignments()
    {
        lock (_mappingSync)
        {
            return _deviceAssignments.Clone();
        }
    }

    /// <summary>Assigns a connected physical device to a slot using the explicit sharing rules.</summary>
    public DeviceAssignmentResult AssignDeviceToSlot(
        uint slotNumber,
        InputDevice device,
        bool shared = false,
        string? layerProfileId = null)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(device);
        var name = string.IsNullOrWhiteSpace(device.FriendlyName) ? device.StrongName : device.FriendlyName;
        return AssignDeviceToSlot(
            slotNumber,
            DeviceAssignmentIdentity.GetKind(device),
            DeviceAssignmentIdentity.GetDeviceKey(device),
            name,
            shared,
            layerProfileId);
    }

    /// <summary>Assigns a device by stable key to a slot using the explicit sharing rules.</summary>
    public DeviceAssignmentResult AssignDeviceToSlot(
        uint slotNumber,
        InputDeviceKind kind,
        string deviceKey,
        string deviceName,
        bool shared = false,
        string? layerProfileId = null)
    {
        ThrowIfDisposed();
        return MutateDeviceAssignments(candidate =>
        {
            var result = candidate.Assign(slotNumber, kind, deviceKey, deviceName, shared, null);
            if (!result.Success)
            {
                return result;
            }

            if (!string.IsNullOrWhiteSpace(layerProfileId))
            {
                return candidate.SetLayer(slotNumber, deviceKey.Trim(), layerProfileId);
            }

            return DeviceAssignmentResult.Ok;
        });
    }

    /// <summary>Removes one device binding from a slot.</summary>
    public DeviceAssignmentResult RemoveDeviceFromSlot(uint slotNumber, string deviceKey)
    {
        ThrowIfDisposed();
        return MutateDeviceAssignments(candidate => candidate.Remove(slotNumber, deviceKey));
    }

    /// <summary>Enables or disables one device binding without changing slot presets.</summary>
    public DeviceAssignmentResult SetDeviceAssignmentEnabled(uint slotNumber, string deviceKey, bool enabled)
    {
        ThrowIfDisposed();
        return MutateDeviceAssignments(candidate => candidate.SetEnabled(slotNumber, deviceKey, enabled));
    }

    /// <summary>Marks a binding shareable, or refuses while another slot still uses it.</summary>
    public DeviceAssignmentResult SetDeviceAssignmentShared(uint slotNumber, string deviceKey, bool shared)
    {
        ThrowIfDisposed();
        return MutateDeviceAssignments(candidate => candidate.SetShared(slotNumber, deviceKey, shared));
    }

    /// <summary>Sets or clears the device-specific mapping layer for a binding.</summary>
    public DeviceAssignmentResult SetDeviceAssignmentLayer(uint slotNumber, string deviceKey, string? mappingProfileId)
    {
        ThrowIfDisposed();
        var result = MutateDeviceAssignments(candidate => candidate.SetLayer(slotNumber, deviceKey, mappingProfileId));
        return result;
    }

    /// <summary>Adds or replaces a reusable device group.</summary>
    public DeviceAssignmentResult AddOrUpdateDeviceGroup(
        string id,
        string name,
        IEnumerable<DeviceAssignment> devices)
    {
        ThrowIfDisposed();
        return MutateDeviceAssignments(candidate => candidate.AddOrUpdateGroup(id, name, devices));
    }

    /// <summary>Removes a reusable device group by id.</summary>
    public DeviceAssignmentResult RemoveDeviceGroup(string groupId)
    {
        ThrowIfDisposed();
        return MutateDeviceAssignments(candidate => candidate.RemoveGroup(groupId));
    }

    /// <summary>Assigns every device in a saved group to a slot atomically.</summary>
    public DeviceAssignmentResult AssignDeviceGroup(string groupId, uint slotNumber)
    {
        ThrowIfDisposed();
        return MutateDeviceAssignments(candidate => candidate.AssignGroup(groupId, slotNumber));
    }

    /// <summary>Captures the current bindings of the given slots as a reusable configuration.</summary>
    public DeviceAssignmentResult SaveDeviceAssignmentConfiguration(
        string id,
        string name,
        IEnumerable<uint> slots)
    {
        ThrowIfDisposed();
        return MutateDeviceAssignments(candidate => candidate.SaveConfiguration(id, name, slots));
    }

    /// <summary>Removes a reusable assignment configuration by id.</summary>
    public DeviceAssignmentResult RemoveDeviceAssignmentConfiguration(string configurationId)
    {
        ThrowIfDisposed();
        return MutateDeviceAssignments(candidate => candidate.RemoveConfiguration(configurationId));
    }

    /// <summary>Atomically applies a saved assignment configuration after validating sharing.</summary>
    public DeviceAssignmentResult ApplyDeviceAssignmentConfiguration(string configurationId)
    {
        ThrowIfDisposed();
        return MutateDeviceAssignments(candidate => candidate.ApplyConfiguration(configurationId));
    }

    private DeviceAssignmentResult MutateDeviceAssignments(Func<DeviceAssignmentSet, DeviceAssignmentResult> mutation)
    {
        DeviceAssignmentResult result;
        lock (_mappingSync)
        {
            var candidate = _deviceAssignments.Clone();
            result = mutation(candidate);
            if (!result.Success)
            {
                return result;
            }

            var layerError = ValidateAssignmentLayersLocked(candidate);
            if (layerError is not null)
            {
                return DeviceAssignmentResult.Fail(layerError);
            }

            if (ValidateSharingCandidate(candidate) is { } sharingError)
            {
                return DeviceAssignmentResult.Fail(sharingError);
            }

            _deviceAssignments.Replace(candidate);
            _deviceRoutingSnapshot = candidate.Clone();
            ResetAllDeviceLayerExecutorsLocked();
            try
            {
                _mappingProfileStore.SaveDocument(CreateMappingDocumentLocked());
            }
            catch (Exception exception)
            {
                _logger?.LogWarning(exception, "Persisting device assignments failed");
                return DeviceAssignmentResult.Fail($"Device assignments could not be saved: {exception.Message}");
            }
        }

        // Call into the splitter outside _mappingSync: the splitter worker calls back into the
        // host axis/allocation sinks while holding its process lock, so acquiring that lock
        // here while holding _mappingSync would invert the lock order and deadlock.
        Splitter.RefreshAssignedDevices();

        if (EmulationManager.IsEmulationStarted)
        {
            ApplyMappings(InputStateStore.CreateSnapshot());
        }

        DeviceAssignmentsChanged?.Invoke(this, EventArgs.Empty);
        OnPropertyChanged(nameof(DeviceAssignments));
        OnPropertyChanged(nameof(DeviceGroups));
        OnPropertyChanged(nameof(DeviceAssignmentConfigurations));
        RaiseStateChanged();
        return result;
    }

    private string? ValidateAssignmentLayersLocked(DeviceAssignmentSet set)
    {
        foreach (var binding in set.Slots.SelectMany(slot => slot.Devices))
        {
            if (ValidateLayerProfileLocked(binding) is { } error)
            {
                return error;
            }
        }

        foreach (var group in set.Groups)
        {
            foreach (var binding in group.Devices)
            {
                if (ValidateLayerProfileLocked(binding) is { } error)
                {
                    return $"Device group '{group.Name}': {error}";
                }
            }
        }

        foreach (var configuration in set.Configurations)
        {
            foreach (var binding in configuration.Slots.SelectMany(slot => slot.Devices))
            {
                if (ValidateLayerProfileLocked(binding) is { } error)
                {
                    return $"Assignment configuration '{configuration.Name}': {error}";
                }
            }
        }

        return null;
    }

    private string? ValidateLayerProfileLocked(DeviceAssignment binding)
    {
        if (string.IsNullOrWhiteSpace(binding.MappingProfileId))
        {
            return null;
        }

        return _mappingProfiles.Any(profile =>
            string.Equals(profile.ProfileId, binding.MappingProfileId, StringComparison.OrdinalIgnoreCase))
            ? null
            : $"Device layer mapping profile '{binding.MappingProfileId}' was not found.";
    }

    private static string? ValidateSharingCandidate(DeviceAssignmentSet candidate)
    {
        foreach (var group in candidate.Slots.SelectMany(slot => slot.Devices)
                     .GroupBy(device => device.DeviceKey, StringComparer.OrdinalIgnoreCase))
        {
            if (group.Count() > 1 && group.Any(device => !device.Shared))
            {
                return $"Device '{group.First().DeviceName}' is assigned to multiple slots but is not marked shared.";
            }
        }

        return null;
    }

    private void ResetDeviceLayerExecutorsForSlotLocked(uint slotNumber)
    {
        foreach (var pair in _deviceLayerExecutors.Where(pair => pair.Key.Slot == slotNumber).ToList())
        {
            var slot = FindSlot(slotNumber);
            if (slot is not null)
            {
                pair.Value.Executor.Reset(slot.Output, _keyboardOutput, DeviceLayerContributor(pair.Key.DeviceKey));
            }

            _deviceLayerExecutors.Remove(pair.Key);
        }
    }

    private void ResetAllDeviceLayerExecutorsLocked()
    {
        foreach (var pair in _deviceLayerExecutors.ToList())
        {
            var slot = FindSlot(pair.Key.Slot);
            if (slot is not null)
            {
                pair.Value.Executor.Reset(
                    slot.Output,
                    _keyboardOutput,
                    $"{ControllerOutputService.VisualProfileContributor}:{pair.Key.DeviceKey}");
                slot.Output.ReleaseContributors(
                    $"{ControllerOutputService.VisualProfileContributor}:{pair.Key.DeviceKey}");
            }
        }

        _deviceLayerExecutors.Clear();
    }

    private bool IsDeviceRoutedToSlot(IEmulationSlot slot, InputDevice device)
    {
        var snapshot = Volatile.Read(ref _deviceRoutingSnapshot);
        var key = DeviceAssignmentIdentity.GetDeviceKey(device);
        var binding = snapshot.Find(slot.SlotNumber, key);
        if (binding is not null)
        {
            return binding.Enabled;
        }

        return (slot.Keyboard is not null && slot.Keyboard.DeviceID != 0 && slot.Keyboard.Match(device))
            || (slot.Mouse is not null && slot.Mouse.DeviceID != 0 && slot.Mouse.Match(device));
    }

    private string? ResolveAssignmentKey(IEmulationSlot slot, InputDevice device)
    {
        var snapshot = Volatile.Read(ref _deviceRoutingSnapshot);
        var binding = snapshot.Find(slot.SlotNumber, DeviceAssignmentIdentity.GetDeviceKey(device));
        return binding is { Enabled: true } ? binding.DeviceKey : null;
    }

    private IEnumerable<InputDevice> GetRoutedAssignedDevices()
    {
        var snapshot = Volatile.Read(ref _deviceRoutingSnapshot);
        if (snapshot.Slots.Count == 0)
        {
            yield break;
        }

        var enabledKeys = snapshot.Slots
            .SelectMany(slot => slot.Devices)
            .Where(device => device.Enabled)
            .Select(device => device.DeviceKey)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var keyboard in InputManager.Keyboards)
        {
            if (enabledKeys.Contains(DeviceAssignmentIdentity.GetDeviceKey(keyboard)))
            {
                yield return keyboard;
            }
        }

        foreach (var mouse in InputManager.Mice)
        {
            if (enabledKeys.Contains(DeviceAssignmentIdentity.GetDeviceKey(mouse)))
            {
                yield return mouse;
            }
        }
    }

    private sealed class DeviceLayerExecutor
    {
        public DeviceLayerExecutor(MappingProfile profile)
        {
            Executor = new MappingExecutor(profile);
            ProfileId = profile.ProfileId;
        }

        public MappingExecutor Executor { get; }
        public string ProfileId { get; set; }
    }

    private sealed record DeviceLayerApplication(
        uint SlotNumber,
        string DeviceKey,
        MappingProfile Profile,
        MappingExecutionResult Result);

    private static readonly string DeviceLayerContributorPrefix =
        ControllerOutputService.VisualProfileContributor + ":";

    private static string DeviceLayerContributor(string deviceKey) =>
        DeviceLayerContributorPrefix + deviceKey;

    private Dictionary<uint, List<DeviceLayerApplication>> ApplyDeviceLayersLocked(
        InputSnapshot snapshot,
        long timestamp)
    {
        var results = new Dictionary<uint, List<DeviceLayerApplication>>();
        var routing = Volatile.Read(ref _deviceRoutingSnapshot);
        var seen = new HashSet<(uint Slot, string DeviceKey)>();
        foreach (var slotDevice in routing.Slots)
        {
            var slot = FindSlot(slotDevice.SlotNumber);
            if (slot is null)
            {
                continue;
            }

            foreach (var binding in slotDevice.Devices)
            {
                if (!binding.Enabled || string.IsNullOrWhiteSpace(binding.MappingProfileId))
                {
                    continue;
                }

                var profile = _mappingProfiles.FirstOrDefault(candidate =>
                    string.Equals(candidate.ProfileId, binding.MappingProfileId, StringComparison.OrdinalIgnoreCase));
                if (profile is null)
                {
                    continue;
                }

                var key = (slot.SlotNumber, binding.DeviceKey);
                seen.Add(key);
                if (!_deviceLayerExecutors.TryGetValue(key, out var layer))
                {
                    layer = new DeviceLayerExecutor(profile);
                    _deviceLayerExecutors[key] = layer;
                }
                else if (!string.Equals(layer.ProfileId, profile.ProfileId, StringComparison.OrdinalIgnoreCase))
                {
                    layer.Executor.Reset(slot.Output, _keyboardOutput, DeviceLayerContributor(binding.DeviceKey));
                    layer.Executor.SetProfile(profile);
                    layer.ProfileId = profile.ProfileId;
                }

                var deviceSnapshot = FilterSnapshotForDevice(snapshot, binding);
                var result = layer.Executor.Apply(
                    deviceSnapshot,
                    slot.Output,
                    _keyboardOutput,
                    analogSink: null,
                    triggerCalibration: null,
                    fullRotationSink: null,
                    timestampTicks: timestamp,
                    contributor: DeviceLayerContributor(binding.DeviceKey));
                if (!results.TryGetValue(slot.SlotNumber, out var list))
                {
                    list = new List<DeviceLayerApplication>();
                    results[slot.SlotNumber] = list;
                }

                list.Add(new DeviceLayerApplication(
                    slot.SlotNumber,
                    binding.DeviceKey,
                    profile,
                    result));
            }
        }

        foreach (var pair in _deviceLayerExecutors.ToList())
        {
            if (seen.Contains(pair.Key))
            {
                continue;
            }

            var slot = FindSlot(pair.Key.Slot);
            if (slot is not null)
            {
                pair.Value.Executor.Reset(slot.Output, _keyboardOutput, DeviceLayerContributor(pair.Key.DeviceKey));
            }

            _deviceLayerExecutors.Remove(pair.Key);
        }

        return results;
    }

    private static InputSnapshot FilterSnapshotForDevice(InputSnapshot snapshot, DeviceAssignment binding)
    {
        var keyboard = new Dictionary<PhysicalInputId, InputValue>();
        if (binding.Kind == InputDeviceKind.Keyboard)
        {
            foreach (var pair in snapshot.KeyboardState)
            {
                if (DeviceAssignmentIdentity.MatchesStateDeviceId(binding.Kind, binding.DeviceKey, pair.Key.DeviceId))
                {
                    keyboard[pair.Key] = pair.Value;
                }
            }
        }
        else
        {
            foreach (var pair in snapshot.KeyboardState)
            {
                // Keyboard entries stay visible to a mouse layer only through their semantic
                // match; the executor filters non-matching native codes itself.
                keyboard[pair.Key] = pair.Value;
            }
        }

        var mouse = new Dictionary<PhysicalInputId, InputValue>();
        if (binding.Kind == InputDeviceKind.Mouse)
        {
            foreach (var pair in snapshot.MouseState)
            {
                if (string.Equals(pair.Key.DeviceId, binding.DeviceKey, StringComparison.OrdinalIgnoreCase))
                {
                    mouse[pair.Key] = pair.Value;
                }
            }
        }

        return new InputSnapshot(keyboard, snapshot.GamepadState, snapshot.TimestampTicks, mouse);
    }

    /// <summary>Gets the runtime executor that applies the active mapping profile.</summary>
    public MappingExecutor MappingExecutor => _mappingExecutor;

    /// <summary>Gets the latest resolved mapping context for the active profile.</summary>
    public MappingContextResolution ActiveMappingContext
    {
        get
        {
            lock (_mappingSync)
            {
                return _contextResolution;
            }
        }
    }

    /// <summary>Gets the id of the active mapping context (<c>base</c> when no layer is active).</summary>
    public string ActiveMappingContextId => ActiveMappingContext.ActiveContextId;

    /// <summary>Gets the effective mappings for the active context (base or layered).</summary>
    public IReadOnlyList<InputMapping> EffectiveMappings => ActiveMappingContext.EffectiveMappings;

    /// <summary>Gets whether the desktop window currently has focus.</summary>
    public bool IsApplicationFocused
    {
        get
        {
            lock (_mappingSync)
            {
                return _isApplicationFocused;
            }
        }
    }

    /// <summary>
    /// Updates the documented focus state. Losing focus clears toggle contexts and restores the
    /// base context immediately so no layer stays latched while the app is in the background.
    /// </summary>
    public void SetApplicationFocused(bool focused)
    {
        ThrowIfDisposed();
        bool changed;
        lock (_mappingSync)
        {
            changed = _isApplicationFocused != focused;
            _isApplicationFocused = focused;
            if (!focused)
            {
                changed |= ApplyContextResolutionLocked(_contextController.Cancel());
            }
        }

        if (changed)
        {
            if (!focused && EmulationManager.IsEmulationStarted)
            {
                ApplyMappings(InputStateStore.CreateSnapshot());
            }

            OnPropertyChanged(nameof(IsApplicationFocused));
            OnPropertyChanged(nameof(ActiveMappingContext));
            OnPropertyChanged(nameof(ActiveMappingContextId));
            OnPropertyChanged(nameof(EffectiveMappings));
        }
    }

    /// <summary>
    /// Explicitly cancels the active mapping context (clears toggles) and restores the base
    /// mappings. Releases stale outputs on the next evaluation while emulation is running.
    /// </summary>
    public void CancelMappingContext()
    {
        ThrowIfDisposed();
        bool changed;
        lock (_mappingSync)
        {
            changed = ApplyContextResolutionLocked(_contextController.Cancel());
        }

        if (changed)
        {
            if (EmulationManager.IsEmulationStarted)
            {
                ApplyMappings(InputStateStore.CreateSnapshot());
            }

            NotifyContextChanged();
        }
    }

    private bool ApplyContextResolutionLocked(MappingContextResolution resolution)
    {
        var signature = BuildContextSignature(resolution);
        if (string.Equals(signature, _contextSignature, StringComparison.Ordinal))
        {
            _contextResolution = resolution;
            return false;
        }

        _contextResolution = resolution;
        _contextSignature = signature;
        _mappingExecutor.ApplyContext(resolution);
        return true;
    }

    private static string BuildContextSignature(MappingContextResolution resolution) =>
        string.Join("|", resolution.ActiveContextIds)
        + ":"
        + string.Join(",", resolution.EffectiveMappings.Select(mapping => mapping.MappingId));

    private void NotifyContextChanged()
    {
        OnPropertyChanged(nameof(ActiveMappingContext));
        OnPropertyChanged(nameof(ActiveMappingContextId));
        OnPropertyChanged(nameof(EffectiveMappings));
        RaiseStateChanged();
    }

    /// <summary>
    /// Gets the single analogue pipeline for the mapped controller slot. It arbitrates
    /// keyboard, mouse and scripted sources, applies software calibration and publishes
    /// calibrated stick axes as one controller-output contributor.
    /// </summary>
    public AnalogControlRuntime AnalogRuntime => _analogRuntime;

    public IEmulationManager EmulationManager { get; }

    /// <summary>
    /// Controller Testing Studio store. Host publishes slot frames, update rates and bounded
    /// in-memory recordings here; replay is simulation-only and never drives a gamepad.
    /// </summary>
    public ControllerTestStudio ControllerTesting => _controllerTestStudio;

    public Splitter Splitter { get; }

    public IHidMaskingService? Masking => _maskingService;

    /// <summary>
    /// Gets the first-party hidshim helper installer when the masking service supports
    /// installation, update and rollback.
    /// </summary>
    public IHidShimInstaller? HidShimInstaller => _hidShimInstaller;

    /// <summary>
    /// Gets the device inventory/cleanup service when this host was composed with one.
    /// Ghost/offline devices may be offered for removal directly; active duplicates require
    /// explicit per-device confirmation and a backup inventory.
    /// </summary>
    public IDeviceCleanupService? DeviceCleanup => _deviceCleanupService;

    /// <summary>Alias for <see cref="DeviceCleanup"/>.</summary>
    public IDeviceCleanupService? DeviceCleanupService => _deviceCleanupService;

    public bool IsInputRunning => InputManager.IsRunning;

    public bool IsEmulationStarted => EmulationManager.IsEmulationStarted;

    /// <summary>Gets the integrations bridge owned by this host.</summary>
    public IntegrationBridgeService Integrations => _integrations;

    /// <summary>Gets whether the integrations bridge was enabled through this host.</summary>
    public bool IsIntegrationBridgeEnabled
    {
        get
        {
            lock (_integrationSync)
            {
                return _integrationBridgeEnabled;
            }
        }
    }

    /// <summary>Gets the emulation slot latched for integrations, if the bridge is enabled.</summary>
    public int? IntegrationLatchedSlot
    {
        get
        {
            lock (_integrationSync)
            {
                return _integrationLatchedSlot is uint slot ? (int)slot : null;
            }
        }
    }

    /// <summary>
    /// Enables or disables the integrations bridge. Enabling latches the currently selected
    /// slot and requires running emulation; disabling releases every contributed state.
    /// </summary>
    public async Task<bool> SetIntegrationBridgeEnabledAsync(
        bool enabled,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (enabled)
        {
            return await TryEnableIntegrationBridgeAsync(cancellationToken).ConfigureAwait(false);
        }

        await DisableIntegrationBridgeAsync().ConfigureAwait(false);
        return true;
    }

    /// <summary>Updates the target-process gate filter live; an empty value keeps the gate open.</summary>
    public void SetIntegrationsTargetProcess(string? targetProcess)
    {
        ThrowIfDisposed();
        var normalized = (targetProcess ?? string.Empty).Trim();
        lock (_integrationSync)
        {
            _integrationsTargetProcess = normalized;
        }

        _integrations.SetTargetProcess(normalized);
    }

    /// <summary>
    /// Enables or disables automatic bridge enablement when emulation starts. Takes effect on
    /// the next emulation start; an already running emulation is not started or stopped.
    /// </summary>
    public void SetIntegrationsAutoStart(bool enabled)
    {
        ThrowIfDisposed();
        lock (_integrationSync)
        {
            _integrationsAutoStart = enabled;
        }
    }

    /// <summary>Lets the bridge re-read host state after emulation, translation or slot changes.</summary>
    public void NotifyHostStateChanged() => _integrations.NotifyHostStateChanged();

    /// <inheritdoc />
    public IntegrationApplyResult ApplyContributorState(
        string clientId,
        IReadOnlyCollection<string> grantedCapabilities,
        IReadOnlyDictionary<string, double> controls)
    {
        if (string.IsNullOrEmpty(clientId))
        {
            return IntegrationApplyResult.Fail(ErrorCodes.InvalidState, "a client identifier is required.");
        }

        try
        {
            lock (_integrationSync)
            {
                if (!_integrationBridgeEnabled || !_integrations.IsEnabled)
                {
                    return IntegrationApplyResult.Fail(
                        ErrorCodes.BridgeDisabled,
                        "integrations bridge is disabled.");
                }

                if (_translationPaused)
                {
                    return IntegrationApplyResult.Fail(
                        ErrorCodes.InvalidState,
                        "translation is paused.");
                }

                if (!EmulationManager.IsEmulationStarted)
                {
                    return IntegrationApplyResult.Fail(
                        ErrorCodes.SlotUnavailable,
                        "emulation is not running.");
                }

                if (_integrationLatchedSlot is not uint latched)
                {
                    return IntegrationApplyResult.Fail(
                        ErrorCodes.SlotUnavailable,
                        "no emulation slot is latched for integrations.");
                }

                IEmulationSlot? slot;
                uint selected;
                lock (_mappingSync)
                {
                    selected = _selectedSlot;
                    slot = FindSlot(latched);
                }

                if (slot is null)
                {
                    return IntegrationApplyResult.Fail(
                        ErrorCodes.SlotUnavailable,
                        "the latched emulation slot is unavailable.");
                }

                if (selected != latched)
                {
                    return IntegrationApplyResult.Fail(
                        ErrorCodes.SlotUnavailable,
                        "the latched emulation slot is not selected.");
                }

                var capabilities = grantedCapabilities ?? Array.Empty<string>();
                var values = controls ?? new Dictionary<string, double>();
                if (capabilities.Contains(Capabilities.PadFull))
                {
                    return ApplyFullPadLocked(clientId, latched, slot, values);
                }

                if (capabilities.Contains(Capabilities.PadAnalogRight))
                {
                    return ApplyAnalogRightLocked(clientId, latched, values);
                }

                return IntegrationApplyResult.Fail(
                    ErrorCodes.CapabilityRequired,
                    "the client holds no control write capability.");
            }
        }
        catch (Exception exception)
        {
            _logger?.LogDebug(exception, "Applying integration contributor state failed");
            return IntegrationApplyResult.Fail(ErrorCodes.InternalError, "host apply failed: " + exception.Message);
        }
    }

    /// <inheritdoc />
    public bool ReleaseContributorState(string clientId)
    {
        if (string.IsNullOrEmpty(clientId))
        {
            return false;
        }

        try
        {
            lock (_integrationSync)
            {
                return ReleaseClientStateLocked(clientId, publishAnalog: true);
            }
        }
        catch (Exception exception)
        {
            _logger?.LogDebug(exception, "Releasing integration contributor state failed");
            return false;
        }
    }

    /// <inheritdoc />
    public IntegrationStateSnapshot GetIntegrationStateSnapshot()
    {
        lock (_integrationSync)
        {
            uint selected;
            int slotCount;
            lock (_mappingSync)
            {
                selected = _selectedSlot;
                slotCount = EmulationManager.Slots.Count;
            }

            return new IntegrationStateSnapshot(
                BridgeEnabled: _integrationBridgeEnabled,
                EmulationRunning: EmulationManager.IsEmulationStarted,
                TranslationPaused: _translationPaused,
                LatchedSlot: _integrationLatchedSlot is uint latched ? (int)latched : null,
                SelectedSlot: (int)selected,
                SlotCount: slotCount,
                // Read straight from the bridge's gate field (no bridge lock, no GetStatus, so
                // this cannot recurse back into this snapshot from the bridge).
                TargetProcessGateOpen: _integrations.IsTargetProcessGateOpen);
        }
    }

    /// <summary>Gets whether a connected physical gamepad is passed through to the selected virtual
    /// controller slot while emulation runs.
    /// </summary>
    public bool IsGamepadPassthroughEnabled
    {
        get
        {
            lock (_gamepadPassthroughSync)
            {
                return _gamepadPassthroughEnabled;
            }
        }
    }

    /// <summary>
    /// Enables or disables physical gamepad passthrough. Disabling immediately releases the
    /// passthrough contribution from every slot so no control stays held.
    /// </summary>
    public void SetGamepadPassthrough(bool enabled)
    {
        ThrowIfDisposed();
        lock (_gamepadPassthroughSync)
        {
            if (_gamepadPassthroughEnabled == enabled)
            {
                return;
            }

            _gamepadPassthroughEnabled = enabled;
            if (enabled)
            {
                ApplyGamepadPassthroughLocked();
            }
            else
            {
                foreach (var slot in _gamepadPassthroughSlots)
                {
                    GamepadPassthrough.Release(slot.Output);
                }
            }
        }

        OnPropertyChanged(nameof(IsGamepadPassthroughEnabled));
    }

    /// <summary>
    /// Refreshes the immutable slot array used by the passthrough path. Caller must hold
    /// <see cref="_gamepadPassthroughSync"/>. Slots removed by the change are released so a
    /// replaced/removed slot cannot keep a held passthrough control on a shared gamepad.
    /// </summary>
    private void RefreshGamepadPassthroughSlotsLocked()
    {
        var previous = _gamepadPassthroughSlots;
        var current = EmulationManager.Slots.ToArray();
        _gamepadPassthroughSlots = current;
        foreach (var slot in previous)
        {
            if (Array.IndexOf(current, slot) < 0)
            {
                GamepadPassthrough.Release(slot.Output);
            }
        }
    }

    private static IEmulationSlot? GetSelectedPassthroughSlotLocked(
        IReadOnlyList<IEmulationSlot> slots,
        uint selectedSlotNumber)
    {
        if (slots.Count == 0)
        {
            return null;
        }

        for (var i = 0; i < slots.Count; i++)
        {
            if (slots[i].SlotNumber == selectedSlotNumber)
            {
                return slots[i];
            }
        }

        return slots[0];
    }

    private void ApplyGamepadPassthroughLocked()
    {
        // Caller holds _gamepadPassthroughSync. Only the stable slot array is enumerated so a
        // concurrent slot collection mutation on the UI thread cannot invalidate iteration.
        const int maxSlotRetries = 4;
        for (var attempt = 0; ; attempt++)
        {
            var slots = _gamepadPassthroughSlots;
            var selectedSlot = GetSelectedPassthroughSlotLocked(slots, SelectedSlot);
            if (selectedSlot is null)
            {
                return;
            }

            foreach (var slot in slots)
            {
                if (!ReferenceEquals(slot, selectedSlot))
                {
                    GamepadPassthrough.Release(slot.Output);
                }
            }

            var snapshot = _lastGamepadSnapshot;
            if (!EmulationManager.IsEmulationStarted || snapshot is null || !snapshot.IsConnected)
            {
                GamepadPassthrough.Release(selectedSlot.Output);
                return;
            }

            GamepadPassthrough.Apply(selectedSlot.Output, snapshot.Readings);

            if (Array.IndexOf(_gamepadPassthroughSlots, selectedSlot) >= 0)
            {
                return;
            }

            // The selected slot was replaced while its frame was applied (for example a slot
            // reset racing the XInput poll thread). Clear the stale output and reapply to the
            // new slot, bounded so repeated replacement cannot spin.
            GamepadPassthrough.Release(selectedSlot.Output);
            if (attempt >= maxSlotRetries)
            {
                return;
            }
        }
    }

    /// <summary>
    /// Gets whether the virtual-controller driver is ready. Buses without a separate driver
    /// (such as test doubles) are reported as ready.
    /// </summary>
    public bool IsVirtualControllerDriverInstalled =>
        _xinputBus is not IVirtualControllerDriver driver || driver.IsDriverInstalled;

    /// <summary>
    /// Installs the virtual-controller driver when the bus exposes one. This requires the
    /// calling process to be elevated.
    /// </summary>
    public void InstallVirtualControllerDriver()
    {
        ThrowIfDisposed();
        if (_xinputBus is IVirtualControllerDriver driver)
        {
            driver.InstallDriver();
        }
    }

    /// <summary>
    /// Re-reads the virtual-controller driver state after an external installer ran.
    /// </summary>
    public void RefreshVirtualControllerDriverState()
    {
        ThrowIfDisposed();
        if (!EmulationManager.IsEmulationStarted && _xinputBus is IVirtualControllerDriver driver)
        {
            driver.RefreshDriverState();
        }
    }

    public GameProfile? ActiveGameProfile
    {
        get
        {
            lock (_sync)
            {
                return _activeGameProfile;
            }
        }
    }

    public string? LastPresetError
    {
        get
        {
            lock (_sync)
            {
                return _lastPresetError;
            }
        }
    }

    public string? LastProfileError
    {
        get
        {
            lock (_sync)
            {
                return _lastProfileError;
            }
        }
    }

    public string? LastError => LastPresetError ?? LastProfileError;

    /// <summary>
    /// Creates a host composed with the real Windows implementations: Raw Input capture,
    /// HIDMaestro virtual controllers, hidshim-style masking (optional) and system services.
    /// </summary>
    public static BreadHost CreateDefault(
        BreadHostOptions? options = null,
        ILoggerFactory? loggerFactory = null)
    {
        options ??= new BreadHostOptions();
        var bus = new HidMaestroBus(loggerFactory?.CreateLogger<HidMaestroBus>());
        try
        {
            var monitor = new RawInputMonitor(loggerFactory?.CreateLogger<RawInputMonitor>());
            HidShimMaskingService? masking = options.EnableHidMasking
                ? new HidShimMaskingService(
                    options.HidShimOptions,
                    loggerFactory?.CreateLogger<HidShimMaskingService>())
                : null;
            var gamepadSource = new XInputGamepadSource(loggerFactory?.CreateLogger<XInputGamepadSource>());
            var keyboardOutput = new WindowsKeyboardOutput(loggerFactory?.CreateLogger<WindowsKeyboardOutput>());
            var deviceCleanup = new WindowsDeviceCleanupService(
                logger: loggerFactory?.CreateLogger<WindowsDeviceCleanupService>());
            return new BreadHost(
                options,
                monitor,
                bus,
                bus.CreateGamepadFactory(),
                masking,
                loggerFactory: loggerFactory,
                gamepadSource: gamepadSource,
                keyboardOutput: keyboardOutput,
                hidShimInstaller: masking,
                deviceCleanupService: deviceCleanup);
        }
        catch
        {
            bus.Dispose();
            throw;
        }
    }

    /// <summary>Starts input capture (if needed), device auto-assignment, profile polling and matching.</summary>
    public void Start()
    {
        ThrowIfDisposed();

        if (!InputManager.IsRunning)
        {
            InputManager.Start();
            AutoAssignDevices();
        }

        _gamepadSource?.Start();
        EnsureProfileTimer();
        RefreshActiveGameProfile();
        OnPropertyChanged(nameof(IsInputRunning));
        RaiseStateChanged();
    }

    /// <summary>Stops emulation and input capture.</summary>
    public void Stop()
    {
        ThrowIfDisposed();

        if (EmulationManager.IsEmulationStarted)
        {
            EmulationManager.Stop();
        }

        DisposeProfileTimer();
        _gamepadSource?.Stop();
        if (InputManager.IsRunning)
        {
            InputManager.Stop();
        }

        OnPropertyChanged(nameof(IsInputRunning));
        RaiseStateChanged();
    }

    /// <summary>
    /// Starts emulation. Capture is started automatically when it is not running yet.
    /// </summary>
    public void StartEmulation(bool forced = false)
    {
        ThrowIfDisposed();
        if (!InputManager.IsRunning)
        {
            Start();
        }

        EmulationManager.Start(forced);
    }

    /// <summary>Stops emulation while leaving input capture and profile watching running.</summary>
    public void StopEmulation()
    {
        ThrowIfDisposed();
        if (EmulationManager.IsEmulationStarted)
        {
            EmulationManager.Stop();
        }

        if (_translationPaused)
        {
            // Stopping emulation releases the pause so the next start begins translating
            // immediately instead of resuming into a stale paused state.
            _translationPaused = false;
            Splitter.SetTranslationPaused(false);
            OnPropertyChanged(nameof(IsTranslationPaused));
            RaiseStateChanged();
        }
    }

    /// <summary>Gets whether preset/visual translation is paused while capture keeps running.</summary>
    public bool IsTranslationPaused => _translationPaused;

    /// <summary>Gets whether automatic game-profile polling and switching is enabled.</summary>
    public bool AutomaticProfileSwitchingEnabled => _automaticProfileSwitchingEnabled;

    /// <summary>Gets the live profile poll interval in seconds.</summary>
    public int GameProfilePollIntervalSeconds => Math.Max(1, (int)Math.Round(_profilePollInterval.TotalSeconds));

    /// <summary>Gets whether the host has temporarily suspended masking rules via <see cref="ToggleMasking"/>.</summary>
    public bool IsMaskingSuspended => _suspendedMaskingRules is not null;

    /// <summary>
    /// Pauses or resumes translation. Pausing releases preset, device-layer, visual-profile,
    /// analogue and macro outputs and cancels running macros so nothing stays held; resuming
    /// re-evaluates the current input snapshot without replaying input from the pause.
    /// </summary>
    public void SetTranslationPaused(bool paused)
    {
        ThrowIfDisposed();
        if (_translationPaused == paused)
        {
            return;
        }

        if (paused)
        {
            CancelActiveMacro(null);
            CancelAnalogAndCenter();
        }

        _translationPaused = paused;
        Splitter.SetTranslationPaused(paused);

        if (paused)
        {
            lock (_mappingSync)
            {
                var slot = GetSelectedSlot();
                if (slot is not null)
                {
                    _mappingExecutor.Reset(slot.Output, _keyboardOutput);
                    foreach (var pair in _deviceLayerExecutors)
                    {
                        if (pair.Key.Slot == slot.SlotNumber)
                        {
                            pair.Value.Executor.Reset(
                                slot.Output,
                                _keyboardOutput,
                                DeviceLayerContributor(pair.Key.DeviceKey));
                        }
                    }
                }
            }

            PublishIdleTestFrames(InputStateStore.CreateSnapshot(), _timeProvider.GetTimestamp());
        }
        else
        {
            ApplyMappings(InputStateStore.CreateSnapshot());
        }

        // Pausing releases contributed integration state but keeps the latch and the bridge
        // enabled; the bridge re-evaluates pause/emulation from the snapshot.
        if (paused)
        {
            lock (_integrationSync)
            {
                ReleaseAllIntegrationStateLocked(publishAnalog: false);
            }
        }

        _integrations.NotifyHostStateChanged();
        _logger?.LogInformation("Input translation {State}", paused ? "paused" : "resumed");
        OnPropertyChanged(nameof(IsTranslationPaused));
        RaiseStateChanged();
    }

    /// <summary>
    /// Applies the raw mouse-movement dead zone live when the composed monitor supports it.
    /// Returns false for monitors that cannot change the dead zone at runtime.
    /// </summary>
    public bool SetMouseMoveDeadZone(int deadZone)
    {
        ThrowIfDisposed();
        if (deadZone is < 0 or > 12)
        {
            throw new ArgumentOutOfRangeException(nameof(deadZone), "Mouse move dead zone must be between 0 and 12.");
        }

        if (_monitor is IMouseMoveDeadZoneConfigurable configurable)
        {
            configurable.MouseMoveDeadZone = deadZone;
            OnPropertyChanged(nameof(MouseMoveDeadZone));
            return true;
        }

        return false;
    }

    /// <summary>Gets the live raw mouse-movement dead zone, or null when unsupported by the monitor.</summary>
    public int? MouseMoveDeadZone =>
        _monitor is IMouseMoveDeadZoneConfigurable configurable ? configurable.MouseMoveDeadZone : null;

    /// <summary>
    /// Enables or disables automatic game-profile switching. Disabling restores base presets
    /// and clears the active game profile; enabling restarts polling when capture is running.
    /// </summary>
    public void SetAutomaticProfileSwitching(bool enabled)
    {
        ThrowIfDisposed();
        if (_automaticProfileSwitchingEnabled == enabled)
        {
            return;
        }

        _automaticProfileSwitchingEnabled = enabled;
        if (!enabled)
        {
            DisposeProfileTimer();
            ApplyGameProfile(null);
        }
        else if (InputManager.IsRunning)
        {
            EnsureProfileTimer();
            RefreshActiveGameProfile();
        }

        OnPropertyChanged(nameof(AutomaticProfileSwitchingEnabled));
        RaiseStateChanged();
    }

    /// <summary>Changes the live game-profile poll interval (1-60 seconds).</summary>
    public void SetGameProfilePollIntervalSeconds(int seconds)
    {
        ThrowIfDisposed();
        if (seconds is < 1 or > 60)
        {
            throw new ArgumentOutOfRangeException(nameof(seconds), "Profile poll interval must be between 1 and 60 seconds.");
        }

        _profilePollInterval = TimeSpan.FromSeconds(seconds);
        if (InputManager.IsRunning && _automaticProfileSwitchingEnabled)
        {
            DisposeProfileTimer();
            EnsureProfileTimer();
        }

        OnPropertyChanged(nameof(GameProfilePollIntervalSeconds));
    }

    /// <summary>
    /// Emergency stop: cancels every active macro and stops emulation, which releases all
    /// virtual controls. Capture and profile watching stay active.
    /// </summary>
    public bool EmergencyStop()
    {
        ThrowIfDisposed();
        var wasEmulating = EmulationManager.IsEmulationStarted;
        CancelActiveMacro(null);
        StopEmulation();
        _logger?.LogWarning("Emergency stop executed; emulation stopped and virtual controls released");
        RaiseStateChanged();
        return wasEmulating;
    }

    /// <summary>
    /// Selects the next/previous preset from the preset list for the selected slot.
    /// </summary>
    public bool SelectAdjacentPreset(int delta)
    {
        ThrowIfDisposed();
        if (delta == 0)
        {
            return false;
        }

        var slot = FindSlot(_selectedSlot);
        if (slot is null || Presets.Count == 0)
        {
            return false;
        }

        var current = slot.Preset as Preset ?? _preferredPreset ?? Presets[0];
        var index = -1;
        for (var i = 0; i < Presets.Count; i++)
        {
            if (ReferenceEquals(Presets[i], current)
                || string.Equals(Presets[i].Name, current.Name, StringComparison.Ordinal))
            {
                index = i;
                break;
            }
        }

        var next = index < 0
            ? (delta > 0 ? 0 : Presets.Count - 1)
            : ((index + delta) % Presets.Count + Presets.Count) % Presets.Count;
        var selected = SelectPresetForSlot(slot.SlotNumber, Presets[next]);
        if (selected)
        {
            _logger?.LogInformation("Preset switched to {Preset} for slot {Slot}", Presets[next].Name, slot.SlotNumber);
        }

        return selected;
    }

    /// <summary>Selects the next/previous configured controller slot, wrapping at the ends.</summary>
    public bool SelectAdjacentSlot(int delta)
    {
        ThrowIfDisposed();
        var slotNumbers = EmulationManager.Slots.Select(slot => slot.SlotNumber).OrderBy(number => number).ToList();
        if (delta == 0 || slotNumbers.Count == 0)
        {
            return false;
        }

        var index = slotNumbers.IndexOf(_selectedSlot);
        if (index < 0)
        {
            return SetSelectedSlot(slotNumbers[0]);
        }

        var next = ((index + delta) % slotNumbers.Count + slotNumbers.Count) % slotNumbers.Count;
        return SetSelectedSlot(slotNumbers[next]);
    }

    /// <summary>
    /// Temporarily suspends active masking rules, or re-applies the suspended rules. Returns
    /// false when masking is unavailable, has no rules to suspend, or re-apply failed.
    /// </summary>
    public bool ToggleMasking()
    {
        ThrowIfDisposed();
        if (_maskingService is null)
        {
            return false;
        }

        if (_suspendedMaskingRules is null)
        {
            var rules = _maskingService.Rules.ToList();
            if (rules.Count == 0)
            {
                return false;
            }

            _suspendedMaskingRules = rules;
            _maskingService.Clear();
            _logger?.LogInformation("Masking suspended via toggle ({Count} rule(s))", rules.Count);
        }
        else
        {
            var rules = _suspendedMaskingRules;
            _maskingService.SetRules(rules);
            var result = _maskingService.Apply();
            if (!result.Applied)
            {
                _logger?.LogWarning("Re-applying masking failed: {Message}", result.Message);
                return false;
            }

            _suspendedMaskingRules = null;
            _logger?.LogInformation("Masking re-applied via toggle ({Count} rule(s))", rules.Count);
        }

        OnPropertyChanged(nameof(IsMaskingSuspended));
        RaiseStateChanged();
        return true;
    }

    /// <summary>Adds a slot when emulation is stopped and fewer than the maximum are configured.</summary>
    public bool AddSlot()
    {
        ThrowIfDisposed();
        ThrowIfEmulationStarted("add slots");
        if (EmulationManager.Slots.Count >= _options.EmulationManagerOptions.MaxSlotsCount)
        {
            return false;
        }

        EmulationManager.ChangeSlotsCountBy(1);
        RaiseStateChanged();
        return true;
    }

    /// <summary>Removes the last slot when emulation is stopped; at least one slot is kept.</summary>
    public bool RemoveSlot()
    {
        ThrowIfDisposed();
        ThrowIfEmulationStarted("remove slots");
        if (EmulationManager.Slots.Count <= 1)
        {
            return false;
        }

        var removedNumber = EmulationManager.Slots[^1].SlotNumber;
        EmulationManager.ChangeSlotsCountBy(-1);
        lock (_sync)
        {
            _basePresets.Remove(removedNumber);
        }

        lock (_mappingSync)
        {
            _slotMappingProfiles.Remove(removedNumber);
            _deviceAssignments.PruneSlots(EmulationManager.Slots.Select(slot => slot.SlotNumber));
            _deviceRoutingSnapshot = _deviceAssignments.Clone();
            ResetAllDeviceLayerExecutorsLocked();
            if (FindSlot(_selectedSlot) is null && EmulationManager.Slots.FirstOrDefault() is { } fallback)
            {
                var previousProfile = _mappingExecutor.Profile;
                _selectedSlot = fallback.SlotNumber;
                RefreshActiveRuntimeProfileLocked(previousProfile, fallback, forceCompositionRefresh: false);
                PersistMappingDocument();
                OnPropertyChanged(nameof(SelectedSlot));
                OnPropertyChanged(nameof(ActiveMappingProfile));
                OnPropertyChanged(nameof(ResolvedActiveMappingProfile));
                OnPropertyChanged(nameof(ActiveMappingComposition));
                OnPropertyChanged(nameof(SelectedPreset));
            }
        }

        Splitter.RefreshAssignedDevices();
        RaiseStateChanged();
        return true;
    }

    /// <summary>
    /// Selects the preset for one slot. While a game profile overrides the preset, the
    /// selection becomes the base preset restored when the profile ends.
    /// </summary>
    public bool SelectPresetForSlot(uint slotNumber, Preset preset)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(preset);

        var selectedChanged = false;
        var selectedSlotNumber = SelectedSlot;
        lock (_sync)
        {
            var slot = FindSlot(slotNumber);
            if (slot is null)
            {
                return false;
            }

            _basePresets[slotNumber] = preset;
            _preferredPreset = preset;
            if (ResolveSlotProfilePresetLocked(slotNumber) is null)
            {
                slot.Preset = preset;
                selectedChanged = slotNumber == selectedSlotNumber;
            }
        }

        if (EmulationManager.IsEmulationStarted)
        {
            CancelAnalogAndCenter();
        }

        if (selectedChanged)
        {
            OnPropertyChanged(nameof(SelectedPreset));
        }

        RaiseStateChanged();
        return true;
    }

    /// <summary>Selects the preset for every slot and for slots added later.</summary>
    public bool SelectPresetForAllSlots(Preset preset)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(preset);

        lock (_sync)
        {
            _preferredPreset = preset;
            foreach (var slot in EmulationManager.Slots)
            {
                _basePresets[slot.SlotNumber] = preset;
                if (ResolveSlotProfilePresetLocked(slot.SlotNumber) is null)
                {
                    slot.Preset = preset;
                }
            }
        }

        if (EmulationManager.IsEmulationStarted)
        {
            CancelAnalogAndCenter();
        }

        OnPropertyChanged(nameof(SelectedPreset));
        RaiseStateChanged();
        return true;
    }

    /// <summary>Assigns the keyboard and mouse of a slot; only allowed while emulation is stopped.</summary>
    public bool SelectDevicesForSlot(uint slotNumber, Keyboard keyboard, Mouse mouse)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(keyboard);
        ArgumentNullException.ThrowIfNull(mouse);
        ThrowIfEmulationStarted("change input devices");

        var slot = FindSlot(slotNumber);
        if (slot is null)
        {
            return false;
        }

        slot.Keyboard = keyboard;
        slot.Mouse = mouse;
        RefreshInputInvalidation(slot);
        RaiseStateChanged();
        return true;
    }

    /// <summary>Recreates a slot through the emulation manager (allowed only while stopped).</summary>
    public bool ResetSlot(uint slotNumber)
    {
        ThrowIfDisposed();
        ThrowIfEmulationStarted("reset slots");

        if (FindSlot(slotNumber) is not EmulationSlot slot)
        {
            return false;
        }

        slot.RequestReset();
        RaiseStateChanged();
        return true;
    }

    /// <summary>Assigns free connected keyboards/mice to slots that have no device selected yet.</summary>
    public void AutoAssignDevices()
    {
        ThrowIfDisposed();
        var changed = false;
        foreach (var slot in EmulationManager.Slots)
        {
            if (slot.Keyboard.DeviceID == 0)
            {
                var keyboard = InputManager.Keyboards.FirstOrDefault(candidate =>
                    candidate.DeviceID != 0 && !IsAssigned(candidate, slot));
                if (keyboard is not null)
                {
                    slot.Keyboard = keyboard;
                    changed = true;
                }
            }

            if (slot.Mouse.DeviceID == 0)
            {
                var mouse = InputManager.Mice.FirstOrDefault(candidate =>
                    candidate.DeviceID != 0 && !IsAssigned(candidate, slot));
                if (mouse is not null)
                {
                    slot.Mouse = mouse;
                    changed = true;
                }
            }

            RefreshInputInvalidation(slot);
        }

        if (changed)
        {
            RaiseStateChanged();
        }
    }

    /// <summary>
    /// Reloads the presets file. On a malformed file the slots are invalidated with
    /// <see cref="SlotInvalidationReason.Presets_Parse_Failed"/> (legacy behavior) and
    /// built-in presets remain active; use <see cref="ResetSlot"/> after fixing the file.
    /// </summary>
    public bool ReloadPresets()
    {
        ThrowIfDisposed();

        bool succeeded;
        lock (_sync)
        {
            succeeded = PresetManager.Load(EmulationManager.Slots);
            if (succeeded)
            {
                _lastPresetError = null;
            }
            else
            {
                _lastPresetError ??= "The presets file could not be read; built-in presets were restored.";
            }

            _preferredPreset = ResolvePresetByName(_preferredPreset?.Name ?? _options.DefaultPresetName);

            if (_activeGameProfile is not null && _slotGameProfiles.Count == 0)
            {
                try
                {
                    _activeProfilePreset = ResolveProfilePreset(_activeGameProfile);
                }
                catch (Exception exception)
                {
                    _activeProfilePreset = null;
                    _lastProfileError = $"Game profile '{_activeGameProfile.Name}' could not be applied: {exception.Message}";
                    _logger?.LogWarning(exception, "Game profile {Profile} could not be re-resolved after reloading presets", _activeGameProfile.Name);
                }
            }

            foreach (var pair in _slotGameProfiles.ToList())
            {
                if (FindSlot(pair.Key) is null)
                {
                    _slotGameProfiles.Remove(pair.Key);
                    _slotProfilePresets.Remove(pair.Key);
                    continue;
                }

                try
                {
                    if (ResolveProfilePreset(pair.Value) is { } resolved)
                    {
                        _slotProfilePresets[pair.Key] = resolved;
                    }
                    else
                    {
                        _slotProfilePresets.Remove(pair.Key);
                    }
                }
                catch (Exception exception)
                {
                    _slotProfilePresets.Remove(pair.Key);
                    _lastProfileError = $"Game profile '{pair.Value.Name}' could not be applied: {exception.Message}";
                    _logger?.LogWarning(exception, "Game profile {Profile} could not be re-resolved after reloading presets", pair.Value.Name);
                }
            }

            foreach (var slot in EmulationManager.Slots)
            {
                if (_basePresets.TryGetValue(slot.SlotNumber, out var previous))
                {
                    _basePresets[slot.SlotNumber] = ResolvePresetByName(previous.Name);
                }
            }

            ApplyPresetsLocked();
        }

        PresetsChanged?.Invoke(this, EventArgs.Empty);
        OnPropertyChanged(nameof(LastPresetError));
        OnPropertyChanged(nameof(LastProfileError));
        OnPropertyChanged(nameof(LastError));
        RaiseStateChanged();
        return succeeded;
    }

    /// <summary>Persists the current presets to <see cref="BreadHostOptions.PresetsFilePath"/>.</summary>
    public void SavePresets()
    {
        ThrowIfDisposed();
        EnsureDirectoryFor(PresetManager.PresetsFilePath);
        PresetManager.Save();
    }

    /// <summary>Reloads game profiles from disk and re-evaluates the active profile.</summary>
    public void ReloadProfiles()
    {
        ThrowIfDisposed();
        ReloadProfilesCore();
        ProfilesChanged?.Invoke(this, EventArgs.Empty);
        RefreshActiveGameProfile();
        OnPropertyChanged(nameof(LastProfileError));
        OnPropertyChanged(nameof(LastError));
        RaiseStateChanged();
    }

    /// <summary>Persists the current game profiles using the format implied by the file extension.</summary>
    public void SaveProfiles()
    {
        ThrowIfDisposed();
        EnsureDirectoryFor(_options.GameProfilesFilePath);
        GameProfiles.Save(_options.GameProfilesFilePath);
    }

    /// <summary>
    /// Validates and persists a visual mapping profile to the mapping profiles JSON file,
    /// adding or replacing the profile with the same id.
    /// </summary>
    public void SaveMappingProfile(MappingProfile profile)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(profile);

        var errors = profile.Validate();
        if (errors.Count > 0)
        {
            throw new InvalidOperationException($"Mapping profile is invalid: {string.Join("; ", errors)}");
        }

        var profileSwapped = false;
        var activeProfileChanged = false;
        lock (_mappingSync)
        {
            var authoredBefore = ResolveActiveProfileLocked();
            var touchesActiveProfile = string.Equals(
                authoredBefore.ProfileId,
                profile.ProfileId,
                StringComparison.OrdinalIgnoreCase);
            var index = _mappingProfiles.FindIndex(existing =>
                string.Equals(existing.ProfileId, profile.ProfileId, StringComparison.OrdinalIgnoreCase));
            if (index >= 0)
            {
                _mappingProfiles[index] = profile;
            }
            else
            {
                _mappingProfiles.Add(profile);
            }

            profileSwapped = CommitMappingCompositionLocked(forceCompositionRefresh: touchesActiveProfile);
            activeProfileChanged = !ReferenceEquals(authoredBefore, ResolveActiveProfileLocked());
        }

        if (profileSwapped && EmulationManager.IsEmulationStarted)
        {
            ApplyMappings(InputStateStore.CreateSnapshot());
        }

        NotifyCompositionChanged(activeProfileChanged);
    }

    /// <summary>
    /// Resolves a profile (the active authored profile by default) against the current
    /// libraries and parent chain without mutating persisted state. Used for previews and
    /// diagnostics in the Visual Mapper.
    /// </summary>
    public MappingCompositionResolution PreviewMappingComposition(MappingProfile? profile = null)
    {
        ThrowIfDisposed();
        lock (_mappingSync)
        {
            var target = profile ?? ResolveActiveProfileLocked();
            return MappingCompositionResolver.Resolve(target, _mappingProfiles, _mappingGroups, _analogConfigs);
        }
    }

    /// <summary>
    /// Validates and persists a reusable mapping group, replacing any group with the same id
    /// and refreshing the active composition resolution.
    /// </summary>
    public void SaveMappingGroup(MappingGroup group)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(group);

        var errors = MappingCompositionResolver.ValidateLibraries(new[] { group }, null);
        if (errors.Count > 0)
        {
            throw new InvalidOperationException($"Mapping group is invalid: {string.Join("; ", errors)}");
        }

        bool runtimeChanged;
        lock (_mappingSync)
        {
            var copy = MappingCompositionResolver.CloneGroup(group);
            var index = _mappingGroups.FindIndex(existing =>
                string.Equals(existing.Id, copy.Id, StringComparison.OrdinalIgnoreCase));
            if (index >= 0)
            {
                _mappingGroups[index] = copy;
            }
            else
            {
                _mappingGroups.Add(copy);
            }

            runtimeChanged = CommitMappingCompositionLocked(forceCompositionRefresh: true);
        }

        if (runtimeChanged && EmulationManager.IsEmulationStarted)
        {
            ApplyMappings(InputStateStore.CreateSnapshot());
        }

        NotifyCompositionChanged();
    }

    /// <summary>Removes a reusable mapping group by id. Returns whether it existed.</summary>
    public bool RemoveMappingGroup(string groupId)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(groupId);

        bool runtimeChanged;
        lock (_mappingSync)
        {
            var index = _mappingGroups.FindIndex(existing =>
                string.Equals(existing.Id, groupId.Trim(), StringComparison.OrdinalIgnoreCase));
            if (index < 0)
            {
                return false;
            }

            _mappingGroups.RemoveAt(index);
            runtimeChanged = CommitMappingCompositionLocked(forceCompositionRefresh: true);
        }

        if (runtimeChanged && EmulationManager.IsEmulationStarted)
        {
            ApplyMappings(InputStateStore.CreateSnapshot());
        }

        NotifyCompositionChanged();
        return true;
    }

    /// <summary>
    /// Validates and persists a reusable analogue configuration, replacing any configuration
    /// with the same id and refreshing the active composition resolution.
    /// </summary>
    public void SaveAnalogConfig(AnalogConfigDefinition config)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(config);

        var errors = MappingCompositionResolver.ValidateLibraries(null, new[] { config });
        if (errors.Count > 0)
        {
            throw new InvalidOperationException($"Analogue configuration is invalid: {string.Join("; ", errors)}");
        }

        bool runtimeChanged;
        lock (_mappingSync)
        {
            var copy = MappingCompositionResolver.CloneAnalogConfig(config);
            var index = _analogConfigs.FindIndex(existing =>
                string.Equals(existing.Id, copy.Id, StringComparison.OrdinalIgnoreCase));
            if (index >= 0)
            {
                _analogConfigs[index] = copy;
            }
            else
            {
                _analogConfigs.Add(copy);
            }

            runtimeChanged = CommitMappingCompositionLocked(forceCompositionRefresh: true);
        }

        if (runtimeChanged && EmulationManager.IsEmulationStarted)
        {
            ApplyMappings(InputStateStore.CreateSnapshot());
        }

        NotifyCompositionChanged();
    }

    /// <summary>Removes a reusable analogue configuration by id. Returns whether it existed.</summary>
    public bool RemoveAnalogConfig(string configId)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(configId);

        bool runtimeChanged;
        lock (_mappingSync)
        {
            var index = _analogConfigs.FindIndex(existing =>
                string.Equals(existing.Id, configId.Trim(), StringComparison.OrdinalIgnoreCase));
            if (index < 0)
            {
                return false;
            }

            _analogConfigs.RemoveAt(index);
            runtimeChanged = CommitMappingCompositionLocked(forceCompositionRefresh: true);
        }

        if (runtimeChanged && EmulationManager.IsEmulationStarted)
        {
            ApplyMappings(InputStateStore.CreateSnapshot());
        }

        NotifyCompositionChanged();
        return true;
    }

    /// <summary>
    /// Copies the current mapping profiles file to its <c>.bak</c> backup path.
    /// </summary>
    public bool BackupMappingProfiles()
    {
        ThrowIfDisposed();
        return _mappingProfileStore.TryCreateBackup();
    }

    /// <summary>
    /// Writes the current mapping profiles, groups, analogue configurations and slot state
    /// to <paramref name="path"/> in the versioned composition exchange format.
    /// </summary>
    public void ExportMappingCompositionFile(string path)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        lock (_mappingSync)
        {
            MappingCompositionExchange.ExportFile(CreateMappingDocumentLocked(), path);
        }
    }

    /// <summary>
    /// Imports and compares a composition exchange file (or legacy mapping profiles JSON)
    /// against the current document without mutating state.
    /// </summary>
    public MappingComparisonResult CompareMappingCompositionFile(string path)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var imported = MappingCompositionExchange.ImportFile(path);
        MappingProfileStoreDocument current;
        lock (_mappingSync)
        {
            current = CreateMappingDocumentLocked();
        }

        return MappingCompositionExchange.Compare(
            current,
            imported.ToDocument(),
            "current",
            Path.GetFileName(path));
    }

    /// <summary>
    /// Validates and merges an exported composition document (or legacy mapping profiles
    /// document) into the host by id, applies its slot state where the slot exists, persists
    /// the merged document and re-resolves the active runtime profile.
    /// </summary>
    public MappingCompositionExchangeResult ImportMappingCompositionFile(string path)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var imported = MappingCompositionExchange.ImportFile(path);

        var libraryErrors = MappingCompositionResolver.ValidateLibraries(
            imported.MappingGroups,
            imported.AnalogConfigs);
        if (libraryErrors.Count > 0)
        {
            throw new InvalidOperationException(
                $"Imported composition libraries are invalid: {string.Join("; ", libraryErrors)}");
        }

        var profileErrors = new List<string>();
        var seenProfileIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var profile in imported.Profiles)
        {
            if (string.IsNullOrWhiteSpace(profile.ProfileId))
            {
                profileErrors.Add("An imported mapping profile has an empty id.");
            }
            else if (!seenProfileIds.Add(profile.ProfileId.Trim()))
            {
                profileErrors.Add($"Duplicate imported mapping profile id '{profile.ProfileId}'.");
            }

            profileErrors.AddRange(profile.Validate().Select(error => $"Profile '{profile.ProfileId}': {error}"));
        }

        if (profileErrors.Count > 0)
        {
            throw new InvalidOperationException(
                $"Imported mapping profiles are invalid: {string.Join("; ", profileErrors)}");
        }

        bool runtimeChanged;
        lock (_mappingSync)
        {
            foreach (var pair in imported.SlotProfiles)
            {
                if (!seenProfileIds.Contains(pair.Value)
                    && !_mappingProfiles.Any(existing =>
                        string.Equals(existing.ProfileId, pair.Value, StringComparison.OrdinalIgnoreCase)))
                {
                    throw new InvalidOperationException(
                        $"Imported slot {pair.Key} references unknown mapping profile '{pair.Value}'.");
                }
            }

            foreach (var group in imported.MappingGroups)
            {
                var copy = MappingCompositionResolver.CloneGroup(group);
                var index = _mappingGroups.FindIndex(existing =>
                    string.Equals(existing.Id, copy.Id, StringComparison.OrdinalIgnoreCase));
                if (index >= 0)
                {
                    _mappingGroups[index] = copy;
                }
                else
                {
                    _mappingGroups.Add(copy);
                }
            }

            foreach (var config in imported.AnalogConfigs)
            {
                var copy = MappingCompositionResolver.CloneAnalogConfig(config);
                var index = _analogConfigs.FindIndex(existing =>
                    string.Equals(existing.Id, copy.Id, StringComparison.OrdinalIgnoreCase));
                if (index >= 0)
                {
                    _analogConfigs[index] = copy;
                }
                else
                {
                    _analogConfigs.Add(copy);
                }
            }

            foreach (var profile in imported.Profiles)
            {
                var index = _mappingProfiles.FindIndex(existing =>
                    string.Equals(existing.ProfileId, profile.ProfileId, StringComparison.OrdinalIgnoreCase));
                if (index >= 0)
                {
                    _mappingProfiles[index] = profile;
                }
                else
                {
                    _mappingProfiles.Add(profile);
                }
            }

            if (imported.SelectedSlot is uint selectedSlot && FindSlot(selectedSlot) is not null)
            {
                _selectedSlot = selectedSlot;
            }

            foreach (var pair in imported.SlotProfiles)
            {
                if (FindSlot(pair.Key) is not null)
                {
                    _slotMappingProfiles[pair.Key] = pair.Value;
                }
            }

            runtimeChanged = CommitMappingCompositionLocked(forceCompositionRefresh: true);
        }

        if (EmulationManager.IsEmulationStarted)
        {
            if (runtimeChanged)
            {
                ApplyMappings(InputStateStore.CreateSnapshot());
            }
        }

        NotifyCompositionChanged(activeProfileChanged: true);
        OnPropertyChanged(nameof(SelectedSlot));
        OnPropertyChanged(nameof(SelectedPreset));
        return imported;
    }

    /// <summary>
    /// Explicitly applies a game profile (or clears it when <paramref name="profile"/> is
    /// <see langword="null"/>). If the profile's preset cannot be resolved the previous
    /// profile and slot presets are kept and <see cref="LastProfileError"/> is set.
    /// </summary>
    public void ApplyGameProfile(GameProfile? profile)
    {
        ThrowIfDisposed();

        GameProfile? previousProfile;
        lock (_sync)
        {
            previousProfile = _activeGameProfile;
        }

        Preset? overridePreset = null;
        if (profile is not null)
        {
            try
            {
                overridePreset = ResolveProfilePreset(profile);
            }
            catch (Exception exception)
            {
                _logger?.LogWarning(exception, "Game profile {Profile} could not be resolved", profile.Name);
                lock (_sync)
                {
                    _lastProfileError = $"Game profile '{profile.Name}' could not be applied: {exception.Message}";
                }

                OnPropertyChanged(nameof(LastProfileError));
                OnPropertyChanged(nameof(LastError));
                RaiseStateChanged();
                return;
            }
        }

        lock (_sync)
        {
            _slotGameProfiles.Clear();
            _slotProfilePresets.Clear();
            _activeGameProfile = profile;
            _activeProfilePreset = overridePreset;
            _lastProfileError = null;
            ApplyPresetsLocked();
        }

        lock (_mappingSync)
        {
            _analogRuntime.SetGameKey(profile?.Name);
        }

        if (EmulationManager.IsEmulationStarted)
        {
            CancelAnalogAndCenter();
            // Game-profile state is a documented context activation input; re-evaluate now.
            ApplyMappings(InputStateStore.CreateSnapshot());
        }

        OnPropertyChanged(nameof(ActiveGameProfile));
        OnPropertyChanged(nameof(LastProfileError));
        OnPropertyChanged(nameof(LastError));
        RaiseGameProfileSwitched(null, previousProfile, profile, "manual");
        RaiseStateChanged();
    }

    /// <summary>Gets the game profile currently resolved for a slot, if any.</summary>
    public GameProfile? GetActiveGameProfileForSlot(uint slotNumber)
    {
        lock (_sync)
        {
            if (_slotGameProfiles.Count > 0)
            {
                return _slotGameProfiles.TryGetValue(slotNumber, out var profile) ? profile : null;
            }

            return _activeGameProfile;
        }
    }

    /// <summary>
    /// Evaluates running processes and resolves the winning profile per slot using
    /// <see cref="ProfileResolver"/> (priority descending, then list order). Profiles with an
    /// empty slot list apply to every slot. Switching profiles restores base presets for slots
    /// that no longer match, so no stale mapping survives a game exit or profile change.
    /// </summary>
    public void RefreshActiveGameProfile()
    {
        if (_disposed)
        {
            return;
        }

        IReadOnlyList<RunningProcessInfo> snapshot;
        try
        {
            snapshot = GetRunningProcessSnapshot();
        }
        catch (Exception exception)
        {
            _logger?.LogWarning(exception, "Enumerating running processes for game profiles failed");
            return;
        }

        var slotNumbers = EmulationManager.Slots.Select(slot => slot.SlotNumber).ToList();
        var winners = ProfileResolver.ResolveAll(GameProfiles.Profiles, snapshot, slotNumbers);

        bool changed;
        var previousPerSlot = new Dictionary<uint, GameProfile?>();
        lock (_sync)
        {
            changed = false;
            foreach (var slotNumber in slotNumbers)
            {
                winners.TryGetValue(slotNumber, out var winner);
                var current = _slotGameProfiles.Count > 0
                    ? (_slotGameProfiles.TryGetValue(slotNumber, out var active) ? active : null)
                    : _activeGameProfile;
                previousPerSlot[slotNumber] = current;
                if (!ReferenceEquals(current, winner))
                {
                    changed = true;
                }
            }
        }

        if (!changed)
        {
            return;
        }

        var resolvedPresets = new Dictionary<uint, Preset>();
        foreach (var slotNumber in slotNumbers)
        {
            if (!winners.TryGetValue(slotNumber, out var winner))
            {
                continue;
            }

            try
            {
                if (ResolveProfilePreset(winner) is { } preset)
                {
                    resolvedPresets[slotNumber] = preset;
                }
            }
            catch (Exception exception)
            {
                _logger?.LogWarning(exception, "Game profile {Profile} could not be resolved", winner.Name);
                lock (_sync)
                {
                    _lastProfileError = $"Game profile '{winner.Name}' could not be applied: {exception.Message}";
                }

                OnPropertyChanged(nameof(LastProfileError));
                OnPropertyChanged(nameof(LastError));
                RaiseStateChanged();
                return;
            }
        }

        lock (_sync)
        {
            _slotGameProfiles.Clear();
            _slotProfilePresets.Clear();
            foreach (var pair in winners)
            {
                _slotGameProfiles[pair.Key] = pair.Value;
            }

            foreach (var pair in resolvedPresets)
            {
                _slotProfilePresets[pair.Key] = pair.Value;
            }

            _activeProfilePreset = null;
            _activeGameProfile = ResolveActiveSlotProfileLocked(slotNumbers);
            _lastProfileError = null;
            ApplyPresetsLocked();
        }

        lock (_mappingSync)
        {
            _analogRuntime.SetGameKey(_activeGameProfile?.Name);
        }

        if (EmulationManager.IsEmulationStarted)
        {
            CancelAnalogAndCenter();
            // Game-profile state is a documented context activation input; re-evaluate now.
            ApplyMappings(InputStateStore.CreateSnapshot());
        }

        OnPropertyChanged(nameof(ActiveGameProfile));
        OnPropertyChanged(nameof(LastProfileError));
        OnPropertyChanged(nameof(LastError));
        foreach (var slotNumber in slotNumbers)
        {
            previousPerSlot.TryGetValue(slotNumber, out var previous);
            winners.TryGetValue(slotNumber, out var current);
            RaiseGameProfileSwitched(slotNumber, previous, current, "automatic");
        }

        RaiseStateChanged();
    }

    private void RaiseGameProfileSwitched(uint? slotNumber, GameProfile? previous, GameProfile? current, string source)
    {
        var handler = GameProfileSwitched;
        if (handler is null)
        {
            return;
        }

        var fromName = previous?.Name ?? string.Empty;
        var toName = current?.Name ?? string.Empty;
        if (string.Equals(fromName, toName, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        handler.Invoke(
            this,
            new GameProfileSwitchedEventArgs(
                slotNumber,
                fromName,
                previous?.Name ?? "(none)",
                toName,
                current?.Name ?? "(none)",
                source,
                _timeProvider.GetTimestamp()));
    }

    private IReadOnlyList<RunningProcessInfo> GetRunningProcessSnapshot()
    {
        if (_processSource is IRunningProcessDetailsSource details)
        {
            return details.GetRunningProcesses()
                .Where(process => !string.IsNullOrWhiteSpace(process.Name))
                .ToList();
        }

        return _processSource
            .GetRunningProcessNames()
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Select((name, index) => new RunningProcessInfo(index, name))
            .ToList();
    }

    private GameProfile? ResolveActiveSlotProfileLocked(IReadOnlyList<uint> slotNumbers)
    {
        if (_slotGameProfiles.TryGetValue(_selectedSlot, out var selected))
        {
            return selected;
        }

        foreach (var slotNumber in slotNumbers)
        {
            if (_slotGameProfiles.TryGetValue(slotNumber, out var profile))
            {
                return profile;
            }
        }

        return null;
    }

    /// <summary>Drives a deterministic output test pattern through the slot's virtual gamepad.</summary>
    public void ApplyOutputTestPattern(uint slotNumber, int pattern)
    {
        ThrowIfDisposed();
        var slot = GetTestableSlot(slotNumber);
        slot.Output.ApplyOutputTestPattern(pattern);
    }

    /// <summary>Releases every button, trigger, stick and D-pad direction produced by the output test.</summary>
    public void ResetOutputTest(uint slotNumber)
    {
        ThrowIfDisposed();
        var slot = GetTestableSlot(slotNumber);
        slot.Output.ResetOutputTest();
    }

    /// <summary>Gets the bounded motion timeline recorder owned by the host.</summary>
    public MotionTimelineRecorder Timeline => _timeline;

    /// <summary>Starts a fresh explicit timeline recording.</summary>
    public void StartTimelineRecording()
    {
        ThrowIfDisposed();
        lock (_mappingSync)
        {
            ResetTimelineTrackingLocked();
            _timeline.Start(_timeProvider.GetTimestamp());
        }
    }

    /// <summary>Stops timeline recording while keeping captured events available.</summary>
    public void StopTimelineRecording()
    {
        ThrowIfDisposed();
        _timeline.Stop();
    }

    /// <summary>Clears all captured timeline events and counters.</summary>
    public void ClearTimeline()
    {
        ThrowIfDisposed();
        _timeline.Clear();
    }

    /// <summary>
    /// Exports the filtered timeline as JSON. Device identifiers are redacted by default;
    /// pass <paramref name="includeDeviceIdentifiers"/> as true only for an explicit raw export.
    /// </summary>
    public bool TryExportTimeline(
        string path,
        TimelineFilter? filter,
        bool includeDeviceIdentifiers,
        out string error)
    {
        ThrowIfDisposed();
        if (string.IsNullOrWhiteSpace(path))
        {
            error = "An export file path is required.";
            return false;
        }

        string? tempPath = null;
        try
        {
            var fullPath = Path.GetFullPath(path);
            var directory = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var json = _timeline.ExportJson(filter, includeDeviceIdentifiers);
            tempPath = fullPath + ".tmp";
            File.WriteAllText(tempPath, json, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tempPath, fullPath, overwrite: true);
            tempPath = null;
            error = string.Empty;
            return true;
        }
        catch (Exception exception)
        {
            _logger?.LogWarning(exception, "Exporting timeline to {File} failed", path);
            error = $"The timeline could not be exported: {exception.Message}";
            return false;
        }
        finally
        {
            if (tempPath is not null)
            {
                try
                {
                    File.Delete(tempPath);
                }
                catch (Exception)
                {
                    // Best-effort cleanup of the partial temp file; the original export error stands.
                }
            }
        }
    }

    /// <summary>Gets the persistence store for the macro studio library.</summary>
    public MacroLibraryStore MacroStore => _macroStore;

    /// <summary>Gets clones of every saved macro in library order.</summary>
    public IReadOnlyList<MacroDefinition> Macros
    {
        get
        {
            lock (_mappingSync)
            {
                return _macros.Select(macro => macro.Clone()).ToList();
            }
        }
    }

    /// <summary>Gets whether the last macro library load recovered from the <c>.bak</c> backup.</summary>
    public bool MacrosRecoveredFromBackup => _macroStore.LastLoadRecoveredFromBackup;

    /// <summary>Gets the configured limit on simultaneously running macros.</summary>
    public int MaxConcurrentMacros => _macroScheduler.MaxConcurrent;

    /// <summary>Gets the macros currently owned by the scheduler.</summary>
    public IReadOnlyList<ActiveMacroState> ActiveMacros
    {
        get
        {
            lock (_mappingSync)
            {
                return _macroScheduler.ActiveStates;
            }
        }
    }

    /// <summary>Gets whether an opt-in macro recording is currently capturing physical input.</summary>
    public bool IsMacroRecording => _macroRecorder.IsRecording;

    /// <summary>Gets the number of events dropped during the active recording because a limit was reached.</summary>
    public int MacroRecordingDroppedEvents => _macroRecorder.DroppedEvents;

    /// <summary>Gets the elapsed milliseconds of the active recording, or zero when idle.</summary>
    public double MacroRecordingElapsedMs => _macroRecorder.ElapsedMs;

    /// <summary>Gets the number of discrete steps captured so far in the active recording.</summary>
    public int MacroRecordingStepCount => _macroRecorder.RecordedStepCount;

    /// <summary>Gets the dropped-event count of the most recently completed recording.</summary>
    public int LastMacroRecordingDroppedEvents => _macroRecorder.LastDroppedEvents;

    /// <summary>
    /// Validates and persists a macro (replacing an existing entry with the same id). Any active
    /// run of the same id is cancelled first.
    /// </summary>
    public bool TrySaveMacro(MacroDefinition definition, out string error)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(definition);
        var errors = definition.Validate();
        if (errors.Count > 0)
        {
            error = string.Join(" ", errors);
            return false;
        }

        var copy = definition.Clone();
        copy.Id = copy.Id.Trim();
        copy.Name = copy.Name.Trim();
        copy.ProfileId = string.IsNullOrWhiteSpace(copy.ProfileId) ? null : copy.ProfileId.Trim();
        List<MacroSchedulerEvent> runEvents;
        lock (_mappingSync)
        {
            var candidate = _macros.Select(macro => macro.Clone()).ToList();
            var index = candidate.FindIndex(existing =>
                string.Equals(existing.Id, copy.Id, StringComparison.OrdinalIgnoreCase));
            if (index >= 0)
            {
                candidate[index] = copy;
            }
            else
            {
                candidate.Add(copy);
            }

            try
            {
                _macroStore.SaveDocument(new MacroLibraryDocument { Macros = candidate });
            }
            catch (Exception exception)
            {
                _logger?.LogWarning(exception, "Saving macro library to {File} failed", _macroStore.FilePath);
                error = $"The macro library could not be saved: {exception.Message}";
                return false;
            }

            _macros.Clear();
            _macros.AddRange(candidate);
            runEvents = CancelMacrosByIdsLocked(new[] { copy.Id }, MacroStopReason.Replaced);
        }

        error = string.Empty;
        MacrosChanged?.Invoke(this, EventArgs.Empty);
        RaiseMacroRunChangedIfAny(runEvents);
        OnPropertyChanged(nameof(Macros));
        RaiseStateChanged();
        return true;
    }

    /// <summary>Deletes a saved macro by id. Any active run of that macro is cancelled first.</summary>
    public bool TryDeleteMacro(string id, out string error)
    {
        ThrowIfDisposed();
        if (string.IsNullOrWhiteSpace(id))
        {
            error = "A macro id is required.";
            return false;
        }

        List<MacroSchedulerEvent> runEvents;
        lock (_mappingSync)
        {
            var trimmed = id.Trim();
            var candidate = _macros.Where(macro =>
                    !string.Equals(macro.Id, trimmed, StringComparison.OrdinalIgnoreCase))
                .Select(macro => macro.Clone())
                .ToList();
            if (candidate.Count == _macros.Count)
            {
                error = $"Macro '{id}' was not found.";
                return false;
            }

            try
            {
                _macroStore.SaveDocument(new MacroLibraryDocument { Macros = candidate });
            }
            catch (Exception exception)
            {
                _logger?.LogWarning(exception, "Saving macro library to {File} failed", _macroStore.FilePath);
                error = $"The macro library could not be saved: {exception.Message}";
                return false;
            }

            _macros.Clear();
            _macros.AddRange(candidate);
            runEvents = CancelMacroByIdLocked(trimmed, MacroStopReason.Cancelled);
        }

        error = string.Empty;
        MacrosChanged?.Invoke(this, EventArgs.Empty);
        RaiseMacroRunChangedIfAny(runEvents);
        OnPropertyChanged(nameof(Macros));
        RaiseStateChanged();
        return true;
    }

    /// <summary>Serialises the current macro library as JSON.</summary>
    public bool TryExportMacros(out string json, out string error)
    {
        ThrowIfDisposed();
        try
        {
            List<MacroDefinition> clones;
            lock (_mappingSync)
            {
                clones = _macros.Select(macro => macro.Clone()).ToList();
            }

            json = MacroLibraryStore.ToJson(new MacroLibraryDocument { Macros = clones });
            error = string.Empty;
            return true;
        }
        catch (Exception exception)
        {
            json = string.Empty;
            _logger?.LogWarning(exception, "Exporting the macro library failed");
            error = $"The macro library could not be exported: {exception.Message}";
            return false;
        }
    }

    /// <summary>
    /// Imports a macro library JSON document. With <paramref name="replaceExisting"/> the
    /// current library is replaced; otherwise imported macros are upserted by id. Active runs
    /// of replaced macros (or all runs on replace) are cancelled. The library is only updated
    /// after the imported document validates and saves cleanly.
    /// </summary>
    public bool TryImportMacros(string json, bool replaceExisting, out int imported, out string error)
    {
        ThrowIfDisposed();
        imported = 0;
        MacroLibraryDocument document;
        try
        {
            document = MacroLibraryStore.FromJsonDocument(json);
        }
        catch (Exception exception)
        {
            error = $"The macro library could not be imported: {exception.Message}";
            return false;
        }

        var incoming = document.Macros
            .Select(macro =>
            {
                var copy = macro.Clone();
                copy.Id = copy.Id.Trim();
                copy.Name = copy.Name.Trim();
                copy.ProfileId = string.IsNullOrWhiteSpace(copy.ProfileId) ? null : copy.ProfileId.Trim();
                return copy;
            })
            .ToList();

        List<MacroSchedulerEvent> runEvents;
        lock (_mappingSync)
        {
            List<MacroDefinition> candidate;
            bool replaceAll;
            if (replaceExisting)
            {
                candidate = incoming.Select(macro => macro.Clone()).ToList();
                replaceAll = true;
            }
            else
            {
                candidate = _macros.Select(macro => macro.Clone()).ToList();
                foreach (var macro in incoming)
                {
                    var index = candidate.FindIndex(existing =>
                        string.Equals(existing.Id, macro.Id, StringComparison.OrdinalIgnoreCase));
                    if (index >= 0)
                    {
                        candidate[index] = macro.Clone();
                    }
                    else
                    {
                        candidate.Add(macro.Clone());
                    }
                }

                replaceAll = false;
            }

            try
            {
                _macroStore.SaveDocument(new MacroLibraryDocument { Macros = candidate });
            }
            catch (Exception exception)
            {
                _logger?.LogWarning(exception, "Saving macro library to {File} failed", _macroStore.FilePath);
                error = $"The macro library could not be saved: {exception.Message}";
                return false;
            }

            _macros.Clear();
            _macros.AddRange(candidate);
            runEvents = replaceAll
                ? CancelAllMacrosLocked(MacroStopReason.Replaced)
                : CancelMacrosByIdsLocked(incoming.Select(macro => macro.Id), MacroStopReason.Replaced);
        }

        imported = incoming.Count;
        error = string.Empty;
        MacrosChanged?.Invoke(this, EventArgs.Empty);
        RaiseMacroRunChangedIfAny(runEvents);
        OnPropertyChanged(nameof(Macros));
        RaiseStateChanged();
        return true;
    }

    /// <summary>
    /// Starts a saved macro manually (one-shot Press semantics). Emulation must be running and
    /// the macro must be valid and bound to the current profile and slot scope.
    /// </summary>
    public bool TryStartMacro(string id, out string error)
    {
        ThrowIfDisposed();
        List<MacroSchedulerEvent> runEvents;
        lock (_mappingSync)
        {
            if (!EmulationManager.IsEmulationStarted)
            {
                error = "Start emulation before running a macro.";
                return false;
            }

            if (_macroRecorder.IsRecording)
            {
                error = "Stop recording before running a macro.";
                return false;
            }

            var macro = _macros.FirstOrDefault(existing =>
                string.Equals(existing.Id, id?.Trim(), StringComparison.OrdinalIgnoreCase));
            if (macro is null)
            {
                error = $"Macro '{id}' was not found.";
                return false;
            }

            var validation = macro.Validate();
            if (validation.Count > 0)
            {
                error = string.Join(" ", validation);
                return false;
            }

            var profileId = ResolveActiveProfileLocked().ProfileId;
            if (!IsMacroInScopeLocked(macro, profileId, _selectedSlot))
            {
                error = $"Macro '{macro.Name}' is not bound to the current profile or slot.";
                return false;
            }

            var timestamp = Math.Max(_timeProvider.GetTimestamp(), _lastAnalogTimestamp);
            runEvents = _macroScheduler.StartManual(macro, timestamp, out error).ToList();
            if (error.Length > 0)
            {
                return false;
            }

            ApplyMappingsLocked(_lastMappingSnapshot ?? InputStateStore.CreateSnapshot(), timestamp);
        }

        RaiseMacroRunChangedIfAny(runEvents);
        return true;
    }

    /// <summary>Pauses a running macro; its held inputs are released until it resumes.</summary>
    public bool TryPauseMacro(string id, out string error)
    {
        ThrowIfDisposed();
        List<MacroSchedulerEvent> runEvents;
        lock (_mappingSync)
        {
            var state = FindActiveMacroLocked(id);
            if (state is null)
            {
                error = $"Macro '{id}' is not running.";
                return false;
            }

            if (state.IsPaused)
            {
                error = $"Macro '{state.Name}' is already paused.";
                return false;
            }

            var timestamp = Math.Max(_timeProvider.GetTimestamp(), _lastAnalogTimestamp);
            runEvents = _macroScheduler.Pause(state.MacroId, timestamp).ToList();
            if (runEvents.Count > 0 && EmulationManager.IsEmulationStarted)
            {
                ApplyMappingsLocked(_lastMappingSnapshot ?? InputStateStore.CreateSnapshot(), timestamp);
            }
        }

        error = string.Empty;
        RaiseMacroRunChangedIfAny(runEvents);
        return true;
    }

    /// <summary>Resumes a paused macro from the start of its current step.</summary>
    public bool TryResumeMacro(string id, out string error)
    {
        ThrowIfDisposed();
        List<MacroSchedulerEvent> runEvents;
        lock (_mappingSync)
        {
            var state = FindActiveMacroLocked(id);
            if (state is null)
            {
                error = $"Macro '{id}' is not running.";
                return false;
            }

            if (!state.IsPaused)
            {
                error = $"Macro '{state.Name}' is not paused.";
                return false;
            }

            var timestamp = Math.Max(_timeProvider.GetTimestamp(), _lastAnalogTimestamp);
            runEvents = _macroScheduler.Resume(state.MacroId, timestamp).ToList();
            if (runEvents.Count > 0)
            {
                ApplyMappingsLocked(_lastMappingSnapshot ?? InputStateStore.CreateSnapshot(), timestamp);
            }
        }

        error = string.Empty;
        RaiseMacroRunChangedIfAny(runEvents);
        return true;
    }

    /// <summary>Cancels one running macro, or every running macro when id is null.</summary>
    public bool CancelActiveMacro(string? macroId = null)
    {
        ThrowIfDisposed();
        List<MacroSchedulerEvent> runEvents;
        lock (_mappingSync)
        {
            var timestamp = Math.Max(_timeProvider.GetTimestamp(), _lastAnalogTimestamp);
            runEvents = _macroScheduler.Cancel(macroId, MacroStopReason.Cancelled, timestamp).ToList();
            if (runEvents.Count > 0 && EmulationManager.IsEmulationStarted)
            {
                ApplyMappingsLocked(_lastMappingSnapshot ?? InputStateStore.CreateSnapshot(), timestamp);
            }
        }

        RaiseMacroRunChangedIfAny(runEvents);
        return runEvents.Any(item => item.Kind == MacroSchedulerEventKind.Stopped);
    }

    /// <summary>
    /// Starts an opt-in macro recording of physical keyboard, mouse button and mouse movement
    /// input for the selected slot. Recording is only allowed while emulation is stopped.
    /// </summary>
    public bool TryStartMacroRecording(out string error)
    {
        ThrowIfDisposed();
        lock (_mappingSync)
        {
            if (EmulationManager.IsEmulationStarted)
            {
                error = "Stop emulation before recording a macro.";
                return false;
            }

            if (_macroRecorder.IsRecording)
            {
                error = "Macro recording is already active.";
                return false;
            }

            if (!_macroRecorder.Start(_timeProvider.GetTimestamp()))
            {
                error = "Macro recording could not be started.";
                return false;
            }
        }

        error = string.Empty;
        MacroRecordingChanged?.Invoke(this, EventArgs.Empty);
        RaiseStateChanged();
        return true;
    }

    /// <summary>
    /// Stops the active recording and returns the captured draft macro without saving it.
    /// Returns null when no recording is active or no input was captured.
    /// </summary>
    public MacroDefinition? StopMacroRecording()
    {
        ThrowIfDisposed();
        var wasRecording = _macroRecorder.IsRecording;
        MacroDefinition? definition;
        lock (_mappingSync)
        {
            definition = _macroRecorder.Stop(_timeProvider.GetTimestamp());
        }

        if (wasRecording)
        {
            MacroRecordingChanged?.Invoke(this, EventArgs.Empty);
            RaiseStateChanged();
        }

        return definition;
    }

    /// <summary>Abandons the active recording without producing a draft macro.</summary>
    public bool CancelMacroRecording()
    {
        ThrowIfDisposed();
        var wasRecording = _macroRecorder.IsRecording;
        _macroRecorder.Cancel();
        if (wasRecording)
        {
            MacroRecordingChanged?.Invoke(this, EventArgs.Empty);
            RaiseStateChanged();
        }

        return wasRecording;
    }

    /// <summary>Captures a diagnostics snapshot for a diagnostics view.</summary>
    public BreadDiagnostics GetDiagnostics()
    {
        string? activeProfile;
        lock (_sync)
        {
            activeProfile = _activeGameProfile?.Name;
        }

        return new BreadDiagnostics(
            InputRunning: InputManager.IsRunning,
            EmulationStarted: EmulationManager.IsEmulationStarted,
            ActiveGameProfile: activeProfile,
            SlotCount: EmulationManager.Slots.Count,
            Pipeline: Splitter.Diagnostics,
            RawInput: _monitor is RawInputMonitor rawInput ? rawInput.Diagnostics : null,
            MaskingAvailable: _maskingService?.IsAvailable ?? false,
            MaskingProxyPath: _maskingService?.ProxyPath,
            MaskingRuleCount: _maskingService?.Rules.Count ?? 0);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        // The bridge releases its host state and stops its transport/timers first, while the
        // emulation outputs are still alive so release calls cannot fault.
        DisposeIntegrationBridge();
        _macroRecorder.Cancel();
        _controllerTestStudio.CancelRecording();
        DisposeProfileTimer();
        DisposeAnalogTimer();

        _inputManager.PropertyChanged -= OnInputManagerPropertyChanged;
        _inputManager.EmergencyStop -= OnEmergencyStop;
        _inputManager.InputActivity -= OnInputActivity;
        _inputManager.InputDeviceChanged -= OnInputDeviceChanged;
        _monitor.MouseMovement -= OnMouseMovement;
        InputStateStore.StateChanged -= OnInputStateChanged;
        if (_gamepadSource is not null)
        {
            _gamepadSource.SnapshotAvailable -= OnGamepadSnapshot;
            _gamepadSource.Stop();
            _gamepadSource.Dispose();
        }

        EmulationManager.EmulationStarted -= OnEmulationStateChanged;
        EmulationManager.EmulationStopped -= OnEmulationStateChanged;
        EmulationManager.Slots.CollectionChanged -= OnSlotsCollectionChanged;
        PresetManager.LoadFailed -= OnPresetLoadFailed;
        if (_maskingService is not null)
        {
            _maskingService.RulesChanged -= OnMaskingRulesChanged;
        }

        try
        {
            if (EmulationManager.IsEmulationStarted)
            {
                EmulationManager.Stop();
            }
        }
        catch (Exception exception)
        {
            _logger?.LogWarning(exception, "Stopping emulation during shutdown failed");
        }

        try
        {
            lock (_mappingSync)
            {
                var slot = GetSelectedSlot();
                if (slot is not null)
                {
                    _mappingExecutor.Reset(slot.Output, _keyboardOutput);
                }
                else
                {
                    _mappingExecutor.Reset(keyboardOutput: _keyboardOutput);
                }

                ResetAnalogLocked(slot, MacroStopReason.Reset, raiseMacroEvents: false);
            }
        }
        catch (Exception exception)
        {
            _logger?.LogDebug(exception, "Releasing mapping outputs during shutdown failed");
        }

        Splitter.Dispose();
        EmulationManager.Dispose();
        InputManager.Dispose();
        InputStateStore.Dispose();
        (_keyboardOutput as IDisposable)?.Dispose();
        _maskingService?.Dispose();
        (_xinputBus as IDisposable)?.Dispose();
        OnPropertyChanged(nameof(IsInputRunning));
        OnPropertyChanged(nameof(IsEmulationStarted));
        GC.SuppressFinalize(this);
    }

    private void ReloadProfilesCore()
    {
        try
        {
            if (File.Exists(_options.GameProfilesFilePath))
            {
                GameProfiles.Load(_options.GameProfilesFilePath);
            }
            else
            {
                GameProfiles.Profiles.Clear();
            }

            lock (_sync)
            {
                _lastProfileError = null;
            }
        }
        catch (Exception exception)
        {
            _logger?.LogError(exception, "Reading game profiles from {File} failed", _options.GameProfilesFilePath);
            lock (_sync)
            {
                _lastProfileError = $"Game profiles could not be read: {exception.Message}";
            }

            return;
        }

        // Profile instances were replaced: drop the active profile and let the caller re-match.
        GameProfile? current;
        lock (_sync)
        {
            current = _activeGameProfile;
        }

        if (current is not null)
        {
            ApplyGameProfile(null);
        }
    }

    private Preset? ResolveProfilePreset(GameProfile profile)
    {
        if (!string.IsNullOrWhiteSpace(profile.PresetFile))
        {
            var profilesDirectory = Path.GetDirectoryName(Path.GetFullPath(_options.GameProfilesFilePath)) ?? string.Empty;
            var presetsDirectory = Path.GetDirectoryName(Path.GetFullPath(PresetManager.PresetsFilePath)) ?? string.Empty;
            var configured = profile.PresetFile.Trim();
            var candidates = new List<string>();
            if (Path.IsPathRooted(configured))
            {
                candidates.Add(configured);
            }
            else
            {
                if (profilesDirectory.Length > 0)
                {
                    candidates.Add(Path.Combine(profilesDirectory, configured));
                }

                if (presetsDirectory.Length > 0)
                {
                    candidates.Add(Path.Combine(presetsDirectory, configured));
                    var fileName = Path.GetFileName(configured);
                    if (!string.IsNullOrEmpty(fileName))
                    {
                        candidates.Add(Path.Combine(presetsDirectory, fileName));
                    }
                }
            }

            Exception? lastError = null;
            foreach (var candidate in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!File.Exists(candidate))
                {
                    continue;
                }

                try
                {
                    return PresetFileLoader.Load(candidate);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or XmlException)
                {
                    lastError = exception;
                }
            }

            // Recovery path: a missing or corrupt external preset falls back to the named
            // preset from the preset list when one is configured.
            if (!string.IsNullOrWhiteSpace(profile.PresetName))
            {
                if (PresetManager.FindPreset(profile.PresetName.Trim()) is { } fallback)
                {
                    return fallback;
                }

                throw new InvalidOperationException(
                    $"Preset file '{profile.PresetFile}' could not be loaded and fallback preset '{profile.PresetName}' was not found.",
                    lastError);
            }

            if (lastError is not null)
            {
                throw new InvalidOperationException(
                    $"Preset file '{profile.PresetFile}' could not be loaded: {lastError.Message}",
                    lastError);
            }

            throw new FileNotFoundException(
                $"Preset file was not found: {profile.PresetFile}",
                profile.PresetFile);
        }

        if (!string.IsNullOrWhiteSpace(profile.PresetName))
        {
            return PresetManager.FindPreset(profile.PresetName.Trim())
                ?? throw new InvalidOperationException($"Preset '{profile.PresetName}' was not found.");
        }

        return null;
    }

    private Preset? ResolveSlotProfilePresetLocked(uint slotNumber)
    {
        if (_activeProfilePreset is not null)
        {
            return _activeProfilePreset;
        }

        return _slotProfilePresets.TryGetValue(slotNumber, out var preset) ? preset : null;
    }

    private void ApplyPresetsLocked()
    {
        foreach (var slot in EmulationManager.Slots)
        {
            var preset = ResolveSlotProfilePresetLocked(slot.SlotNumber)
                ?? (_basePresets.TryGetValue(slot.SlotNumber, out var basePreset)
                    ? basePreset
                    : _preferredPreset)
                ?? Preset.Default;

            if (!ReferenceEquals(slot.Preset, preset))
            {
                slot.Preset = preset;
            }
        }
    }

    private Preset ResolvePresetByName(string? name)
    {
        if (!string.IsNullOrWhiteSpace(name) && PresetManager.FindPreset(name) is { } preset)
        {
            return preset;
        }

        if (!string.IsNullOrWhiteSpace(_options.DefaultPresetName)
            && PresetManager.FindPreset(_options.DefaultPresetName) is { } configured)
        {
            return configured;
        }

        return Preset.Default;
    }

    private IEmulationSlot? FindSlot(uint slotNumber) =>
        EmulationManager.Slots.FirstOrDefault(slot => slot.SlotNumber == slotNumber);

    private IEmulationSlot GetTestableSlot(uint slotNumber)
    {
        if (!EmulationManager.IsEmulationStarted)
        {
            throw new InvalidOperationException("Start emulation before testing controller output.");
        }

        return FindSlot(slotNumber)
            ?? throw new ArgumentException($"Slot #{slotNumber} does not exist.", nameof(slotNumber));
    }

    private static void RefreshInputInvalidation(IEmulationSlot slot)
    {
        var hasKeyboard = slot.Keyboard.DeviceID != 0;
        var hasMouse = slot.Mouse.DeviceID != 0;
        switch (slot.InvalidateReason)
        {
            case SlotInvalidationReason.No_Input_Device_Selected when hasKeyboard || hasMouse:
            case SlotInvalidationReason.Keyboard_Unplugged when hasKeyboard:
            case SlotInvalidationReason.Mouse_Unplugged when hasMouse:
                slot.InvalidateReason = SlotInvalidationReason.None;
                break;
        }
    }

    private bool IsAssigned(InputDevice device, IEmulationSlot except)
    {
        foreach (var slot in EmulationManager.Slots)
        {
            if (ReferenceEquals(slot, except))
            {
                continue;
            }

            if (slot.Keyboard.Match(device) || slot.Mouse.Match(device))
            {
                return true;
            }
        }

        return false;
    }

    private void OnSlotsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        lock (_gamepadPassthroughSync)
        {
            RefreshGamepadPassthroughSlotsLocked();
        }

        if (e.Action == NotifyCollectionChangedAction.Reset)
        {
            lock (_sync)
            {
                var existing = EmulationManager.Slots.Select(slot => slot.SlotNumber).ToHashSet();
                foreach (var number in _basePresets.Keys.Where(number => !existing.Contains(number)).ToList())
                {
                    _basePresets.Remove(number);
                }

                foreach (var number in _slotGameProfiles.Keys.Where(number => !existing.Contains(number)).ToList())
                {
                    _slotGameProfiles.Remove(number);
                }

                foreach (var number in _slotProfilePresets.Keys.Where(number => !existing.Contains(number)).ToList())
                {
                    _slotProfilePresets.Remove(number);
                }
            }

            var selectedChanged = false;
            var profileSwapped = false;
            lock (_mappingSync)
            {
                var existing = EmulationManager.Slots.Select(slot => slot.SlotNumber).ToHashSet();
                var removedAssignments = _slotMappingProfiles.Keys.Where(number => !existing.Contains(number)).ToList();
                foreach (var number in removedAssignments)
                {
                    _slotMappingProfiles.Remove(number);
                }

                if (FindSlot(_selectedSlot) is null && EmulationManager.Slots.FirstOrDefault() is { } fallback)
                {
                    var previousProfile = _mappingExecutor.Profile;
                    _selectedSlot = fallback.SlotNumber;
                    profileSwapped = RefreshActiveRuntimeProfileLocked(previousProfile, fallback, forceCompositionRefresh: false);
                    selectedChanged = true;
                }

                _deviceAssignments.PruneSlots(existing);
                _deviceRoutingSnapshot = _deviceAssignments.Clone();
                ResetAllDeviceLayerExecutorsLocked();
                PruneControllerTestSlotsLocked(existing);
                if (removedAssignments.Count > 0 || selectedChanged || _deviceAssignments.Slots.Count > 0)
                {
                    PersistMappingDocument();
                }
            }

            Splitter.RefreshAssignedDevices();
            PublishIdleTestFrames(InputStateStore.CreateSnapshot(), _timeProvider.GetTimestamp());
            if (selectedChanged)
            {
                OnPropertyChanged(nameof(SelectedSlot));
                OnPropertyChanged(nameof(ActiveMappingProfile));
                OnPropertyChanged(nameof(ResolvedActiveMappingProfile));
                OnPropertyChanged(nameof(ActiveMappingComposition));
                OnPropertyChanged(nameof(SelectedPreset));
            }

            if (profileSwapped)
            {
                // Slots just appeared; nothing is emulating yet in the Reset path, so no output
                // release is required beyond the runtime reset performed by RefreshActiveRuntimeProfileLocked.
                OnPropertyChanged(nameof(ActiveMappingProfile));
                OnPropertyChanged(nameof(ResolvedActiveMappingProfile));
                OnPropertyChanged(nameof(ActiveMappingComposition));
            }

            HandleIntegrationSlotChange();
            RaiseStateChanged();
            return;
        }

        lock (_sync)
        {
            if (e.NewItems is not null)
            {
                foreach (IEmulationSlot slot in e.NewItems)
                {
                    if (!_basePresets.ContainsKey(slot.SlotNumber))
                    {
                        _basePresets[slot.SlotNumber] = _preferredPreset ?? Preset.Default;
                    }

                    var preset = ResolveSlotProfilePresetLocked(slot.SlotNumber) ?? _basePresets[slot.SlotNumber];
                    if (!ReferenceEquals(slot.Preset, preset))
                    {
                        slot.Preset = preset;
                    }
                }
            }
        }

        var slotsChanged = false;
        lock (_mappingSync)
        {
            var existing = EmulationManager.Slots.Select(slot => slot.SlotNumber).ToHashSet();
            var assignmentsBefore = _deviceAssignments.Slots.Count;
            _deviceAssignments.PruneSlots(existing);
            PruneControllerTestSlotsLocked(existing);
            if (e.Action == NotifyCollectionChangedAction.Replace && e.NewItems is not null)
            {
                foreach (IEmulationSlot slot in e.NewItems)
                {
                    _deviceAssignments.ClearSlot(slot.SlotNumber);
                    ResetDeviceLayerExecutorsForSlotLocked(slot.SlotNumber);
                    _controllerTestStudio.RemoveSlot(slot.SlotNumber);
                }
            }

            if (_deviceAssignments.Slots.Count != assignmentsBefore
                || e.Action is NotifyCollectionChangedAction.Replace or NotifyCollectionChangedAction.Remove)
            {
                _deviceRoutingSnapshot = _deviceAssignments.Clone();
                ResetAllDeviceLayerExecutorsLocked();
                slotsChanged = true;
            }

            if (slotsChanged)
            {
                PersistMappingDocument();
            }
        }

        if (slotsChanged)
        {
            Splitter.RefreshAssignedDevices();
        }

        if (e.Action is NotifyCollectionChangedAction.Add
            or NotifyCollectionChangedAction.Remove
            or NotifyCollectionChangedAction.Replace)
        {
            PublishIdleTestFrames(InputStateStore.CreateSnapshot(), _timeProvider.GetTimestamp());
        }

        if (slotsChanged)
        {
            DeviceAssignmentsChanged?.Invoke(this, EventArgs.Empty);
            OnPropertyChanged(nameof(DeviceAssignments));
        }

        HandleIntegrationSlotChange();
        RaiseStateChanged();
    }

    private void OnPresetLoadFailed(object? sender, PresetLoadFailedEventArgs e)
    {
        lock (_sync)
        {
            _lastPresetError = e.IsBackupCreated
                ? "The presets file could not be read; a backup was created and built-in presets were restored."
                : "The presets file could not be read; built-in presets were restored.";
        }

        _logger?.LogError(e.Exception, "Presets file {File} failed to load", PresetManager.PresetsFilePath);
        PresetLoadFailed?.Invoke(this, e);
        OnPropertyChanged(nameof(LastPresetError));
        OnPropertyChanged(nameof(LastError));
        RaiseStateChanged();
    }

    private void OnEmergencyStop(object? sender, EventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        _logger?.LogWarning("Emergency stop gesture (Ctrl+Alt+Delete) detected; stopping emulation");
        try
        {
            if (EmulationManager.IsEmulationStarted)
            {
                EmulationManager.Stop();
            }
        }
        catch (Exception exception)
        {
            _logger?.LogError(exception, "Stopping emulation after the emergency gesture failed");
        }
    }

    private void OnEmulationStateChanged(object? sender, EventArgs e)
    {
        if (EmulationManager.IsEmulationStarted)
        {
            // A recording is only valid while emulation is stopped; refuse to let a capture
            // continue once synthetic outputs may be produced.
            var recordingCancelled = _macroRecorder.IsRecording;
            if (recordingCancelled)
            {
                _macroRecorder.Cancel();
            }

            lock (_mappingSync)
            {
                _macroScheduler.Cancel(null, MacroStopReason.Reset, Math.Max(_timeProvider.GetTimestamp(), _lastAnalogTimestamp));
                _lastMappingSnapshot = null;
                _lastAppliedMacroOverlayVersion = _macroScheduler.OverlayVersion;
            }

            if (recordingCancelled)
            {
                MacroRecordingChanged?.Invoke(this, EventArgs.Empty);
            }

            // Apply mappings once immediately so inputs already held at start-up take effect
            // without waiting for the next physical input change.
            ApplyMappings(InputStateStore.CreateSnapshot());
            lock (_gamepadPassthroughSync)
            {
                if (_gamepadPassthroughEnabled)
                {
                    ApplyGamepadPassthroughLocked();
                }
            }

            EnsureAnalogTimer();
            HandleIntegrationEmulationStarted();
        }
        else
        {
            DisposeAnalogTimer();
            lock (_gamepadPassthroughSync)
            {
                foreach (var passthroughSlot in _gamepadPassthroughSlots)
                {
                    GamepadPassthrough.Release(passthroughSlot.Output);
                }
            }
            try
            {
                lock (_mappingSync)
                {
                    var slot = GetSelectedSlot();
                    if (slot is not null)
                    {
                        _mappingExecutor.Reset(slot.Output, _keyboardOutput);
                    }
                    else
                    {
                        _mappingExecutor.Reset(keyboardOutput: _keyboardOutput);
                    }

                    ResetAllDeviceLayerExecutorsLocked();
                    ResetAnalogLocked(slot, MacroStopReason.EmulationStopped);
                    _lastMappingSnapshot = null;
                    _contextResolution = _contextController.Cancel();
                    _contextSignature = BuildContextSignature(_contextResolution);
                    PublishTestFramesLocked(
                        InputStateStore.CreateSnapshot(),
                        Math.Max(_timeProvider.GetTimestamp(), _lastAnalogTimestamp),
                        selectedSlot: null,
                        baseResult: null,
                        baseMappings: null,
                        layerResults: null);
                }
            }
            catch (Exception exception)
            {
                _logger?.LogDebug(exception, "Releasing visual mapping outputs failed");
            }

            HandleIntegrationEmulationStopped();
        }

        OnPropertyChanged(nameof(IsEmulationStarted));
        if (!EmulationManager.IsEmulationStarted)
        {
            NotifyContextChanged();
        }
        RaiseStateChanged();
    }

    /// <summary>Gets the live circular-motion state for one slot/stick for slot cards.</summary>
    public CircularStickState GetSlotCircularState(uint slotNumber, AnalogStickId stick)
    {
        var slot = FindSlot(slotNumber);
        var isActiveSlot = slot is not null && slot.SlotNumber == SelectedSlot;
        if (isActiveSlot)
        {
            lock (_mappingSync)
            {
                SyncCircularProfileLocked(slot!);
                return _analogRuntime.GetCircularState(stick);
            }
        }

        var settings = ((slot?.Preset as Preset)?.CircularMotion ?? new AnalogCircularMotionProfile()).GetStick(stick);
        var gateOpen = !settings.HasEnableKey;
        var effective = settings.Enabled && gateOpen;
        return new CircularStickState(stick, settings.Enabled, gateOpen, effective, false, false, 0, 0, 0, 0, 0);
    }

    /// <summary>Enables or disables opt-in requested/emitted circular diagnostics.</summary>
    public void SetCircularDiagnosticsEnabled(bool enabled) => _analogRuntime.CircularDiagnosticsEnabled = enabled;

    /// <inheritdoc />
    public bool SubmitPresetAxis(IEmulationSlot slot, uint axis, short value, long timestampTicks)
    {
        if (_disposed || !ReferenceEquals(slot, GetSelectedSlot()))
        {
            return false;
        }

        try
        {
            lock (_mappingSync)
            {
                if (!EmulationManager.IsEmulationStarted)
                {
                    return false;
                }

                var timestamp = Math.Max(timestampTicks, _lastAnalogTimestamp);
                SyncCircularProfileLocked(slot);
                _analogRuntime.SubmitPresetAxis(axis, value, timestamp);
                PublishAnalogLocked(slot, timestamp);
            }

            return true;
        }
        catch (Exception exception)
        {
            _logger?.LogDebug(exception, "Routing a preset axis through the analogue runtime failed");
            return false;
        }
    }

    /// <inheritdoc />
    public bool TriggerPresetFullRotation(
        IEmulationSlot slot,
        AnalogStickId stick,
        FullRotationDirection direction,
        long timestampTicks)
    {
        if (_disposed || !ReferenceEquals(slot, GetSelectedSlot()))
        {
            return false;
        }

        try
        {
            lock (_mappingSync)
            {
                if (!EmulationManager.IsEmulationStarted)
                {
                    return false;
                }

                var timestamp = Math.Max(timestampTicks, _lastAnalogTimestamp);
                SyncCircularProfileLocked(slot);
                _analogRuntime.TriggerFullRotation(stick, direction, timestamp);
                PublishAnalogLocked(slot, timestamp);
            }

            return true;
        }
        catch (Exception exception)
        {
            _logger?.LogDebug(exception, "Routing a preset full-rotation binding failed");
            return false;
        }
    }

    private void SyncCircularProfileLocked(IEmulationSlot slot)
    {
        var profile = (slot.Preset as Preset)?.CircularMotion;
        if (profile is not null)
        {
            _analogRuntime.SetCircularMotionProfile(profile);
        }
    }

    private void CancelAnalogAndCenter(MacroStopReason macroReason = MacroStopReason.ScopeChanged)
    {
        try
        {
            lock (_mappingSync)
            {
                var slot = GetSelectedSlot();
                if (slot is not null)
                {
                    SyncCircularProfileLocked(slot);
                    ResetAnalogLocked(slot, macroReason);
                }
            }
        }
        catch (Exception exception)
        {
            _logger?.LogDebug(exception, "Cancelling analogue motion failed");
        }
    }

    private void OnInputDeviceChanged(object? sender, InputDeviceChangedEventArgs e)
    {
        if (_disposed || !e.IsRemoved || !EmulationManager.IsEmulationStarted)
        {
            return;
        }

        var slot = GetSelectedSlot();
        if (slot is null)
        {
            return;
        }

        var matches = EmulationManager.Slots.Any(candidate =>
            (candidate.Keyboard is not null && candidate.Keyboard.Match(e.ChangedDevice))
            || (candidate.Mouse is not null && candidate.Mouse.Match(e.ChangedDevice))
            || Volatile.Read(ref _deviceRoutingSnapshot).Find(
                candidate.SlotNumber,
                DeviceAssignmentIdentity.GetDeviceKey(e.ChangedDevice)) is not null);
        if (matches)
        {
            CancelAnalogAndCenter(MacroStopReason.DeviceRemoved);
        }
    }

    private void OnInputActivity(object? sender, InputEventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        if (_timeline.IsRecording)
        {
            try
            {
                var eventTimestamp = e.Timestamp > 0 ? e.Timestamp : _timeProvider.GetTimestamp();
                if (e.InputDevice is Mouse timelineMouse)
                {
                    var mouseSemantic = MouseControls.SemanticFromInputKey(e.Key);
                    if (MouseControls.TryGetBySemantic(mouseSemantic, out _))
                    {
                        _timeline.TryRecord(new TimelineEvent(
                            0,
                            eventTimestamp,
                            TimelineCategory.Input,
                            $"{timelineMouse.FriendlyName} [{MouseControls.GetDeviceKey(timelineMouse)}]",
                            mouseSemantic ?? e.Key.ToString(),
                            string.Empty,
                            string.Empty,
                            e.IsDown ? "Pressed" : "Released"));
                    }
                }
                else
                {
                    _timeline.TryRecord(new TimelineEvent(
                        0,
                        eventTimestamp,
                        TimelineCategory.Input,
                        $"{e.InputDevice.FriendlyName} [{e.InputDevice.DeviceID}]",
                        e.Key.ToString(),
                        string.Empty,
                        string.Empty,
                        e.IsDown ? "Pressed" : "Released"));
                }
            }
            catch (Exception exception)
            {
                _logger?.LogDebug(exception, "Recording an input timeline event failed");
            }
        }

        if (e.InputDevice is Mouse mouse)
        {
            // Mouse buttons and wheel steps are discrete controls keyed by stable per-mouse
            // identity. Relative movement pseudo-events are ignored here; movement uses the
            // dedicated MouseMovement channel.
            var semantic = MouseControls.SemanticFromInputKey(e.Key);
            if (!MouseControls.TryGetBySemantic(semantic, out _))
            {
                return;
            }

            if (_macroRecorder.IsRecording && IsMouseInRecordingScope(mouse))
            {
                var recordTimestamp = e.Timestamp > 0 ? e.Timestamp : _timeProvider.GetTimestamp();
                _macroRecorder.RecordMouseButton(e.Key, e.IsDown, recordTimestamp);
            }

            var mouseId = MouseControls.ButtonSource(e.Key, MouseControls.GetStateDeviceId(mouse));
            InputStateStore.UpdateMouse(
                mouseId,
                e.IsDown,
                timestampTicks: e.Timestamp > 0 ? e.Timestamp : _timeProvider.GetTimestamp());
            return;
        }

        if (_macroRecorder.IsRecording
            && MacroInputKeys.IsKeyboardKey(e.Key)
            && IsKeyboardInRecordingScope(e.InputDevice))
        {
            var recordTimestamp = e.Timestamp > 0 ? e.Timestamp : _timeProvider.GetTimestamp();
            _macroRecorder.RecordKey(e.Key, e.IsDown, recordTimestamp);
        }

        if (EmulationManager.IsEmulationStarted)
        {
            try
            {
                lock (_mappingSync)
                {
                    var slot = GetSelectedSlot();
                    if (slot is not null)
                    {
                        SyncCircularProfileLocked(slot);
                        var eventTimestamp = e.Timestamp > 0 ? e.Timestamp : _timeProvider.GetTimestamp();
                        var timestamp = Math.Max(eventTimestamp, _lastAnalogTimestamp);
                        _analogRuntime.SetPhysicalKeyState(e.Key, e.IsDown, timestamp);
                        var playbackEvents = new List<TrajectoryPlaybackEvent>();
                        playbackEvents.AddRange(_trajectoryPlayback.Update(timestamp));
                        playbackEvents.AddRange(
                            _trajectoryPlayback.HandleKey(GetProfileTrajectoriesLocked(), e.Key, e.IsDown, timestamp));
                        if (playbackEvents.Count > 0)
                        {
                            ApplyTrajectoryEventsLocked(playbackEvents, timestamp);
                        }

                        var macroEvents = _macroRecorder.IsRecording
                            ? Array.Empty<MacroSchedulerEvent>()
                            : _macroScheduler.HandleKey(GetScopedMacrosLocked(), e.Key, e.IsDown, timestamp);

                        PublishAnalogLocked(slot, timestamp);
                        RaiseTrajectoryPlaybackChangedIfAnyLocked(playbackEvents);
                        RaiseMacroRunChangedIfAny(macroEvents);
                    }
                }
            }
            catch (Exception exception)
            {
                _logger?.LogDebug(exception, "Updating circular enable key state failed");
            }
        }

        var physicalId = new PhysicalInputId(
            DeviceAssignmentIdentity.GetStateDeviceId(e.InputDevice),
            InputKind.Key,
            (int)e.Key,
            semanticId: $"Key.{e.Key}");
        InputStateStore.UpdateKeyboard(
            physicalId,
            e.IsDown,
            timestampTicks: e.Timestamp > 0 ? e.Timestamp : _timeProvider.GetTimestamp());
    }

    private void OnMouseMovement(object? sender, MouseMovementEventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        var observedTimestamp = e.TimestampTicks > 0
            ? e.TimestampTicks
            : _timeProvider.GetTimestamp();
        // Raw input devices can report zero-delta movement packets (for example when a mouse
        // is polled without moving). Live observers still see them, but timelines and macro
        // recordings should not be polluted with "dx=0 dy=0" entries.
        var hasMovementDelta = e.DeltaX != 0 || e.DeltaY != 0;
        if (_timeline.IsRecording && hasMovementDelta)
        {
            _timeline.TryRecord(new TimelineEvent(
                0,
                observedTimestamp,
                TimelineCategory.MouseMovement,
                $"{e.InputDevice.FriendlyName} [{MouseControls.GetDeviceKey(e.InputDevice)}]",
                "Relative movement",
                string.Empty,
                string.Empty,
                $"dx={e.DeltaX.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)} " +
                $"dy={e.DeltaY.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)}"));
        }

        MouseMovementObserved?.Invoke(
            this,
            new MouseMovementObservedEventArgs(
                MouseControls.GetDeviceKey(e.InputDevice),
                e.DeltaX,
                e.DeltaY,
                observedTimestamp));

        if (hasMovementDelta && _macroRecorder.IsRecording && IsMouseInRecordingScope(e.InputDevice))
        {
            _macroRecorder.RecordMouseMovement(e.DeltaX, e.DeltaY, observedTimestamp);
        }

        if (!EmulationManager.IsEmulationStarted)
        {
            return;
        }

        var slot = GetSelectedSlot();
        if (slot is null)
        {
            return;
        }

        var mouseBindings = Volatile.Read(ref _deviceRoutingSnapshot).GetSlotDevices(slot.SlotNumber)
            .Where(device => device.Kind == InputDeviceKind.Mouse)
            .ToList();
        if (mouseBindings.Count > 0)
        {
            var key = DeviceAssignmentIdentity.GetDeviceKey(e.InputDevice);
            var binding = mouseBindings.FirstOrDefault(device =>
                string.Equals(device.DeviceKey, key, StringComparison.OrdinalIgnoreCase));
            if (binding is null || !binding.Enabled)
            {
                return;
            }
        }
        else if (slot.Mouse.DeviceID != 0 && !slot.Mouse.Match(e.InputDevice))
        {
            return;
        }

        var eventTimestamp = e.TimestampTicks > 0
            ? e.TimestampTicks
            : _timeProvider.GetTimestamp();
        lock (_mouseAccumSync)
        {
            // Bound the coalesced backlog so a stalled consumer can never accumulate an
            // unbounded pending delta; the processor clamps output regardless.
            _pendingMouseX = Math.Clamp(_pendingMouseX + e.DeltaX, -100_000, 100_000);
            _pendingMouseY = Math.Clamp(_pendingMouseY + e.DeltaY, -100_000, 100_000);
            _pendingMouseTimestamp = Math.Max(_pendingMouseTimestamp, eventTimestamp);
            _pendingMouseKey = MouseControls.GetDeviceKey(e.InputDevice);
        }

        // Never block the capture thread on the mapping lock: flush immediately when the
        // lock is free, otherwise TickAnalog / ApplyMappings drains the coalesced delta.
        if (EmulationManager.IsEmulationStarted)
        {
            TryFlushPendingMouse();
        }
    }

    private void TryFlushPendingMouse()
    {
        if (!Monitor.TryEnter(_mappingSync))
        {
            return;
        }

        try
        {
            if (_disposed || !EmulationManager.IsEmulationStarted)
            {
                return;
            }

            var slot = GetSelectedSlot();
            if (slot is null)
            {
                return;
            }

            var timestamp = Math.Max(_timeProvider.GetTimestamp(), _lastAnalogTimestamp);
            timestamp = FlushPendingMouseLocked(timestamp);
            PublishAnalogLocked(slot, timestamp);
        }
        catch (Exception exception)
        {
            _logger?.LogDebug(exception, "Processing mouse movement for analogue stick mapping failed");
        }
        finally
        {
            Monitor.Exit(_mappingSync);
        }
    }

    private long FlushPendingMouseLocked(long timestamp)
    {
        double deltaX;
        double deltaY;
        long eventTimestamp;
        string? key;
        lock (_mouseAccumSync)
        {
            deltaX = _pendingMouseX;
            deltaY = _pendingMouseY;
            eventTimestamp = _pendingMouseTimestamp;
            key = _pendingMouseKey;
            _pendingMouseX = 0;
            _pendingMouseY = 0;
            _pendingMouseTimestamp = 0;
        }

        if (deltaX == 0 && deltaY == 0)
        {
            return timestamp;
        }

        var effectiveTimestamp = Math.Max(timestamp, eventTimestamp);
        _analogRuntime.ProcessMouseMovement(key, deltaX, deltaY, effectiveTimestamp);
        return effectiveTimestamp;
    }

    private void PublishAnalogLocked(IEmulationSlot slot, long timestamp)
    {
        SyncCircularProfileLocked(slot);
        var frame = _analogRuntime.Update(timestamp);
        _analogRuntime.Publish(slot.Output, frame);
        _lastAnalogTimestamp = timestamp;
        RecordTimelineAnalogLocked(frame, timestamp);
    }

    private void ResetAnalogLocked(
        IEmulationSlot? slot,
        MacroStopReason macroReason = MacroStopReason.Reset,
        bool raiseMacroEvents = true)
    {
        lock (_mouseAccumSync)
        {
            _pendingMouseX = 0;
            _pendingMouseY = 0;
            _pendingMouseTimestamp = 0;
            _pendingMouseKey = null;
        }

        var macroTimestamp = Math.Max(_timeProvider.GetTimestamp(), _lastAnalogTimestamp);
        var macroEvents = _macroScheduler.Cancel(null, macroReason, macroTimestamp);
        var playbackEvents = _trajectoryPlayback.Cancel(null, TrajectoryStopReason.Reset, _lastAnalogTimestamp);
        _analogRuntime.Reset();
        _lastAnalogTimestamp = 0;
        ResetTimelineTrackingLocked();
        if (slot is not null)
        {
            _analogRuntime.Publish(slot.Output, _analogRuntime.LastFrame);
        }

        RaiseTrajectoryPlaybackChangedIfAnyLocked(playbackEvents);
        if (raiseMacroEvents)
        {
            RaiseMacroRunChangedIfAny(macroEvents);
        }
    }

    private IEmulationSlot? GetSelectedSlot() =>
        FindSlot(SelectedSlot) ?? EmulationManager.Slots.FirstOrDefault();

    internal Task PendingIntegrationEnableTask => Volatile.Read(ref _pendingIntegrationEnable) ?? Task.CompletedTask;

    internal Task PendingIntegrationDisableTask => Volatile.Read(ref _pendingIntegrationDisable) ?? Task.CompletedTask;

    private enum IntegrationApplyMode
    {
        FullPad,
        AnalogRight,
    }

    private readonly record struct AppliedIntegrationState(IntegrationApplyMode Mode, uint Slot);

    private static string IntegrationContributor(string clientId) =>
        ControllerOutputService.IntegrationContributorPrefix + clientId;

    private async Task<bool> TryEnableIntegrationBridgeAsync(CancellationToken cancellationToken)
    {
        await _integrationLifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_disposed)
            {
                return false;
            }

            // The fast path requires the host flag and the bridge to agree: a bridge that
            // disabled itself (transport fault) must be restarted, not reported as enabled.
            bool alreadyEnabled;
            bool reconciled = false;
            lock (_integrationSync)
            {
                alreadyEnabled = _integrationBridgeEnabled && _integrations.IsEnabled;
                if (!alreadyEnabled && _integrationBridgeEnabled)
                {
                    reconciled = ReconcileIntegrationBridgeDisabledLocked();
                }
            }

            if (alreadyEnabled)
            {
                return true;
            }

            if (reconciled)
            {
                RaiseIntegrationBridgePropertiesChanged();
            }

            if (!TryLatchIntegrationSlot(out var latched))
            {
                return false;
            }

            return await EnableIntegrationBridgeCoreAsync(latched, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _integrationLifecycleGate.Release();
        }
    }

    private bool TryLatchIntegrationSlot(out uint slot)
    {
        slot = 0;
        lock (_integrationSync)
        {
            if (_disposed || _integrationBridgeEnabled || _integrationLatchedSlot is not null)
            {
                return false;
            }

            if (_translationPaused || !EmulationManager.IsEmulationStarted)
            {
                return false;
            }

            uint selected;
            lock (_mappingSync)
            {
                selected = _selectedSlot;
                if (FindSlot(selected) is null)
                {
                    return false;
                }
            }

            _integrationLatchedSlot = selected;
            _integrationBridgeEnabled = true;
            // Until the bridge commits, IsEnabled is false while the transport starts. This
            // flag keeps a bridge Changed raised in that window from clearing the latch; the
            // enable itself decides whether the latch survives once EnableAsync returns.
            _integrationEnableInFlight = true;
            slot = selected;
            return true;
        }
    }

    private async Task<bool> EnableIntegrationBridgeCoreAsync(
        uint latchedSlot,
        CancellationToken cancellationToken)
    {
        var committed = false;
        try
        {
            RaiseIntegrationBridgePropertiesChanged();

            try
            {
                await _integrations.EnableAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                _logger?.LogWarning(exception, "Enabling the integrations bridge failed");
            }

            // The enable only commits when the bridge started and every precondition the latch
            // was taken under still holds. A Changed raised while the bridge was starting
            // (translation paused, emulation stopped, target process changed) and a slot change
            // are both suppressed from clearing the latch by _integrationEnableInFlight, so
            // the decision is made here instead of trusting IsEnabled alone. IsEnabled is read
            // in the same _integrationSync hold that clears the in-flight flag: a fault landing
            // after this hold raises Changed with the flag already false, so
            // OnIntegrationsChanged reconciles it; a fault landing before the read fails the
            // commit. _translationPaused is volatile; an emulation stop writes
            // IsEmulationStarted before raising EmulationStopped, whose host handler
            // (OnEmulationStateChanged -> HandleIntegrationEmulationStopped) takes
            // _integrationSync before notifying the bridge, so this lock orders the
            // validation read with the stop.
            bool valid;
            bool bridgeEnabled;
            lock (_integrationSync)
            {
                valid = _integrationBridgeEnabled
                    && _integrationLatchedSlot == latchedSlot
                    && !_translationPaused
                    && EmulationManager.IsEmulationStarted;
                if (valid)
                {
                    lock (_mappingSync)
                    {
                        valid = _selectedSlot == latchedSlot && FindSlot(latchedSlot) is not null;
                    }
                }

                bridgeEnabled = _integrations.IsEnabled;
                if (valid && bridgeEnabled)
                {
                    _integrationEnableInFlight = false;
                    committed = true;
                }
            }

            if (committed)
            {
                return true;
            }

            // Roll back outside the host locks; the lifecycle gate is still held so no other
            // enable/disable can interleave with the bridge teardown.
            if (_integrations.IsEnabled)
            {
                try
                {
                    await _integrations.DisableAsync().ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    _logger?.LogWarning(exception, "Rolling back the integrations bridge after a failed enable failed");
                }
            }

            // Roll back only the latch this enable set: a slot invalidation or an explicit
            // disable may have replaced or cleared it while the bridge was starting.
            var changed = false;
            lock (_integrationSync)
            {
                if (_integrationLatchedSlot == latchedSlot)
                {
                    ReleaseAllIntegrationStateLocked(publishAnalog: true);
                    _integrationLatchedSlot = null;
                    _integrationBridgeEnabled = false;
                    changed = true;
                }
            }

            if (changed)
            {
                RaiseIntegrationBridgePropertiesChanged();
            }

            return false;
        }
        finally
        {
            if (!committed)
            {
                // Clear the in-flight flag and reconcile once more: a fault raised in the
                // commit tail (while the flag was still set) suppressed OnIntegrationsChanged,
                // so it is picked up here instead of leaving the host flag claiming an enable
                // the bridge has dropped. The committed path cleared the flag in its own lock
                // hold, so a fault after that point reaches OnIntegrationsChanged normally.
                var reconciled = false;
                lock (_integrationSync)
                {
                    _integrationEnableInFlight = false;
                    reconciled = ReconcileIntegrationBridgeDisabledLocked();
                }

                if (reconciled)
                {
                    RaiseIntegrationBridgePropertiesChanged();
                }
            }
        }
    }

    private async Task AutoStartIntegrationBridgeAsync()
    {
        try
        {
            await _integrationLifecycleGate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_disposed || !EmulationManager.IsEmulationStarted)
                {
                    return;
                }

                bool autoStart;
                string targetProcess;
                bool alreadyEnabled;
                lock (_integrationSync)
                {
                    autoStart = _integrationsAutoStart;
                    targetProcess = _integrationsTargetProcess;
                    alreadyEnabled = _integrationBridgeEnabled && _integrations.IsEnabled;
                }

                if (!autoStart || string.IsNullOrWhiteSpace(targetProcess) || alreadyEnabled)
                {
                    return;
                }

                if (!TryLatchIntegrationSlot(out var latched))
                {
                    return;
                }

                await EnableIntegrationBridgeCoreAsync(latched, CancellationToken.None).ConfigureAwait(false);
            }
            finally
            {
                _integrationLifecycleGate.Release();
            }
        }
        catch (Exception exception)
        {
            _logger?.LogWarning(exception, "Auto-starting the integrations bridge failed");
        }
    }

    private async Task DisableIntegrationBridgeAsync()
    {
        await _integrationLifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            bool changed;
            lock (_integrationSync)
            {
                changed = ClearIntegrationBridgeStateLocked();
            }

            if (changed)
            {
                RaiseIntegrationBridgePropertiesChanged();
            }

            try
            {
                await _integrations.DisableAsync().ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                _logger?.LogWarning(exception, "Disabling the integrations bridge failed");
            }
        }
        finally
        {
            _integrationLifecycleGate.Release();
        }
    }

    /// <summary>
    /// Releases every contributed state and clears the host latch and flag. Caller must hold
    /// <see cref="_integrationSync"/>. Returns true when anything was set.
    /// </summary>
    private bool ClearIntegrationBridgeStateLocked()
    {
        var changed = _integrationBridgeEnabled
            || _integrationLatchedSlot is not null
            || _integrationApplied.Count > 0
            || _integrationAnalogRightOwner is not null;
        ReleaseAllIntegrationStateLocked(publishAnalog: true);
        _integrationLatchedSlot = null;
        _integrationBridgeEnabled = false;
        return changed;
    }

    /// <summary>
    /// Reconciles a host flag that still claims an enable after the bridge disabled itself.
    /// Caller must hold <see cref="_integrationSync"/>; the bridge lock is taken inside it,
    /// which is safe because the bridge never calls into the host while holding that lock.
    /// </summary>
    private bool ReconcileIntegrationBridgeDisabledLocked()
    {
        // A host-initiated enable is still starting the bridge: IsEnabled stays false until
        // EnableAsync commits, so a Changed raised in that window (NotifyHostStateChanged,
        // SetTargetProcess) must not clear the latch out from under the in-flight enable.
        // EnableIntegrationBridgeCoreAsync re-checks the host state after EnableAsync returns.
        if (_integrationEnableInFlight)
        {
            return false;
        }

        if (!_integrationBridgeEnabled || _integrations.IsEnabled)
        {
            return false;
        }

        return ClearIntegrationBridgeStateLocked();
    }

    private void RaiseIntegrationBridgePropertiesChanged()
    {
        // PropertyChanged subscribers are external code: a throwing handler must not abort a
        // state transition that has already been applied, or strand an enable latch before the
        // bridge starts. Each notification is isolated and the failure is only logged.
        try
        {
            OnPropertyChanged(nameof(IsIntegrationBridgeEnabled));
        }
        catch (Exception exception)
        {
            _logger?.LogDebug(exception, "Notifying IsIntegrationBridgeEnabled subscribers failed");
        }

        try
        {
            OnPropertyChanged(nameof(IntegrationLatchedSlot));
        }
        catch (Exception exception)
        {
            _logger?.LogDebug(exception, "Notifying IntegrationLatchedSlot subscribers failed");
        }
    }

    private void HandleIntegrationSlotChange()
    {
        bool changed;
        lock (_integrationSync)
        {
            changed = ClearIntegrationBridgeStateLocked();
        }

        if (changed)
        {
            RaiseIntegrationBridgePropertiesChanged();
        }

        _integrations.NotifyHostStateChanged();

        // Queued on the lifecycle gate rather than fired blind: an enable that runs after the
        // invalidation either completes first and is undone by the queued disable, or runs
        // after it and the disable sees the host re-enabled and leaves the bridge alone.
        _pendingIntegrationDisable = DisableIntegrationBridgeAfterSlotChangeAsync();
    }

    private async Task DisableIntegrationBridgeAfterSlotChangeAsync()
    {
        await _integrationLifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            bool reenabled;
            lock (_integrationSync)
            {
                reenabled = _integrationBridgeEnabled;
            }

            // A re-enable latched after the slot change already restarted or kept the bridge;
            // disabling here would leave the host flag and the bridge disagreeing.
            if (reenabled)
            {
                return;
            }

            try
            {
                await _integrations.DisableAsync().ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                _logger?.LogWarning(exception, "Disabling the integrations bridge after a slot change failed");
            }
        }
        finally
        {
            _integrationLifecycleGate.Release();
        }
    }

    private void HandleIntegrationEmulationStarted()
    {
        _integrations.NotifyHostStateChanged();
        if (_disposed)
        {
            return;
        }

        bool autoStart;
        string targetProcess;
        lock (_integrationSync)
        {
            autoStart = _integrationsAutoStart;
            targetProcess = _integrationsTargetProcess;
        }

        if (!autoStart || string.IsNullOrWhiteSpace(targetProcess))
        {
            return;
        }

        _pendingIntegrationEnable = AutoStartIntegrationBridgeAsync();
    }

    // Runs synchronously on the bridge's Changed-raising thread. It must never take
    // _integrationLifecycleGate: enable/disable hold that gate while the bridge raises Changed.
    private void OnIntegrationsChanged(object? sender, EventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        bool changed;
        lock (_integrationSync)
        {
            changed = ReconcileIntegrationBridgeDisabledLocked();
        }

        if (changed)
        {
            RaiseIntegrationBridgePropertiesChanged();
        }
    }

    private void HandleIntegrationEmulationStopped()
    {
        lock (_integrationSync)
        {
            ReleaseAllIntegrationStateLocked(publishAnalog: false);
        }

        _integrations.NotifyHostStateChanged();
    }

    private void DisposeIntegrationBridge()
    {
        // Unsubscribed before the bridge is disposed so its disposal Changed notification
        // cannot reach a host that is already tearing down.
        try
        {
            _integrations.Changed -= OnIntegrationsChanged;
        }
        catch (Exception exception)
        {
            _logger?.LogDebug(exception, "Unsubscribing from the integrations bridge failed");
        }

        try
        {
            lock (_integrationSync)
            {
                ReleaseAllIntegrationStateLocked(publishAnalog: false);
                _integrationLatchedSlot = null;
                _integrationBridgeEnabled = false;
            }
        }
        catch (Exception exception)
        {
            _logger?.LogDebug(exception, "Releasing integration host state during shutdown failed");
        }
        finally
        {
            // The bridge is always disposed, even when releasing host state failed; otherwise
            // the transport listener and timers would outlive the host.
            try
            {
                _integrations.Dispose();
            }
            catch (Exception exception)
            {
                _logger?.LogDebug(exception, "Disposing the integrations bridge failed");
            }
        }
    }

    private IntegrationApplyResult ApplyFullPadLocked(
        string clientId,
        uint latchedSlot,
        IEmulationSlot slot,
        IReadOnlyDictionary<string, double> controls)
    {
        var readings = new List<GamepadInputReading>(controls.Count);
        foreach (var pair in controls)
        {
            if (!IntegrationControls.TryGetControlKind(pair.Key, out var kind))
            {
                continue;
            }

            var value = pair.Value;
            if (!double.IsFinite(value))
            {
                return IntegrationApplyResult.Fail(ErrorCodes.InvalidState, "control value is not finite.");
            }

            var (inputKind, pressed) = kind switch
            {
                ControlKind.Button => (InputKind.Button, value >= 0.5),
                ControlKind.DPad => (InputKind.Hat, value >= 0.5),
                ControlKind.Trigger => (InputKind.Trigger, value > 0.0),
                _ => (InputKind.Axis, false),
            };
            readings.Add(new GamepadInputReading(
                new PhysicalInputId("integration", inputKind, 0, pair.Key),
                pressed,
                value));
        }

        // Full-pad and analog-right ownership are mutually exclusive across clients. The check
        // runs before any mutation so a refused apply leaves the caller's and the other
        // client's state intact. A client switching from its own analog-right state to
        // full-pad is allowed and releases its own analog contribution below.
        if (_integrationAnalogRightOwner is { } analogOwner
            && !string.Equals(analogOwner, clientId, StringComparison.Ordinal))
        {
            return IntegrationApplyResult.Fail(
                ErrorCodes.AnalogRightBusy,
                "the right stick is currently owned by another integration client.");
        }

        // The frame is validated before the previous contribution is released so a refused
        // frame leaves the state the host already holds intact. Release and apply happen
        // under the mapping lock so a concurrent slot replacement cannot detach the output
        // between the two. A client that already holds FullPad replaces its own contributor
        // in place: releasing it first would push one neutral frame to the virtual controller
        // on every state.set. Only a mode switch (analog-right to full-pad) releases first.
        var wasFullPad = _integrationApplied.TryGetValue(clientId, out var previous)
            && previous.Mode == IntegrationApplyMode.FullPad
            && !string.Equals(_integrationAnalogRightOwner, clientId, StringComparison.Ordinal);
        lock (_mappingSync)
        {
            if (!wasFullPad)
            {
                ReleaseClientStateLocked(clientId, publishAnalog: true);
            }

            GamepadPassthrough.Apply(slot.Output, IntegrationContributor(clientId), readings);
        }

        _integrationApplied[clientId] = new AppliedIntegrationState(IntegrationApplyMode.FullPad, latchedSlot);
        return IntegrationApplyResult.Ok;
    }

    private IntegrationApplyResult ApplyAnalogRightLocked(
        string clientId,
        uint latchedSlot,
        IReadOnlyDictionary<string, double> controls)
    {
        if (_integrationAnalogRightOwner is { } owner
            && !string.Equals(owner, clientId, StringComparison.Ordinal))
        {
            return IntegrationApplyResult.Fail(
                ErrorCodes.AnalogRightBusy,
                "the right stick is currently owned by another integration client.");
        }

        // A full-pad contributor owns the right stick as part of the whole pad, so analog-right
        // cannot be applied while another client holds FullPad. The check runs before any
        // mutation; the same client switching from FullPad to analog-right is allowed below.
        foreach (var pair in _integrationApplied)
        {
            if (!string.Equals(pair.Key, clientId, StringComparison.Ordinal)
                && pair.Value.Mode == IntegrationApplyMode.FullPad)
            {
                return IntegrationApplyResult.Fail(
                    ErrorCodes.AnalogRightBusy,
                    "a full-pad integration client is active; the right stick is unavailable.");
            }
        }

        var x = controls.TryGetValue(Pad.RightStickX, out var rawX) ? rawX : 0.0;
        var y = controls.TryGetValue(Pad.RightStickY, out var rawY) ? rawY : 0.0;
        if (!double.IsFinite(x) || !double.IsFinite(y))
        {
            return IntegrationApplyResult.Fail(ErrorCodes.InvalidState, "control value is not finite.");
        }

        // Switching from full-pad to analog-right releases the full-pad contributor first.
        if (_integrationApplied.TryGetValue(clientId, out var previous)
            && previous.Mode == IntegrationApplyMode.FullPad)
        {
            ReleaseClientStateLocked(clientId, publishAnalog: false);
        }

        lock (_mappingSync)
        {
            var timestamp = Math.Max(_timeProvider.GetTimestamp(), _lastAnalogTimestamp);
            _analogRuntime.SubmitSource(
                AnalogStickId.Right,
                AnalogSourceKind.External,
                x,
                y,
                active: true,
                timestamp);
            PublishIntegrationAnalogLocked(timestamp);
        }

        _integrationAnalogRightOwner = clientId;
        _integrationApplied[clientId] = new AppliedIntegrationState(IntegrationApplyMode.AnalogRight, latchedSlot);
        return IntegrationApplyResult.Ok;
    }

    private void PublishIntegrationAnalogLocked(long timestamp)
    {
        if (!EmulationManager.IsEmulationStarted || _translationPaused)
        {
            return;
        }

        var slot = _integrationLatchedSlot is uint latched ? FindSlotForIntegration(latched) : null;
        if (slot is null)
        {
            return;
        }

        timestamp = Math.Max(timestamp, _lastAnalogTimestamp);
        PublishAnalogLocked(slot, timestamp);
    }

    /// <summary>
    /// Resolves a slot for the integration paths. The slot collection can be mutated on the
    /// host thread while a bridge worker applies or releases state, so the lookup is taken
    /// under <see cref="_mappingSync"/>; the lock is reentrant for callers that already hold it.
    /// </summary>
    private IEmulationSlot? FindSlotForIntegration(uint slotNumber)
    {
        lock (_mappingSync)
        {
            return FindSlot(slotNumber);
        }
    }

    private bool ReleaseClientStateLocked(string clientId, bool publishAnalog)
    {
        var held = false;
        if (_integrationApplied.TryGetValue(clientId, out var applied))
        {
            held = true;
            if (applied.Mode == IntegrationApplyMode.FullPad)
            {
                // The slot is resolved before the entry is removed: a lookup that faults
                // leaves the entry in place so a later release can still undo the hold.
                if (FindSlotForIntegration(applied.Slot) is { } slot)
                {
                    GamepadPassthrough.Release(slot.Output, IntegrationContributor(clientId));
                }
            }

            _integrationApplied.Remove(clientId);
        }

        if (string.Equals(_integrationAnalogRightOwner, clientId, StringComparison.Ordinal))
        {
            _integrationAnalogRightOwner = null;
            ReleaseAnalogRightLocked(publishAnalog);
            held = true;
        }

        return held;
    }

    private bool ReleaseAllIntegrationStateLocked(bool publishAnalog)
    {
        var held = false;
        if (_integrationApplied.Count > 0)
        {
            var entries = _integrationApplied.ToArray();
            foreach (var pair in entries)
            {
                held = true;
                if (pair.Value.Mode == IntegrationApplyMode.FullPad
                    && FindSlotForIntegration(pair.Value.Slot) is { } slot)
                {
                    GamepadPassthrough.Release(slot.Output, IntegrationContributor(pair.Key));
                }

                // Removed per entry after its release so a fault leaves the remaining
                // entries reachable for a later release.
                _integrationApplied.Remove(pair.Key);
            }
        }

        if (_integrationAnalogRightOwner is not null)
        {
            _integrationAnalogRightOwner = null;
            ReleaseAnalogRightLocked(publishAnalog);
            held = true;
        }

        return held;
    }

    private void ReleaseAnalogRightLocked(bool publishAnalog)
    {
        lock (_mappingSync)
        {
            var timestamp = Math.Max(_timeProvider.GetTimestamp(), _lastAnalogTimestamp);
            _analogRuntime.SubmitSource(
                AnalogStickId.Right,
                AnalogSourceKind.External,
                0.0,
                0.0,
                active: false,
                timestamp);
            if (publishAnalog)
            {
                PublishIntegrationAnalogLocked(timestamp);
            }
        }
    }

    private InputSnapshot FilterSnapshotForSlot(IEmulationSlot slot, InputSnapshot snapshot)
    {
        var routing = Volatile.Read(ref _deviceRoutingSnapshot);
        var keyboardBindings = routing.Slots
            .Where(entry => entry.SlotNumber == slot.SlotNumber)
            .SelectMany(entry => entry.Devices)
            .Where(device => device.Kind == InputDeviceKind.Keyboard)
            .ToList();
        var mouseBindings = routing.Slots
            .Where(entry => entry.SlotNumber == slot.SlotNumber)
            .SelectMany(entry => entry.Devices)
            .Where(device => device.Kind == InputDeviceKind.Mouse)
            .ToList();

        var filterKeyboard = keyboardBindings.Count > 0;
        var slotMouse = slot.Mouse;
        var filterMouseByLegacy = mouseBindings.Count == 0 && slotMouse is not null && slotMouse.DeviceID != 0;
        if (!filterKeyboard && !filterMouseByLegacy && mouseBindings.Count == 0)
        {
            return snapshot;
        }

        var keyboard = snapshot.KeyboardState;
        if (filterKeyboard)
        {
            var enabledKeyboard = keyboardBindings.Where(device => device.Enabled).ToList();
            var filteredKeyboard = new Dictionary<PhysicalInputId, InputValue>();
            foreach (var pair in snapshot.KeyboardState)
            {
                if (enabledKeyboard.Any(binding =>
                        DeviceAssignmentIdentity.MatchesStateDeviceId(
                            InputDeviceKind.Keyboard,
                            binding.DeviceKey,
                            pair.Key.DeviceId)))
                {
                    filteredKeyboard[pair.Key] = pair.Value;
                }
            }

            keyboard = filteredKeyboard;
        }

        IReadOnlyDictionary<PhysicalInputId, InputValue> mouse = snapshot.MouseState;
        if (mouseBindings.Count > 0)
        {
            var enabledMouse = mouseBindings.Where(device => device.Enabled).ToList();
            var filteredMouse = new Dictionary<PhysicalInputId, InputValue>();
            foreach (var pair in snapshot.MouseState)
            {
                if (enabledMouse.Any(binding =>
                        string.Equals(binding.DeviceKey, pair.Key.DeviceId, StringComparison.OrdinalIgnoreCase)))
                {
                    filteredMouse[pair.Key] = pair.Value;
                }
            }

            mouse = filteredMouse;
        }
        else if (filterMouseByLegacy)
        {
            var allowed = MouseControls.GetStateDeviceId(slotMouse!);
            var filteredMouse = new Dictionary<PhysicalInputId, InputValue>();
            foreach (var pair in snapshot.MouseState)
            {
                if (string.Equals(pair.Key.DeviceId, allowed, StringComparison.OrdinalIgnoreCase))
                {
                    filteredMouse[pair.Key] = pair.Value;
                }
            }

            mouse = filteredMouse;
        }

        return new InputSnapshot(keyboard, snapshot.GamepadState, snapshot.TimestampTicks, mouse);
    }

    private void OnGamepadSnapshot(object? sender, GamepadInputSnapshotEventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            if (e.Snapshot.IsConnected)
            {
                InputStateStore.ApplyGamepadSnapshot(e.Snapshot.DeviceId, e.Snapshot.Readings);
            }
            else
            {
                InputStateStore.ClearDevice(e.Snapshot.DeviceId);
            }

            lock (_gamepadPassthroughSync)
            {
                _lastGamepadSnapshot = e.Snapshot;
                if (_gamepadPassthroughEnabled)
                {
                    ApplyGamepadPassthroughLocked();
                }
            }
        }
        catch (Exception exception)
        {
            _logger?.LogWarning(exception, "Applying physical gamepad passthrough failed; releasing passthrough controls");
            lock (_gamepadPassthroughSync)
            {
                foreach (var passthroughSlot in _gamepadPassthroughSlots)
                {
                    GamepadPassthrough.Release(passthroughSlot.Output);
                }
            }
        }
    }

    private void OnInputStateChanged(object? sender, InputSnapshot snapshot)
    {
        ApplyMappings(snapshot);
    }

    private void ApplyMappings(InputSnapshot snapshot) =>
        ApplyMappingsLocked(snapshot, explicitTimestamp: null);

    private void ApplyMappingsLocked(InputSnapshot snapshot, long? explicitTimestamp)
    {
        if (_disposed)
        {
            return;
        }

        if (!EmulationManager.IsEmulationStarted)
        {
            PublishIdleTestFrames(snapshot, explicitTimestamp);
            return;
        }

        try
        {
            lock (_mappingSync)
            {
                var slot = GetSelectedSlot();
                if (slot is null)
                {
                    return;
                }

                var timestamp = Math.Max(
                    explicitTimestamp
                        ?? (snapshot.TimestampTicks > 0 ? snapshot.TimestampTicks : _timeProvider.GetTimestamp()),
                    _lastAnalogTimestamp);
                timestamp = FlushPendingMouseLocked(timestamp);
                _lastMappingSnapshot = snapshot;
                SyncCircularProfileLocked(slot);
                var merged = MergeMacroOverlayLocked(slot, snapshot);
                var heldKeys = ExtractHeldKeys(merged);
                var states = MappingApplicationStates.None;
                if (EmulationManager.IsEmulationStarted)
                {
                    states |= MappingApplicationStates.EmulationRunning;
                }

                if (InputManager.IsRunning)
                {
                    states |= MappingApplicationStates.CaptureRunning;
                }

                if (_activeGameProfile is not null)
                {
                    states |= MappingApplicationStates.GameProfileActive;
                }

                var resolution = _contextController.Update(heldKeys, states, _isApplicationFocused);
                var contextChanged = ApplyContextResolutionLocked(resolution);
                var slotSnapshot = FilterSnapshotForSlot(slot, merged);
                var mappingResult = _mappingExecutor.Apply(
                    slotSnapshot,
                    slot.Output,
                    _keyboardOutput,
                    _analogRuntime,
                    (right, rawValue) => _analogRuntime.CalibrateTrigger(right, rawValue),
                    fullRotationSink: _analogRuntime,
                    timestampTicks: timestamp);
                var layerResults = ApplyDeviceLayersLocked(merged, timestamp);
                ApplyMacroMouseDeltaLocked(slot, timestamp);
                RecordTimelineMappingAndOutputLocked(mappingResult, timestamp);
                PublishAnalogLocked(slot, timestamp);
                PublishTestFramesLocked(
                    merged,
                    timestamp,
                    slot,
                    mappingResult,
                    _contextResolution.EffectiveMappings,
                    layerResults);
                _lastAppliedMacroOverlayVersion = _macroScheduler.OverlayVersion;
                if (contextChanged)
                {
                    NotifyContextChanged();
                }
            }
        }
        catch (Exception exception)
        {
            _logger?.LogDebug(exception, "Applying visual mapping failed");
        }
    }

    private void PublishIdleTestFrames(InputSnapshot snapshot, long? explicitTimestamp = null)
    {
        if (_disposed)
        {
            return;
        }

        lock (_mappingSync)
        {
            if (_disposed)
            {
                return;
            }

            var timestamp = Math.Max(
                explicitTimestamp
                    ?? (snapshot.TimestampTicks > 0 ? snapshot.TimestampTicks : _timeProvider.GetTimestamp()),
                _lastAnalogTimestamp);
            PublishTestFramesLocked(
                snapshot,
                timestamp,
                selectedSlot: null,
                baseResult: null,
                baseMappings: null,
                layerResults: null);
        }
    }

    private void PublishTestFramesLocked(
        InputSnapshot rawSnapshot,
        long timestamp,
        IEmulationSlot? selectedSlot,
        MappingExecutionResult? baseResult,
        IReadOnlyList<InputMapping>? baseMappings,
        IReadOnlyDictionary<uint, List<DeviceLayerApplication>>? layerResults)
    {
        foreach (var slot in EmulationManager.Slots)
        {
            var virtualState = EmulationManager.IsEmulationStarted
                ? ControllerTestStateReader.ReadVirtual(slot.Output)
                : ControllerVirtualState.Neutral;
            var attribution = BuildTestAttributionsLocked(
                slot,
                rawSnapshot,
                selectedSlot,
                baseResult,
                baseMappings,
                layerResults,
                virtualState);
            _controllerTestStudio.Publish(CreateTestFrameLocked(
                slot,
                rawSnapshot,
                timestamp,
                virtualState,
                attribution));
        }
    }

    private void PruneControllerTestSlotsLocked(HashSet<uint> existingSlots)
    {
        foreach (var frame in _controllerTestStudio.GetLatestFrames())
        {
            if (!existingSlots.Contains(frame.SlotNumber))
            {
                _controllerTestStudio.RemoveSlot(frame.SlotNumber);
            }
        }
    }

    private void PublishAnalogTestFrameLocked(IEmulationSlot slot, long timestamp)
    {
        var rawSnapshot = _lastMappingSnapshot ?? InputStateStore.CreateSnapshot();
        var virtualState = ControllerTestStateReader.ReadVirtual(slot.Output);
        var attribution = _controllerTestStudio.GetLatest(slot.SlotNumber)?.Attribution
            ?? Array.Empty<ControllerInputAttribution>();
        _controllerTestStudio.Publish(CreateTestFrameLocked(
            slot,
            rawSnapshot,
            timestamp,
            virtualState,
            attribution));
    }

    private IReadOnlyList<ControllerInputAttribution> BuildTestAttributionsLocked(
        IEmulationSlot slot,
        InputSnapshot rawSnapshot,
        IEmulationSlot? selectedSlot,
        MappingExecutionResult? baseResult,
        IReadOnlyList<InputMapping>? baseMappings,
        IReadOnlyDictionary<uint, List<DeviceLayerApplication>>? layerResults,
        ControllerVirtualState virtualState)
    {
        var attributions = new List<ControllerInputAttribution>();
        var slotSnapshot = FilterSnapshotForSlot(slot, rawSnapshot);
        var physicalReadings = ControllerTestStateReader.ReadPhysical(slotSnapshot).Inputs;
        if (selectedSlot is not null
            && slot.SlotNumber == selectedSlot.SlotNumber
            && baseResult is not null
            && baseMappings is not null)
        {
            var profile = GetMappingProfileForSlot(slot.SlotNumber);
            ControllerTestAttributionBuilder.AddMappingAttributions(
                attributions,
                baseResult,
                baseMappings,
                "Visual mapping",
                profile.Name,
                deviceKey: null,
                physicalReadings: physicalReadings);
        }

        if (layerResults is not null && layerResults.TryGetValue(slot.SlotNumber, out var layers))
        {
            foreach (var layer in layers)
            {
                ControllerTestAttributionBuilder.AddMappingAttributions(
                    attributions,
                    layer.Result,
                    layer.Profile.Mappings,
                    "Device layer",
                    layer.Profile.Name,
                    layer.DeviceKey,
                    physicalReadings);
            }
        }

        attributions.AddRange(PresetInputAttributionResolver.Resolve(
            slot.Preset,
            slotSnapshot,
            virtualState));
        return attributions;
    }

    private ControllerTestFrame CreateTestFrameLocked(
        IEmulationSlot slot,
        InputSnapshot rawSnapshot,
        long timestamp,
        ControllerVirtualState virtualState,
        IReadOnlyList<ControllerInputAttribution> attribution)
    {
        var profile = GetMappingProfileForSlot(slot.SlotNumber);
        var (layoutId, layoutName) = ResolveControllerTestLayout(profile);
        var physical = ControllerTestStateReader.ReadPhysical(FilterSnapshotForSlot(slot, rawSnapshot));
        var controllerName = string.IsNullOrWhiteSpace(slot.Gamepad.FriendlyName)
            ? layoutName
            : slot.Gamepad.FriendlyName;
        return new ControllerTestFrame(
            slot.SlotNumber,
            _controllerTestStudio.NextSequence(),
            timestamp,
            controllerName,
            $"{profile.Name} ({profile.ProfileId})",
            layoutId,
            layoutName,
            EmulationManager.IsEmulationStarted,
            slot.Gamepad.Exists,
            IsSimulated: false,
            physical,
            virtualState,
            attribution);
    }

    private static (string LayoutId, string LayoutName) ResolveControllerTestLayout(MappingProfile profile)
    {
        if (string.Equals(
                profile.ControllerVisualLayoutId,
                DualSenseControllerLayout.LayoutId,
                StringComparison.OrdinalIgnoreCase))
        {
            return (DualSenseControllerLayout.LayoutId, DualSenseControllerLayout.DisplayName);
        }

        return (XboxControllerLayout.LayoutId, XboxControllerLayout.DisplayName);
    }

    private static HashSet<InputKey> ExtractHeldKeys(InputSnapshot snapshot)
    {
        var held = new HashSet<InputKey>();
        foreach (var pair in snapshot.KeyboardState)
        {
            if (!pair.Value.IsPressed)
            {
                continue;
            }

            if (TryParseKeySemantic(pair.Key.SemanticId, out var semanticKey))
            {
                held.Add(semanticKey);
            }
            else if (pair.Key.NativeCode is >= 1 and <= ushort.MaxValue)
            {
                var native = (InputKey)(ushort)pair.Key.NativeCode;
                if (Enum.IsDefined(native))
                {
                    held.Add(native);
                }
            }
        }

        return held;
    }

    private static bool TryParseKeySemantic(string? semanticId, out InputKey key)
    {
        key = InputKey.None;
        const string prefix = "Key.";
        if (string.IsNullOrEmpty(semanticId) || !semanticId.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return Enum.TryParse(semanticId[prefix.Length..], ignoreCase: true, out key) && key != InputKey.None;
    }

    private TrajectoryLibraryDocument LoadTrajectoryDocumentCore()
    {
        try
        {
            return _trajectoryStore.LoadDocument();
        }
        catch (Exception exception)
        {
            _logger?.LogWarning(
                exception,
                "Reading trajectory library from {File} failed; using an empty library",
                _trajectoryStore.FilePath);
            return new TrajectoryLibraryDocument();
        }
    }

    private IReadOnlyList<AnalogTrajectoryDefinition> GetProfileTrajectoriesLocked()
    {
        var profileId = ResolveActiveProfileLocked().ProfileId;
        return _trajectories
            .Where(trajectory => string.IsNullOrWhiteSpace(trajectory.ProfileId)
                || string.Equals(trajectory.ProfileId.Trim(), profileId, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    private void ApplyTrajectoryEventsLocked(IReadOnlyList<TrajectoryPlaybackEvent> events, long timestamp)
    {
        foreach (var playbackEvent in events)
        {
            try
            {
                if (playbackEvent.Kind == TrajectoryPlaybackEventKind.Started)
                {
                    var points = playbackEvent.Definition.BuildPlaybackPoints();
                    _analogRuntime.Engine.Execute(
                        new PlayTrajectoryCommand(
                            playbackEvent.Stick,
                            points,
                            playbackEvent.Definition.Loop),
                        timestamp);
                }
                else
                {
                    _analogRuntime.Engine.Execute(
                        new CancelAnalogSourceCommand(playbackEvent.Stick),
                        timestamp);
                }

                RecordTimelineTrajectoryTransitionLocked(playbackEvent);
            }
            catch (Exception exception)
            {
                _logger?.LogDebug(
                    exception,
                    "Applying a trajectory playback transition for {Trajectory} failed",
                    playbackEvent.Definition.Name);
            }
        }
    }

    private List<TrajectoryPlaybackEvent> CancelActiveTrajectoriesForDefinitionLocked(
        string definitionId,
        TrajectoryStopReason reason)
    {
        var sticks = _trajectoryPlayback.ActiveStates
            .Where(state => string.Equals(state.DefinitionId, definitionId, StringComparison.OrdinalIgnoreCase))
            .Select(state => (AnalogStickId?)state.Stick)
            .ToList();
        var events = new List<TrajectoryPlaybackEvent>();
        if (sticks.Count == 0)
        {
            return events;
        }

        var timestamp = Math.Max(_timeProvider.GetTimestamp(), _lastAnalogTimestamp);
        foreach (var stick in sticks)
        {
            events.AddRange(_trajectoryPlayback.Cancel(stick, reason, timestamp));
        }

        if (events.Count > 0)
        {
            ApplyTrajectoryEventsLocked(events, timestamp);
            if (EmulationManager.IsEmulationStarted && GetSelectedSlot() is { } slot)
            {
                PublishAnalogLocked(slot, timestamp);
            }
        }

        return events;
    }

    private void RaiseTrajectoryPlaybackChangedIfAnyLocked(IReadOnlyList<TrajectoryPlaybackEvent> events)
    {
        if (events.Count == 0)
        {
            return;
        }

        TrajectoryPlaybackChanged?.Invoke(
            this,
            new TrajectoryPlaybackChangedEventArgs(events.ToList(), _trajectoryPlayback.ActiveStates));
    }

    private void RaiseTrajectoryPlaybackChangedIfAny(IReadOnlyList<TrajectoryPlaybackEvent> events)
    {
        if (events.Count == 0)
        {
            return;
        }

        TrajectoryPlaybackChanged?.Invoke(
            this,
            new TrajectoryPlaybackChangedEventArgs(events.ToList(), ActiveTrajectories));
    }

    private MacroLibraryDocument LoadMacroDocumentCore()
    {
        try
        {
            return _macroStore.LoadDocument();
        }
        catch (Exception exception)
        {
            _logger?.LogWarning(
                exception,
                "Reading the macro library from {File} failed; using an empty library",
                _macroStore.FilePath);
            return new MacroLibraryDocument();
        }
    }

    private void RaiseMacroRunChangedIfAny(IReadOnlyList<MacroSchedulerEvent> events)
    {
        if (events.Count == 0)
        {
            return;
        }

        MacroRunChanged?.Invoke(
            this,
            new MacroRunChangedEventArgs(events.ToList(), _macroScheduler.ActiveStates));
    }

    private bool IsMacroInScopeLocked(MacroDefinition macro, string activeProfileId, uint selectedSlot)
    {
        if (!string.IsNullOrWhiteSpace(macro.ProfileId)
            && !string.Equals(macro.ProfileId.Trim(), activeProfileId, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return macro.SlotNumber == MacroDefinition.AnySlot || macro.SlotNumber == selectedSlot;
    }

    private List<MacroDefinition> GetScopedMacrosLocked()
    {
        var profileId = ResolveActiveProfileLocked().ProfileId;
        var slot = _selectedSlot;
        return _macros
            .Where(macro => IsMacroInScopeLocked(macro, profileId, slot))
            .Select(macro => macro.Clone())
            .ToList();
    }

    private ActiveMacroState? FindActiveMacroLocked(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        var trimmed = id.Trim();
        return _macroScheduler.ActiveStates.FirstOrDefault(state =>
            string.Equals(state.MacroId, trimmed, StringComparison.OrdinalIgnoreCase));
    }

    private List<MacroSchedulerEvent> CancelMacroByIdLocked(string id, MacroStopReason reason)
    {
        if (!_macroScheduler.IsActive(id))
        {
            return new List<MacroSchedulerEvent>();
        }

        return CancelMacrosByIdsLocked(new[] { id }, reason);
    }

    private List<MacroSchedulerEvent> CancelMacrosByIdsLocked(IEnumerable<string> ids, MacroStopReason reason)
    {
        var targets = new HashSet<string>(ids, StringComparer.OrdinalIgnoreCase);
        var activeIds = _macroScheduler.ActiveStates
            .Where(state => targets.Contains(state.MacroId))
            .Select(state => state.MacroId)
            .ToList();
        if (activeIds.Count == 0)
        {
            return new List<MacroSchedulerEvent>();
        }

        var timestamp = Math.Max(_timeProvider.GetTimestamp(), _lastAnalogTimestamp);
        var events = new List<MacroSchedulerEvent>();
        foreach (var activeId in activeIds)
        {
            events.AddRange(_macroScheduler.Cancel(activeId, reason, timestamp));
        }

        RefreshMappingsAfterMacroStopLocked(events, timestamp);
        return events;
    }

    private List<MacroSchedulerEvent> CancelAllMacrosLocked(MacroStopReason reason)
    {
        var timestamp = Math.Max(_timeProvider.GetTimestamp(), _lastAnalogTimestamp);
        var events = _macroScheduler.Cancel(null, reason, timestamp).ToList();
        RefreshMappingsAfterMacroStopLocked(events, timestamp);
        return events;
    }

    private void RefreshMappingsAfterMacroStopLocked(IReadOnlyList<MacroSchedulerEvent> events, long timestamp)
    {
        if (events.Count > 0 && EmulationManager.IsEmulationStarted)
        {
            ApplyMappingsLocked(_lastMappingSnapshot ?? InputStateStore.CreateSnapshot(), timestamp);
        }
    }

    private InputSnapshot MergeMacroOverlayLocked(IEmulationSlot slot, InputSnapshot snapshot)
    {
        var overlay = _macroScheduler.GetOverlay();
        if (overlay.IsEmpty)
        {
            return snapshot;
        }

        var timestamp = snapshot.TimestampTicks > 0 ? snapshot.TimestampTicks : _timeProvider.GetTimestamp();
        var keyboard = new Dictionary<PhysicalInputId, InputValue>(snapshot.KeyboardState);
        foreach (var key in overlay.Keys)
        {
            var id = new PhysicalInputId("macro", InputKind.Key, (int)key, $"Key.{key}");
            keyboard[id] = new InputValue(id, true, 0, timestamp);
        }

        var mouse = new Dictionary<PhysicalInputId, InputValue>(snapshot.MouseState);
        var macroDeviceId = slot.Mouse is { DeviceID: not 0 } slotMouse
            ? MouseControls.GetStateDeviceId(slotMouse)
            : MouseControls.DeviceId;
        foreach (var button in overlay.MouseButtons)
        {
            var semantic = MouseControls.SemanticFromInputKey(button);
            if (semantic is null)
            {
                continue;
            }

            // Physical mouse state keeps released entries after key-up. Replace every entry for
            // this semantic in the merged copy so wildcard and concrete lookups both resolve to
            // the macro's synthetic press instead of an older unpressed entry.
            foreach (var existing in mouse.Keys
                .Where(key => string.Equals(key.SemanticId, semantic, StringComparison.OrdinalIgnoreCase))
                .ToList())
            {
                mouse.Remove(existing);
            }

            var id = MouseControls.ButtonSource(button, macroDeviceId);
            mouse[id] = new InputValue(id, true, 0, timestamp);
        }

        return new InputSnapshot(keyboard, snapshot.GamepadState, snapshot.TimestampTicks, mouse);
    }

    private void ApplyMacroMouseDeltaLocked(IEmulationSlot slot, long timestamp)
    {
        _macroScheduler.ConsumeMouseDelta(out var deltaX, out var deltaY);
        if (deltaX == 0 && deltaY == 0)
        {
            return;
        }

        var mouseKey = slot.Mouse is { DeviceID: not 0 } slotMouse
            ? MouseControls.GetDeviceKey(slotMouse)
            : MouseControls.DeviceId;
        _analogRuntime.ProcessMouseMovement(mouseKey, deltaX, deltaY, timestamp);
    }

    private bool IsKeyboardInRecordingScope(InputDevice device) =>
        IsDeviceInRecordingScope(device, InputDeviceKind.Keyboard);

    private bool IsMouseInRecordingScope(InputDevice device) =>
        IsDeviceInRecordingScope(device, InputDeviceKind.Mouse);

    private bool IsDeviceInRecordingScope(InputDevice device, InputDeviceKind kind)
    {
        var slot = GetSelectedSlot();
        if (slot is null)
        {
            return true;
        }

        var bindings = Volatile.Read(ref _deviceRoutingSnapshot).GetSlotDevices(slot.SlotNumber)
            .Where(binding => binding.Kind == kind)
            .ToList();
        if (bindings.Count > 0)
        {
            var key = DeviceAssignmentIdentity.GetDeviceKey(device);
            return bindings.Any(binding =>
                binding.Enabled
                && string.Equals(binding.DeviceKey, key, StringComparison.OrdinalIgnoreCase));
        }

        return kind == InputDeviceKind.Keyboard
            ? slot.Keyboard is not { } keyboard || keyboard.DeviceID == 0 || keyboard.Match(device)
            : slot.Mouse is not { } mouse || mouse.DeviceID == 0 || mouse.Match(device);
    }

    private MappingProfileStoreDocument LoadMappingProfilesDocumentCore()
    {
        try
        {
            return _mappingProfileStore.LoadDocument();
        }
        catch (Exception exception)
        {
            _logger?.LogWarning(
                exception,
                "Reading mapping profiles from {File} failed; using defaults",
                _mappingProfileStore.FilePath);
            return new MappingProfileStoreDocument();
        }
    }

    private MappingProfile ResolveDefaultProfileLocked() =>
        _mappingProfiles.FirstOrDefault(profile =>
            string.Equals(profile.ProfileId, "default", StringComparison.OrdinalIgnoreCase))
        ?? _mappingProfiles[0];

    private MappingProfile ResolveActiveProfileLocked()
    {
        if (_slotMappingProfiles.TryGetValue(_selectedSlot, out var profileId))
        {
            var assigned = _mappingProfiles.FirstOrDefault(profile =>
                string.Equals(profile.ProfileId, profileId, StringComparison.OrdinalIgnoreCase));
            if (assigned is not null)
            {
                return assigned;
            }
        }

        return ResolveDefaultProfileLocked();
    }

    /// <summary>
    /// Recomputes the active composition when the authored profile reference changed or when
    /// composition inputs were mutated in place, then swaps the runtime profile if needed.
    /// Runtime falls back to the authored profile whenever resolution reported errors.
    /// Returns whether the runtime profile reference changed.
    /// </summary>
    private bool RefreshActiveRuntimeProfileLocked(
        MappingProfile previousRuntimeProfile,
        IEmulationSlot? slot,
        bool forceCompositionRefresh)
    {
        var authored = ResolveActiveProfileLocked();
        if (forceCompositionRefresh || !ReferenceEquals(authored, _activeCompositionAuthored))
        {
            _activeCompositionAuthored = authored;
            _activeCompositionResolution = MappingCompositionResolver.Resolve(
                authored,
                _mappingProfiles,
                _mappingGroups,
                _analogConfigs);
        }

        var runtimeProfile = SelectRuntimeProfile(authored, _activeCompositionResolution);
        var runtimeChanged = !ReferenceEquals(previousRuntimeProfile, runtimeProfile);
        if (runtimeChanged)
        {
            _mappingExecutor.SetProfile(runtimeProfile);
            _contextController.SetProfile(runtimeProfile);
            _contextResolution = _contextController.Cancel();
            _contextSignature = BuildContextSignature(_contextResolution);
            _analogRuntime.SetProfile(runtimeProfile);
            _analogRuntime.SetGameKey(_activeGameProfile?.Name);
        }

        if (slot is not null)
        {
            SyncCircularProfileLocked(slot);
        }

        return runtimeChanged;
    }

    /// <summary>
    /// Chooses the runtime profile: composition errors fail closed to the authored profile;
    /// a profile with no parent, groups or analogue config keeps using the authored instance
    /// so live in-memory editor mutations keep their legacy behaviour; composed profiles run
    /// the resolved clone.
    /// </summary>
    private static MappingProfile SelectRuntimeProfile(
        MappingProfile authored,
        MappingCompositionResolution resolution)
    {
        if (resolution.HasErrors)
        {
            return authored;
        }

        var hasComposition = !string.IsNullOrWhiteSpace(authored.ParentProfileId)
            || authored.MappingGroupIds is { Count: > 0 }
            || !string.IsNullOrWhiteSpace(authored.AnalogConfigId);
        return hasComposition ? resolution.ResolvedProfile : authored;
    }

    /// <summary>
    /// Persists the current mapping document and refreshes the active runtime profile. Call
    /// under <see cref="_mappingSync"/>. Resets the selected slot's live outputs when the
    /// runtime profile changed while emulation is running.
    /// </summary>
    private bool CommitMappingCompositionLocked(bool forceCompositionRefresh)
    {
        _mappingProfileStore.SaveDocument(CreateMappingDocumentLocked());
        var previousRuntime = _mappingExecutor.Profile;
        var slot = FindSlot(_selectedSlot);
        var runtimeChanged = RefreshActiveRuntimeProfileLocked(previousRuntime, slot, forceCompositionRefresh);
        if (runtimeChanged && EmulationManager.IsEmulationStarted && slot is not null)
        {
            _mappingExecutor.Reset(slot.Output, _keyboardOutput);
            ResetAnalogLocked(slot);
        }

        return runtimeChanged;
    }

    private void NotifyCompositionChanged(bool activeProfileChanged = false)
    {
        if (activeProfileChanged)
        {
            OnPropertyChanged(nameof(ActiveMappingProfile));
        }

        OnPropertyChanged(nameof(ResolvedActiveMappingProfile));
        OnPropertyChanged(nameof(ActiveMappingComposition));
        OnPropertyChanged(nameof(MappingGroups));
        OnPropertyChanged(nameof(AnalogConfigs));
        OnPropertyChanged(nameof(ActiveMappingContext));
        OnPropertyChanged(nameof(ActiveMappingContextId));
        OnPropertyChanged(nameof(EffectiveMappings));
        RaiseStateChanged();
    }

    private MappingProfileStoreDocument CreateMappingDocumentLocked() => new()
    {
        SchemaVersion = MappingProfileStore.CurrentSchemaVersion,
        SelectedSlot = _selectedSlot,
        SlotProfiles = new Dictionary<uint, string>(_slotMappingProfiles),
        MappingGroups = _mappingGroups.Select(MappingCompositionResolver.CloneGroup).ToList(),
        AnalogConfigs = _analogConfigs.Select(MappingCompositionResolver.CloneAnalogConfig).ToList(),
        Profiles = _mappingProfiles.ToList(),
        DeviceAssignments = _deviceAssignments.Slots.Select(slot => slot.Clone()).ToList(),
        DeviceGroups = _deviceAssignments.Groups.Select(group => group.Clone()).ToList(),
        DeviceAssignmentConfigurations = _deviceAssignments.Configurations.Select(configuration => configuration.Clone()).ToList(),
    };

    private void PersistMappingDocument()
    {
        try
        {
            MappingProfileStoreDocument document;
            lock (_mappingSync)
            {
                document = CreateMappingDocumentLocked();
            }

            _mappingProfileStore.SaveDocument(document);
        }
        catch (Exception exception)
        {
            _logger?.LogWarning(exception, "Saving mapping profiles to {File} failed", _mappingProfileStore.FilePath);
        }
    }

    private void OnInputManagerPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(IInputManager.IsRunning))
        {
            OnPropertyChanged(nameof(IsInputRunning));
            RaiseStateChanged();
            if (EmulationManager.IsEmulationStarted && !_disposed)
            {
                // Capture state is a documented context activation input; re-evaluate now.
                ApplyMappings(InputStateStore.CreateSnapshot());
            }
        }
        else if (e.PropertyName is nameof(IInputManager.Keyboards) or nameof(IInputManager.Mice))
        {
            RaiseStateChanged();
        }
    }

    private void OnMaskingRulesChanged(object? sender, EventArgs e) => RaiseStateChanged();

    /// <summary>
    /// Starts the host-owned analogue update loop while emulation runs. The engine and runtime
    /// never create their own timers; this 8 ms tick advances center decay and scripted motion
    /// and publishes calibrated frames through the slot output service.
    /// </summary>
    private void EnsureAnalogTimer()
    {
        lock (_mappingSync)
        {
            _analogTimer ??= _timeProvider.CreateTimer(
                _ => TickAnalog(),
                state: null,
                dueTime: TimeSpan.FromMilliseconds(8),
                period: TimeSpan.FromMilliseconds(8));
        }
    }

    private void DisposeAnalogTimer()
    {
        ITimer? timer;
        lock (_mappingSync)
        {
            timer = _analogTimer;
            _analogTimer = null;
        }

        timer?.Dispose();
    }

    private void TickAnalog()
    {
        if (_disposed || !EmulationManager.IsEmulationStarted)
        {
            return;
        }

        try
        {
            lock (_mappingSync)
            {
                if (_disposed || !EmulationManager.IsEmulationStarted)
                {
                    return;
                }

                var slot = GetSelectedSlot();
                if (slot is null)
                {
                    return;
                }

                var timestamp = Math.Max(_timeProvider.GetTimestamp(), _lastAnalogTimestamp);
                timestamp = FlushPendingMouseLocked(timestamp);
                var playbackEvents = _trajectoryPlayback.Update(timestamp);
                if (playbackEvents.Count > 0)
                {
                    ApplyTrajectoryEventsLocked(playbackEvents, timestamp);
                }

                var macroEvents = _macroScheduler.Update(timestamp);
                if (_macroScheduler.OverlayVersion != _lastAppliedMacroOverlayVersion)
                {
                    ApplyMappingsLocked(_lastMappingSnapshot ?? InputStateStore.CreateSnapshot(), timestamp);
                }
                else
                {
                    ApplyMacroMouseDeltaLocked(slot, timestamp);
                    PublishAnalogLocked(slot, timestamp);
                    PublishAnalogTestFrameLocked(slot, timestamp);
                }

                RecordTimelineTrajectoryProgressLocked(timestamp);
                RaiseTrajectoryPlaybackChangedIfAnyLocked(playbackEvents);
                RaiseMacroRunChangedIfAny(macroEvents);
            }
        }
        catch (Exception exception)
        {
            _logger?.LogDebug(exception, "Advancing the analogue runtime failed");
        }
    }

    private void RecordTimelineAnalogLocked(AnalogOutputFrame frame, long timestamp)
    {
        if (!_timeline.IsRecording)
        {
            return;
        }

        try
        {
            RecordTimelineAnalogStickLocked(frame, AnalogStickId.Left, (int)AnalogStickId.Left, timestamp);
            RecordTimelineAnalogStickLocked(frame, AnalogStickId.Right, (int)AnalogStickId.Right, timestamp);
        }
        catch (Exception exception)
        {
            _logger?.LogDebug(exception, "Recording an analogue timeline sample failed");
        }
    }

    private void RecordTimelineAnalogStickLocked(
        AnalogOutputFrame frame,
        AnalogStickId stick,
        int cacheIndex,
        long timestamp)
    {
        var resolved = frame.GetResolved(stick);
        var sample = frame.GetSample(stick);
        var cache = _timelineAnalogCache[cacheIndex];
        var active = resolved.Active;
        var owner = resolved.Owner;
        var requestedX = active ? resolved.X : 0.0;
        var requestedY = active ? resolved.Y : 0.0;
        var emittedX = active ? sample.OutputX : 0.0;
        var emittedY = active ? sample.OutputY : 0.0;
        var changed = !cache.HasSample
            || cache.Active != active
            || cache.Owner != owner
            || Math.Abs(cache.RequestedX - requestedX) > TimelineAnalogEpsilon
            || Math.Abs(cache.RequestedY - requestedY) > TimelineAnalogEpsilon
            || Math.Abs(cache.EmittedX - emittedX) > TimelineAnalogEpsilon
            || Math.Abs(cache.EmittedY - emittedY) > TimelineAnalogEpsilon;
        if (!active && !cache.Active)
        {
            cache.HasSample = true;
            cache.Active = false;
            cache.Owner = owner;
            cache.RequestedX = requestedX;
            cache.RequestedY = requestedY;
            cache.EmittedX = emittedX;
            cache.EmittedY = emittedY;
            return;
        }

        var throttleElapsed = timestamp - cache.LastRecordedTimestampTicks >= TimelineAnalogThrottleTicks;
        if (!changed && !(active && throttleElapsed))
        {
            return;
        }

        var source = owner?.ToString() ?? "none";
        var detail = active
            ? $"Requested {requestedX:0.###},{requestedY:0.###} -> emitted {emittedX:0.###},{emittedY:0.###} (source {source})"
            : "Stick released";
        _timeline.TryRecord(new TimelineEvent(
            0,
            timestamp,
            TimelineCategory.AnalogPosition,
            source,
            active ? $"{stick} stick command" : "Stick idle",
            $"{stick} stick",
            TimelineProfileId(),
            detail,
            requestedX,
            requestedY,
            emittedX,
            emittedY,
            active ? "Active" : "Released"));

        cache.HasSample = true;
        cache.Active = active;
        cache.Owner = owner;
        cache.RequestedX = requestedX;
        cache.RequestedY = requestedY;
        cache.EmittedX = emittedX;
        cache.EmittedY = emittedY;
        cache.LastRecordedTimestampTicks = timestamp;
    }

    private void RecordTimelineMappingAndOutputLocked(MappingExecutionResult mappingResult, long timestamp)
    {
        if (!_timeline.IsRecording)
        {
            return;
        }

        try
        {
            var profileId = TimelineProfileId();
            var contextId = _mappingExecutor.ActiveContextId;
            var mappingIds = mappingResult.ActivatedMappingIds
                .OrderBy(id => id, StringComparer.OrdinalIgnoreCase)
                .ToList();
            var signature = contextId + "|" + string.Join(",", mappingIds);
            if (!string.Equals(signature, _timelineLastActivatedSignature, StringComparison.Ordinal))
            {
                _timelineLastActivatedSignature = signature;
                var detail = mappingIds.Count == 0
                    ? $"Context '{contextId}': no mappings active"
                    : $"Context '{contextId}': active mappings {string.Join(", ", mappingIds)}";
                _timeline.TryRecord(new TimelineEvent(
                    0,
                    timestamp,
                    TimelineCategory.MappingDecision,
                    "Mapping engine",
                    "Evaluation",
                    mappingIds.Count == 0 ? "none" : string.Join(",", mappingIds),
                    profileId,
                    detail,
                    TransitionPhase: "Decision"));
            }

            var buttons = new HashSet<uint>();
            foreach (var buttonValue in mappingResult.Buttons)
            {
                foreach (var single in Enum.GetValues<XboxButton>())
                {
                    if ((buttonValue & (uint)single) != 0)
                    {
                        buttons.Add((uint)single);
                    }
                }
            }

            foreach (var released in _timelineLastControllerButtons.Where(button => !buttons.Contains(button)).ToList())
            {
                RecordTimelineControllerOutputLocked(
                    timestamp,
                    profileId,
                    $"Button.{(XboxButton)released}",
                    $"Button {(XboxButton)released} released");
            }

            foreach (var pressed in buttons.Where(button => !_timelineLastControllerButtons.Contains(button)).ToList())
            {
                RecordTimelineControllerOutputLocked(
                    timestamp,
                    profileId,
                    $"Button.{(XboxButton)pressed}",
                    $"Button {(XboxButton)pressed} pressed");
            }

            _timelineLastControllerButtons.Clear();
            _timelineLastControllerButtons.UnionWith(buttons);

            foreach (var previous in _timelineLastControllerTriggers.ToList())
            {
                var current = mappingResult.Triggers.TryGetValue(previous.Key, out var value) ? value : (byte)0;
                if (current != previous.Value)
                {
                    _timelineLastControllerTriggers[previous.Key] = current;
                    RecordTimelineControllerOutputLocked(
                        timestamp,
                        profileId,
                        $"Trigger.{(XboxTrigger)previous.Key}",
                        $"Trigger {(XboxTrigger)previous.Key} value {current}");
                }
            }

            foreach (var pair in mappingResult.Triggers)
            {
                if (!_timelineLastControllerTriggers.TryGetValue(pair.Key, out var previousValue))
                {
                    _timelineLastControllerTriggers[pair.Key] = pair.Value;
                    RecordTimelineControllerOutputLocked(
                        timestamp,
                        profileId,
                        $"Trigger.{(XboxTrigger)pair.Key}",
                        $"Trigger {(XboxTrigger)pair.Key} value {pair.Value}");
                }
            }

            if (mappingResult.Dpad != _timelineLastControllerDpad)
            {
                _timelineLastControllerDpad = mappingResult.Dpad;
                RecordTimelineControllerOutputLocked(
                    timestamp,
                    profileId,
                    "D-pad",
                    $"D-pad {(XboxDpadDirection)mappingResult.Dpad}");
            }
        }
        catch (Exception exception)
        {
            _logger?.LogDebug(exception, "Recording a mapping decision timeline event failed");
        }
    }

    private void RecordTimelineControllerOutputLocked(
        long timestamp,
        string profileId,
        string virtualControl,
        string detail)
    {
        _timeline.TryRecord(new TimelineEvent(
            0,
            timestamp,
            TimelineCategory.ControllerOutput,
            "Virtual controller",
            "Mapping output",
            virtualControl,
            profileId,
            detail,
            TransitionPhase: "Output"));
    }

    private void RecordTimelineTrajectoryTransitionLocked(TrajectoryPlaybackEvent playbackEvent)
    {
        if (!_timeline.IsRecording)
        {
            return;
        }

        try
        {
            var started = playbackEvent.Kind == TrajectoryPlaybackEventKind.Started;
            var phase = started
                ? "Started"
                : playbackEvent.Reason switch
                {
                    TrajectoryStopReason.Completed => "Completed",
                    TrajectoryStopReason.Interrupted or TrajectoryStopReason.TriggerReleased => "Interrupted",
                    _ => "Cancelled",
                };
            var detail = started
                ? $"'{playbackEvent.Definition.Name}' started on {playbackEvent.Stick} stick " +
                  $"({playbackEvent.Definition.PlaybackDurationSeconds:0.###} s, {(playbackEvent.Definition.Loop ? "loop" : "once")})"
                : $"'{playbackEvent.Definition.Name}' {phase} on {playbackEvent.Stick} stick ({playbackEvent.Reason})";
            _timeline.TryRecord(new TimelineEvent(
                0,
                playbackEvent.TimestampTicks,
                TimelineCategory.TrajectoryTransition,
                $"Trajectory '{playbackEvent.Definition.Id}'",
                playbackEvent.Definition.ActivationKey.ToString(),
                $"{playbackEvent.Stick} stick",
                string.IsNullOrWhiteSpace(playbackEvent.Definition.ProfileId)
                    ? TimelineProfileId()
                    : playbackEvent.Definition.ProfileId!,
                detail,
                TransitionPhase: phase));

            var stickIndex = (int)playbackEvent.Stick;
            if (stickIndex >= 0 && stickIndex < _timelineLastTrajectoryProgressTicks.Length)
            {
                _timelineLastTrajectoryProgressTicks[stickIndex] = playbackEvent.TimestampTicks;
            }
        }
        catch (Exception exception)
        {
            _logger?.LogDebug(exception, "Recording a trajectory timeline event failed");
        }
    }

    private void RecordTimelineTrajectoryProgressLocked(long timestamp)
    {
        if (!_timeline.IsRecording || _trajectoryPlayback.ActiveStates.Count == 0)
        {
            return;
        }

        try
        {
            foreach (var active in _trajectoryPlayback.ActiveStates)
            {
                var stickIndex = (int)active.Stick;
                if (stickIndex < 0 || stickIndex >= _timelineLastTrajectoryProgressTicks.Length)
                {
                    continue;
                }

                if (timestamp - _timelineLastTrajectoryProgressTicks[stickIndex] < TimelineTrajectoryProgressTicks)
                {
                    continue;
                }

                _timelineLastTrajectoryProgressTicks[stickIndex] = timestamp;
                var elapsedSeconds = Math.Max(0.0, (timestamp - active.StartedTimestampTicks) / (double)System.Diagnostics.Stopwatch.Frequency);
                var duration = Math.Max(0.001, active.DurationSeconds);
                var progress = active.Loop ? elapsedSeconds % duration : Math.Min(elapsedSeconds, duration);
                var percent = Math.Min(100.0, progress / duration * 100.0);
                var detail = $"'{active.Name}' on {active.Stick} stick at {progress:0.###} s / {duration:0.###} s ({percent:0}%)";
                _timeline.TryRecord(new TimelineEvent(
                    0,
                    timestamp,
                    TimelineCategory.TrajectoryTransition,
                    $"Trajectory '{active.DefinitionId}'",
                    active.ActivationKey.ToString(),
                    $"{active.Stick} stick",
                    TimelineProfileId(),
                    detail,
                    TransitionPhase: "Progress"));
            }
        }
        catch (Exception exception)
        {
            _logger?.LogDebug(exception, "Recording trajectory progress timeline event failed");
        }
    }

    private string TimelineProfileId()
    {
        try
        {
            return _mappingExecutor.Profile.ProfileId;
        }
        catch (Exception)
        {
            return string.Empty;
        }
    }

    private void ResetTimelineTrackingLocked()
    {
        _timelineLastActivatedSignature = string.Empty;
        _timelineLastControllerButtons.Clear();
        _timelineLastControllerTriggers.Clear();
        _timelineLastControllerDpad = 0;
        _timelineLastTrajectoryProgressTicks[0] = 0;
        _timelineLastTrajectoryProgressTicks[1] = 0;
        foreach (var cache in _timelineAnalogCache)
        {
            cache.Reset();
        }
    }

    private sealed class TimelineAnalogCache
    {
        public bool HasSample { get; set; }

        public bool Active { get; set; }

        public AnalogSourceKind? Owner { get; set; }

        public double RequestedX { get; set; }

        public double RequestedY { get; set; }

        public double EmittedX { get; set; }

        public double EmittedY { get; set; }

        public long LastRecordedTimestampTicks { get; set; }

        public void Reset()
        {
            HasSample = false;
            Active = false;
            Owner = null;
            RequestedX = 0;
            RequestedY = 0;
            EmittedX = 0;
            EmittedY = 0;
            LastRecordedTimestampTicks = 0;
        }
    }

    private void EnsureProfileTimer()
    {
        if (!_automaticProfileSwitchingEnabled || _profilePollInterval <= TimeSpan.Zero)
        {
            return;
        }

        lock (_sync)
        {
            _profileTimer ??= _timeProvider.CreateTimer(
                _ => PollGameProfiles(),
                state: null,
                dueTime: _profilePollInterval,
                period: _profilePollInterval);
        }
    }

    private void DisposeProfileTimer()
    {
        ITimer? timer;
        lock (_sync)
        {
            timer = _profileTimer;
            _profileTimer = null;
        }

        timer?.Dispose();
    }

    private void PollGameProfiles()
    {
        if (!_automaticProfileSwitchingEnabled)
        {
            return;
        }

        try
        {
            RefreshActiveGameProfile();
        }
        catch (Exception exception)
        {
            _logger?.LogError(exception, "Polling running processes for game profiles failed");
        }
    }

    private static void EnsureDirectoryFor(string filePath)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(filePath));
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }
    }

    private void ThrowIfEmulationStarted(string action)
    {
        if (EmulationManager.IsEmulationStarted)
        {
            throw new InvalidOperationException($"Stop emulation before you {action}.");
        }
    }

    private void RaiseStateChanged() => StateChanged?.Invoke(this, EventArgs.Empty);

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);
}

/// <summary>
/// Relative mouse movement observed by the capture layer, annotated with the stable device key
/// used by the mapping profile (<see cref="MouseControls.GetDeviceKey(Mouse)"/>).
/// </summary>
public sealed class MouseMovementObservedEventArgs : EventArgs
{
    public MouseMovementObservedEventArgs(string deviceKey, int deltaX, int deltaY, long timestampTicks)
    {
        DeviceKey = deviceKey ?? string.Empty;
        DeltaX = deltaX;
        DeltaY = deltaY;
        TimestampTicks = timestampTicks;
    }

    public string DeviceKey { get; }

    public int DeltaX { get; }

    public int DeltaY { get; }

    public long TimestampTicks { get; }
}

/// <summary>
/// Adapts a name-only <see cref="IRunningProcessSource"/> to
/// <see cref="IRunningProcessDetailsSource"/> for the integrations target-process gate.
/// </summary>
internal sealed class NameOnlyProcessDetailsSource : IRunningProcessDetailsSource
{
    private readonly IRunningProcessSource _inner;

    public NameOnlyProcessDetailsSource(IRunningProcessSource inner)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
    }

    public IReadOnlyList<string> GetRunningProcessNames() => _inner.GetRunningProcessNames();

    public IReadOnlyList<RunningProcessInfo> GetRunningProcesses() =>
        _inner.GetRunningProcessNames()
            .Select((name, index) => new RunningProcessInfo(index + 1, name))
            .ToArray();
}
