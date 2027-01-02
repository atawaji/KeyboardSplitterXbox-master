namespace Bread.Desktop.ViewModels;

using System.Collections.ObjectModel;
using System.Globalization;
using Bread.Application;
using Bread.Application.Settings;
using Bread.Core.Common;
using Bread.Core.Distribution;
using Bread.Core.Settings;
using Bread.Core.Translation;
using Bread.Desktop.Commands;
using Bread.Desktop.Services;

/// <summary>Editable row for one configurable global hotkey action.</summary>
public sealed class HotkeyBindingViewModel : ObservableObject
{
    private string _gesture;

    public HotkeyBindingViewModel(HotkeyAction action, string gesture)
    {
        Action = action;
        DisplayName = SettingsViewModel.GetHotkeyDisplayName(action);
        _gesture = gesture;
        ClearCommand = new RelayCommand(() => Gesture = string.Empty);
    }

    public RelayCommand ClearCommand { get; }

    public HotkeyAction Action { get; }

    public string DisplayName { get; }

    public string ActionName => Action.ToString();

    /// <summary>Canonical chord text such as <c>Ctrl+Alt+F9</c>; empty means unbound.</summary>
    public string Gesture
    {
        get => _gesture;
        set => SetProperty(ref _gesture, value ?? string.Empty);
    }
}

/// <summary>
/// View model behind the Settings page. Every control maps to an <see cref="AppSettings"/>
/// field with a real consumer: live fields are applied through <see cref="SettingsService"/>
/// and the Desktop shell, performance fields are read when the host is next composed, and
/// startup registration is written to the per-user Run key before the settings file is saved.
/// </summary>
public sealed class SettingsViewModel : ObservableObject
{
    private readonly SettingsService _service;
    private readonly BreadHost _host;
    private readonly IStartupRegistration _startup;

    private bool _startWithWindows;
    private bool _startMinimized;
    private bool _minimizeToTray;
    private bool _closeToTray;
    private string _theme = "System";
    private ProcessingMode _processingMode = ProcessingMode.Asynchronous;
    private string _inputQueueCapacity = "2048";
    private string _movementQueueCapacity = "64";
    private string _stuckKeyTimeoutSeconds = "10";
    private bool _useDedicatedGpu;
    private string _mouseMoveDeadZone = "0";
    private bool _startCaptureOnStartup = true;
    private bool _automaticSwitchingEnabled = true;
    private string _pollIntervalSeconds = "2";
    private string _refreshIntervalMs = "1000";
    private bool _developerMode;
    private string _updateChannel = AppSettings.DefaultUpdateChannel;
    private bool _checkForUpdatesOnStartup = true;
    private bool _hotkeysEnabled = true;
    private string _statusMessage = "No unsaved changes.";
    private bool _isStatusError;
    private string _validationErrors = string.Empty;

    public SettingsViewModel(SettingsService service, BreadHost host, IStartupRegistration startup)
    {
        _service = service ?? throw new ArgumentNullException(nameof(service));
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _startup = startup ?? throw new ArgumentNullException(nameof(startup));

        foreach (var action in Enum.GetValues<HotkeyAction>())
        {
            Hotkeys.Add(new HotkeyBindingViewModel(action, string.Empty));
        }

        SaveCommand = new RelayCommand(Save);
        RevertCommand = new RelayCommand(LoadFromCurrent);
        LoadFromCurrent();
    }

    /// <summary>Raised after a successful save with the normalized persisted settings.</summary>
    public event EventHandler<AppSettings>? Saved;

    public ObservableCollection<HotkeyBindingViewModel> Hotkeys { get; } = new();

    public RelayCommand SaveCommand { get; }

    public RelayCommand RevertCommand { get; }

    public IReadOnlyList<string> ThemeOptions => ThemeService.Options;

    public IReadOnlyList<ProcessingMode> ProcessingModes { get; } = Enum.GetValues<ProcessingMode>();

    public string LanguageText => "English (en-US)";

    public string SettingsFilePath => _service.FilePath;

    public bool StartWithWindows
    {
        get => _startWithWindows;
        set => SetProperty(ref _startWithWindows, value);
    }

    public bool StartMinimized
    {
        get => _startMinimized;
        set => SetProperty(ref _startMinimized, value);
    }

    public bool MinimizeToTray
    {
        get => _minimizeToTray;
        set => SetProperty(ref _minimizeToTray, value);
    }

    public bool CloseToTray
    {
        get => _closeToTray;
        set => SetProperty(ref _closeToTray, value);
    }

    public string Theme
    {
        get => _theme;
        set => SetProperty(ref _theme, value ?? "System");
    }

    public ProcessingMode ProcessingMode
    {
        get => _processingMode;
        set => SetProperty(ref _processingMode, value);
    }

    public string InputQueueCapacity
    {
        get => _inputQueueCapacity;
        set => SetProperty(ref _inputQueueCapacity, value ?? string.Empty);
    }

    public string MovementQueueCapacity
    {
        get => _movementQueueCapacity;
        set => SetProperty(ref _movementQueueCapacity, value ?? string.Empty);
    }

    public string StuckKeyTimeoutSeconds
    {
        get => _stuckKeyTimeoutSeconds;
        set => SetProperty(ref _stuckKeyTimeoutSeconds, value ?? string.Empty);
    }

    /// <summary>
    /// Requests the dedicated/high-performance GPU for the 3D visual mapper renderer. Takes
    /// effect the next time Bread starts.
    /// </summary>
    public bool UseDedicatedGpu
    {
        get => _useDedicatedGpu;
        set => SetProperty(ref _useDedicatedGpu, value);
    }

    public string MouseMoveDeadZone
    {
        get => _mouseMoveDeadZone;
        set => SetProperty(ref _mouseMoveDeadZone, value ?? string.Empty);
    }

    public bool StartCaptureOnStartup
    {
        get => _startCaptureOnStartup;
        set => SetProperty(ref _startCaptureOnStartup, value);
    }

    public bool AutomaticSwitchingEnabled
    {
        get => _automaticSwitchingEnabled;
        set => SetProperty(ref _automaticSwitchingEnabled, value);
    }

    public string PollIntervalSeconds
    {
        get => _pollIntervalSeconds;
        set => SetProperty(ref _pollIntervalSeconds, value ?? string.Empty);
    }

    public string RefreshIntervalMs
    {
        get => _refreshIntervalMs;
        set => SetProperty(ref _refreshIntervalMs, value ?? string.Empty);
    }

    /// <summary>
    /// Reveals the Diagnostics Laboratory page and extended environment readouts. Off by
    /// default so the normal navigation stays uncluttered.
    /// </summary>
    public bool DeveloperMode
    {
        get => _developerMode;
        set => SetProperty(ref _developerMode, value);
    }

    /// <summary>Release channel used by the startup update check and the Install &amp; Update page.</summary>
    public string UpdateChannel
    {
        get => _updateChannel;
        set => SetProperty(ref _updateChannel, value ?? AppSettings.DefaultUpdateChannel);
    }

    /// <summary>When enabled, Bread checks the release feed once after startup.</summary>
    public bool CheckForUpdatesOnStartup
    {
        get => _checkForUpdatesOnStartup;
        set => SetProperty(ref _checkForUpdatesOnStartup, value);
    }

    public IReadOnlyList<string> UpdateChannelOptions => UpdateChannels.Names;

    public bool HotkeysEnabled
    {
        get => _hotkeysEnabled;
        set => SetProperty(ref _hotkeysEnabled, value);
    }

    public string StatusMessage
    {
        get => _statusMessage;
        private set => SetProperty(ref _statusMessage, value);
    }

    public bool IsStatusError
    {
        get => _isStatusError;
        private set => SetProperty(ref _isStatusError, value);
    }

    public string ValidationErrors
    {
        get => _validationErrors;
        private set => SetProperty(ref _validationErrors, value);
    }

    public static string GetHotkeyDisplayName(HotkeyAction action) => action switch
    {
        HotkeyAction.ToggleEmulation => "Start / stop emulation",
        HotkeyAction.PauseTranslation => "Pause / resume translation",
        HotkeyAction.EmergencyStop => "Emergency stop (release all controls)",
        HotkeyAction.NextPreset => "Next preset",
        HotkeyAction.PreviousPreset => "Previous preset",
        HotkeyAction.NextSlot => "Next controller slot",
        HotkeyAction.ToggleMasking => "Toggle masking",
        HotkeyAction.CancelMacros => "Cancel running macros",
        HotkeyAction.ToggleWindow => "Show / hide window",
        _ => action.ToString(),
    };

    public AppSettings BuildCandidate(IList<string>? parseErrors = null)
    {
        var candidate = new AppSettings
        {
            General = new GeneralSettings
            {
                StartWithWindows = StartWithWindows,
                StartMinimized = StartMinimized,
                MinimizeToTray = MinimizeToTray,
                CloseToTray = CloseToTray,
                Theme = Theme,
                Language = AppSettings.DefaultLanguage,
            },
            Performance = new PerformanceSettings
            {
                ProcessingMode = ProcessingMode,
                InputQueueCapacity = ParseWholeNumber(
                    InputQueueCapacity,
                    "Input queue capacity",
                    parseErrors,
                    2048),
                MovementQueueCapacity = ParseWholeNumber(
                    MovementQueueCapacity,
                    "Movement queue capacity",
                    parseErrors,
                    64),
                StuckKeyTimeoutSeconds = ParseWholeNumber(
                    StuckKeyTimeoutSeconds,
                    "Stuck-key timeout",
                    parseErrors,
                    10),
            },
            Rendering = new RenderingPreferences
            {
                UseDedicatedGpu = UseDedicatedGpu,
            },
            Input = new InputPreferences
            {
                MouseMoveDeadZone = ParseWholeNumber(
                    MouseMoveDeadZone,
                    "Mouse movement dead zone",
                    parseErrors,
                    0),
                StartCaptureOnStartup = StartCaptureOnStartup,
            },
            Profiles = new ProfilePreferences
            {
                AutomaticSwitchingEnabled = AutomaticSwitchingEnabled,
                PollIntervalSeconds = ParseWholeNumber(
                    PollIntervalSeconds,
                    "Profile poll interval",
                    parseErrors,
                    2),
            },
            Diagnostics = new DiagnosticsPreferences
            {
                RefreshIntervalMs = ParseWholeNumber(
                    RefreshIntervalMs,
                    "Diagnostics refresh interval",
                    parseErrors,
                    1000),
                DeveloperMode = DeveloperMode,
            },
            Update = new UpdatePreferences
            {
                Channel = UpdateChannel,
                CheckOnStartup = CheckForUpdatesOnStartup,
            },
            Hotkeys = new HotkeyPreferences
            {
                Enabled = HotkeysEnabled,
            },
            // Owned by the setup wizard; a stale settings draft must not reset completion
            // or the saved setup answers.
            Setup = _service.Current.Setup is { } currentSetup ? CloneSetup(currentSetup) : new SetupPreferences(),
            // Owned by the Integrations page; the Settings draft must not reset the bridge
            // preferences it does not edit.
            Integrations = new IntegrationsPreferences
            {
                AutoStart = _service.Current.Integrations.AutoStart,
                TargetProcess = _service.Current.Integrations.TargetProcess,
            },
            // Owned by the shell onboarding bars and their reset action on this page; a
            // settings draft must not resurrect dismissed guides.
            Onboarding = new OnboardingPreferences
            {
                DismissedPages = new List<string>(_service.Current.Onboarding.DismissedPages),
            },
        };

        foreach (var binding in Hotkeys)
        {
            if (!string.IsNullOrWhiteSpace(binding.Gesture))
            {
                candidate.Hotkeys.Bindings[binding.ActionName] = binding.Gesture.Trim();
            }
        }

        return candidate;
    }

    public void Save()
    {
        var errors = new List<string>();
        var candidate = BuildCandidate(errors);
        errors.AddRange(candidate.Validate());
        if (errors.Count > 0)
        {
            ValidationErrors = string.Join(Environment.NewLine, errors.Select(error => "- " + error));
            IsStatusError = true;
            StatusMessage = "Settings were not saved. Fix the listed values.";
            return;
        }

        ValidationErrors = string.Empty;
        var wasStartupEnabled = _startup.IsEnabled();
        var startupChanged = wasStartupEnabled != candidate.General.StartWithWindows;
        if (startupChanged && !_startup.SetEnabled(candidate.General.StartWithWindows, out var startupError))
        {
            StatusMessage = $"Settings were not saved: start with Windows could not be updated. {startupError}";
            IsStatusError = true;
            return;
        }

        var result = _service.Save(candidate, _host);
        if (!result.Success)
        {
            if (startupChanged)
            {
                _startup.SetEnabled(wasStartupEnabled, out _);
            }

            ValidationErrors = string.Join(Environment.NewLine, result.Errors.Select(error => "- " + error));
            IsStatusError = true;
            StatusMessage = result.Message;
            return;
        }

        LoadFrom(_service.Current);
        IsStatusError = false;
        StatusMessage = result.Message;
        Saved?.Invoke(this, _service.Current);
    }

    public void LoadFromCurrent()
    {
        LoadFrom(_service.Current.Clone());
        ValidationErrors = string.Empty;
        IsStatusError = false;
        StatusMessage = "Editing saved settings.";
    }

    private void LoadFrom(AppSettings settings)
    {
        StartWithWindows = settings.General.StartWithWindows;
        StartMinimized = settings.General.StartMinimized;
        MinimizeToTray = settings.General.MinimizeToTray;
        CloseToTray = settings.General.CloseToTray;
        Theme = settings.General.Theme;
        ProcessingMode = settings.Performance.ProcessingMode;
        InputQueueCapacity = settings.Performance.InputQueueCapacity.ToString(CultureInfo.InvariantCulture);
        MovementQueueCapacity = settings.Performance.MovementQueueCapacity.ToString(CultureInfo.InvariantCulture);
        StuckKeyTimeoutSeconds = settings.Performance.StuckKeyTimeoutSeconds.ToString(CultureInfo.InvariantCulture);
        UseDedicatedGpu = settings.Rendering.UseDedicatedGpu;
        MouseMoveDeadZone = settings.Input.MouseMoveDeadZone.ToString(CultureInfo.InvariantCulture);
        StartCaptureOnStartup = settings.Input.StartCaptureOnStartup;
        AutomaticSwitchingEnabled = settings.Profiles.AutomaticSwitchingEnabled;
        PollIntervalSeconds = settings.Profiles.PollIntervalSeconds.ToString(CultureInfo.InvariantCulture);
        RefreshIntervalMs = settings.Diagnostics.RefreshIntervalMs.ToString(CultureInfo.InvariantCulture);
        DeveloperMode = settings.Diagnostics.DeveloperMode;
        UpdateChannel = settings.Update.Channel;
        CheckForUpdatesOnStartup = settings.Update.CheckOnStartup;
        HotkeysEnabled = settings.Hotkeys.Enabled;

        foreach (var binding in Hotkeys)
        {
            binding.Gesture = settings.Hotkeys.Bindings.TryGetValue(binding.ActionName, out var gesture)
                ? gesture
                : string.Empty;
        }
    }

    private static SetupPreferences CloneSetup(SetupPreferences source) => new()
    {
        Completed = source.Completed,
        Scenario = source.Scenario,
        TargetProcess = source.TargetProcess,
        KeyboardBlockingEnabled = source.KeyboardBlockingEnabled,
        IntegrationsEnabled = source.IntegrationsEnabled,
        ResumeStep = source.ResumeStep,
    };

    private static int ParseWholeNumber(string text, string label, IList<string>? errors, int fallback)
    {
        if (int.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
        {
            return value;
        }

        errors?.Add($"{label} must be a whole number.");
        return fallback;
    }
}
