namespace Bread.Core.Settings;

using Bread.Core.Translation;

/// <summary>Startup, window, theme and language preferences.</summary>
public sealed class GeneralSettings
{
    public bool StartWithWindows { get; set; }

    public bool StartMinimized { get; set; }

    public bool MinimizeToTray { get; set; }

    public bool CloseToTray { get; set; } = true;

    /// <summary>One of <c>System</c>, <c>Light</c> or <c>Dark</c>.</summary>
    public string Theme { get; set; } = "System";

    /// <summary>UI language tag. Only <c>en-US</c> ships in this build.</summary>
    public string Language { get; set; } = AppSettings.DefaultLanguage;
}

/// <summary>Translation pipeline settings applied when the host is composed.</summary>
public sealed class PerformanceSettings
{
    public ProcessingMode ProcessingMode { get; set; } = ProcessingMode.Asynchronous;

    public int InputQueueCapacity { get; set; } = 2048;

    public int MovementQueueCapacity { get; set; } = 64;

    public int StuckKeyTimeoutSeconds { get; set; } = 10;
}

/// <summary>Graphics rendering preferences applied when Avalonia starts.</summary>
public sealed class RenderingPreferences
{
    /// <summary>
    /// When enabled, Bread requests the high-performance/dedicated GPU for its Direct3D 11
    /// rendering path and falls back to software rendering when no GPU context is available.
    /// </summary>
    public bool UseDedicatedGpu { get; set; }
}

/// <summary>Capture and raw input preferences applied at runtime/startup.</summary>
public sealed class InputPreferences
{
    public int MouseMoveDeadZone { get; set; }

    public bool StartCaptureOnStartup { get; set; } = true;
}

/// <summary>Automatic game-profile detection preferences applied at runtime.</summary>
public sealed class ProfilePreferences
{
    public bool AutomaticSwitchingEnabled { get; set; } = true;

    public int PollIntervalSeconds { get; set; } = 2;
}

/// <summary>Desktop diagnostics refresh preferences.</summary>
public sealed class DiagnosticsPreferences
{
    public int RefreshIntervalMs { get; set; } = 1000;

    /// <summary>
    /// When enabled, reveals the Diagnostics Lab page and extended developer readouts.
    /// Off by default so the normal navigation stays uncluttered.
    /// </summary>
    public bool DeveloperMode { get; set; }
}

/// <summary>Release channel and startup update-check preferences.</summary>
public sealed class UpdatePreferences
{
    /// <summary>One of <c>Stable</c> or <c>Preview</c>.</summary>
    public string Channel { get; set; } = AppSettings.DefaultUpdateChannel;

    /// <summary>When enabled, Bread checks the release feed once after startup and notifies when a newer version exists.</summary>
    public bool CheckOnStartup { get; set; } = true;
}

/// <summary>Global hotkey enablement and per-action bindings (action name to gesture text).</summary>
public sealed class HotkeyPreferences
{
    public bool Enabled { get; set; } = true;

    public Dictionary<string, string> Bindings { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// Answers and progress of the first-run setup wizard. Fresh profiles start with
/// <see cref="Completed"/> false and the Desktop shell opens the wizard; profiles written
/// before this section existed are upgraded to completed by <see cref="SettingsStore"/>.
/// </summary>
public sealed class SetupPreferences
{
    public const string ScenarioKeyboardMouse = "keyboard-mouse";
    public const string ScenarioGamepadPassthrough = "gamepad-passthrough";
    public const string ScenarioCustom = "custom";

    public const int WelcomeStep = 0;
    public const int FinishStep = 6;
    public const int MaxStepIndex = FinishStep;

    public bool Completed { get; set; }

    /// <summary>One of <c>keyboard-mouse</c>, <c>gamepad-passthrough</c> or <c>custom</c>.</summary>
    public string Scenario { get; set; } = ScenarioKeyboardMouse;

    /// <summary>Optional target process executable name used by keyboard blocking (later phase).</summary>
    public string TargetProcess { get; set; } = string.Empty;

    /// <summary>Whether the user opted into the keyboard-blocking shield (later phase).</summary>
    public bool KeyboardBlockingEnabled { get; set; }

    /// <summary>
    /// Wizard answer for integrations, written to the <c>setup</c> section only. The live
    /// bridge reads <see cref="IntegrationsPreferences"/> instead; on a profile that has no
    /// <c>integrations</c> section yet, <see cref="SettingsStore"/> seeds
    /// <c>integrations.autoStart</c> from this value on load.
    /// </summary>
    public bool IntegrationsEnabled { get; set; }

    /// <summary>
    /// Wizard step to resume at after an interruption such as the elevated driver helper.
    /// Clamped to <see cref="WelcomeStep"/>..<see cref="MaxStepIndex"/> on normalize.
    /// </summary>
    public int ResumeStep { get; set; } = WelcomeStep;
}

/// <summary>
/// Live integration preferences, edited on the Integrations page and read by the bridge.
/// <see cref="AutoStart"/> enables the bridge when emulation starts while a
/// <see cref="TargetProcess"/> is configured; <see cref="TargetProcess"/> is optional and
/// gates contributed input so it is applied only while the named process is running.
/// Profiles written before this section existed are seeded from the setup wizard answers
/// by <see cref="SettingsStore"/> on load.
/// </summary>
public sealed class IntegrationsPreferences
{
    public const int MaxTargetProcessLength = 260;

    public bool AutoStart { get; set; }

    /// <summary>Optional target process executable name or path for integrations.</summary>
    public string TargetProcess { get; set; } = string.Empty;
}

/// <summary>
/// Persisted onboarding bar dismissals keyed by shell navigation page. Diagnostics pages are
/// excluded from onboarding and never appear here; resetting clears the list so every
/// non-diagnostic page shows its short guide again.
/// </summary>
public sealed class OnboardingPreferences
{
    public const int MaxDismissedPages = 64;
    public const int MaxPageKeyLength = 64;

    public List<string> DismissedPages { get; set; } = new();
}

/// <summary>
/// Persisted application settings document. Every field has an explicit runtime consumer:
/// startup/window/theme fields are read by the Desktop shell, performance fields shape the
/// host's <see cref="SplitterOptions"/> at composition, and host/diagnostics fields are
/// applied live through host and shell APIs.
/// </summary>
public sealed class AppSettings
{
    public const int CurrentSchemaVersion = 1;
    public const string DefaultLanguage = "en-US";
    public const string DefaultUpdateChannel = "Stable";
    public const int MinInputQueueCapacity = 16;
    public const int MaxInputQueueCapacity = 65536;
    public const int MinMovementQueueCapacity = 4;
    public const int MaxMovementQueueCapacity = 4096;
    public const int MinStuckKeyTimeoutSeconds = 1;
    public const int MaxStuckKeyTimeoutSeconds = 120;
    public const int MinMouseMoveDeadZone = 0;
    public const int MaxMouseMoveDeadZone = 12;
    public const int MinPollIntervalSeconds = 1;
    public const int MaxPollIntervalSeconds = 60;
    public const int MinDiagnosticsRefreshMs = 250;
    public const int MaxDiagnosticsRefreshMs = 5000;

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;

    public GeneralSettings General { get; set; } = new();

    public PerformanceSettings Performance { get; set; } = new();

    public RenderingPreferences Rendering { get; set; } = new();

    public InputPreferences Input { get; set; } = new();

    public ProfilePreferences Profiles { get; set; } = new();

    public DiagnosticsPreferences Diagnostics { get; set; } = new();

    public UpdatePreferences Update { get; set; } = new();

    public HotkeyPreferences Hotkeys { get; set; } = new();

    public SetupPreferences Setup { get; set; } = new();

    public IntegrationsPreferences Integrations { get; set; } = new();

    public OnboardingPreferences Onboarding { get; set; } = new();

    /// <summary>Returns a detached copy safe to edit before validation and save.</summary>
    public AppSettings Clone() => new()
    {
        SchemaVersion = SchemaVersion,
        General = new GeneralSettings
        {
            StartWithWindows = General.StartWithWindows,
            StartMinimized = General.StartMinimized,
            MinimizeToTray = General.MinimizeToTray,
            CloseToTray = General.CloseToTray,
            Theme = General.Theme,
            Language = General.Language,
        },
        Performance = new PerformanceSettings
        {
            ProcessingMode = Performance.ProcessingMode,
            InputQueueCapacity = Performance.InputQueueCapacity,
            MovementQueueCapacity = Performance.MovementQueueCapacity,
            StuckKeyTimeoutSeconds = Performance.StuckKeyTimeoutSeconds,
        },
        Rendering = new RenderingPreferences
        {
            UseDedicatedGpu = Rendering.UseDedicatedGpu,
        },
        Input = new InputPreferences
        {
            MouseMoveDeadZone = Input.MouseMoveDeadZone,
            StartCaptureOnStartup = Input.StartCaptureOnStartup,
        },
        Profiles = new ProfilePreferences
        {
            AutomaticSwitchingEnabled = Profiles.AutomaticSwitchingEnabled,
            PollIntervalSeconds = Profiles.PollIntervalSeconds,
        },
        Diagnostics = new DiagnosticsPreferences
        {
            RefreshIntervalMs = Diagnostics.RefreshIntervalMs,
            DeveloperMode = Diagnostics.DeveloperMode,
        },
        Update = new UpdatePreferences
        {
            Channel = Update.Channel,
            CheckOnStartup = Update.CheckOnStartup,
        },
        Hotkeys = new HotkeyPreferences
        {
            Enabled = Hotkeys.Enabled,
            Bindings = new Dictionary<string, string>(Hotkeys.Bindings, StringComparer.OrdinalIgnoreCase),
        },
        Setup = new SetupPreferences
        {
            Completed = Setup.Completed,
            Scenario = Setup.Scenario,
            TargetProcess = Setup.TargetProcess,
            KeyboardBlockingEnabled = Setup.KeyboardBlockingEnabled,
            IntegrationsEnabled = Setup.IntegrationsEnabled,
            ResumeStep = Setup.ResumeStep,
        },
        Integrations = new IntegrationsPreferences
        {
            AutoStart = Integrations.AutoStart,
            TargetProcess = Integrations.TargetProcess,
        },
        Onboarding = new OnboardingPreferences
        {
            DismissedPages = new List<string>(Onboarding.DismissedPages),
        },
    };

    /// <summary>
    /// Validates the document and fills safe defaults for null sections. Returns human-readable
    /// errors; an empty list means the settings are valid and can be applied or saved.
    /// </summary>
    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        General ??= new GeneralSettings();
        Performance ??= new PerformanceSettings();
        Rendering ??= new RenderingPreferences();
        Input ??= new InputPreferences();
        Profiles ??= new ProfilePreferences();
        Diagnostics ??= new DiagnosticsPreferences();
        Update ??= new UpdatePreferences();
        Hotkeys ??= new HotkeyPreferences();
        Hotkeys.Bindings ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        Setup ??= new SetupPreferences();
        Setup.TargetProcess ??= string.Empty;
        Integrations ??= new IntegrationsPreferences();
        Integrations.TargetProcess ??= string.Empty;
        Onboarding ??= new OnboardingPreferences();
        Onboarding.DismissedPages ??= new List<string>();

        if (SchemaVersion != CurrentSchemaVersion)
        {
            errors.Add($"Unsupported settings schema version {SchemaVersion}; expected {CurrentSchemaVersion}.");
        }

        if (General.Theme is not ("System" or "Light" or "Dark"))
        {
            errors.Add("Theme must be System, Light or Dark.");
        }

        if (!string.Equals(General.Language, DefaultLanguage, StringComparison.OrdinalIgnoreCase))
        {
            errors.Add($"Language '{General.Language}' is not supported; this build ships {DefaultLanguage}.");
        }

        if (Performance.InputQueueCapacity is < MinInputQueueCapacity or > MaxInputQueueCapacity)
        {
            errors.Add($"Input queue capacity must be between {MinInputQueueCapacity} and {MaxInputQueueCapacity}.");
        }

        if (Performance.MovementQueueCapacity is < MinMovementQueueCapacity or > MaxMovementQueueCapacity)
        {
            errors.Add($"Movement queue capacity must be between {MinMovementQueueCapacity} and {MaxMovementQueueCapacity}.");
        }

        if (Performance.StuckKeyTimeoutSeconds is < MinStuckKeyTimeoutSeconds or > MaxStuckKeyTimeoutSeconds)
        {
            errors.Add($"Stuck-key timeout must be between {MinStuckKeyTimeoutSeconds} and {MaxStuckKeyTimeoutSeconds} seconds.");
        }

        if (!Enum.IsDefined(Performance.ProcessingMode))
        {
            errors.Add("Processing mode is not recognized.");
        }

        if (Input.MouseMoveDeadZone is < MinMouseMoveDeadZone or > MaxMouseMoveDeadZone)
        {
            errors.Add($"Mouse movement dead zone must be between {MinMouseMoveDeadZone} and {MaxMouseMoveDeadZone}.");
        }

        if (Profiles.PollIntervalSeconds is < MinPollIntervalSeconds or > MaxPollIntervalSeconds)
        {
            errors.Add($"Profile poll interval must be between {MinPollIntervalSeconds} and {MaxPollIntervalSeconds} seconds.");
        }

        if (Diagnostics.RefreshIntervalMs is < MinDiagnosticsRefreshMs or > MaxDiagnosticsRefreshMs)
        {
            errors.Add($"Diagnostics refresh interval must be between {MinDiagnosticsRefreshMs} and {MaxDiagnosticsRefreshMs} ms.");
        }

        if (Update.Channel is not ("Stable" or "Preview"))
        {
            errors.Add("Update channel must be Stable or Preview.");
        }

        if (Setup.Scenario is not (SetupPreferences.ScenarioKeyboardMouse
            or SetupPreferences.ScenarioGamepadPassthrough
            or SetupPreferences.ScenarioCustom))
        {
            errors.Add("Setup scenario must be keyboard-mouse, gamepad-passthrough or custom.");
        }

        if (Setup.ResumeStep is < SetupPreferences.WelcomeStep or > SetupPreferences.MaxStepIndex)
        {
            errors.Add($"Setup resume step must be between {SetupPreferences.WelcomeStep} and {SetupPreferences.MaxStepIndex}.");
        }

        if (Setup.TargetProcess.Length > 260)
        {
            errors.Add("Setup target process must be 260 characters or fewer.");
        }

        if (Integrations.TargetProcess.Length > IntegrationsPreferences.MaxTargetProcessLength)
        {
            errors.Add($"Integrations target process must be {IntegrationsPreferences.MaxTargetProcessLength} characters or fewer.");
        }

        if (Onboarding.DismissedPages.Count > OnboardingPreferences.MaxDismissedPages)
        {
            errors.Add($"At most {OnboardingPreferences.MaxDismissedPages} onboarding pages can be dismissed.");
        }

        foreach (var page in Onboarding.DismissedPages)
        {
            if (string.IsNullOrWhiteSpace(page))
            {
                continue;
            }

            if (page.Length > OnboardingPreferences.MaxPageKeyLength)
            {
                errors.Add($"Onboarding page keys must be {OnboardingPreferences.MaxPageKeyLength} characters or fewer.");
                break;
            }
        }

        var parsed = new Dictionary<HotkeyGesture, string>();
        foreach (var pair in Hotkeys.Bindings)
        {
            if (!Enum.TryParse<HotkeyAction>(pair.Key, ignoreCase: true, out var action))
            {
                errors.Add($"Unknown hotkey action '{pair.Key}'.");
                continue;
            }

            if (string.IsNullOrWhiteSpace(pair.Value))
            {
                continue;
            }

            if (!HotkeyGesture.TryParse(pair.Value, out var gesture))
            {
                errors.Add($"Hotkey '{pair.Value}' for {action} is not a valid gesture.");
                continue;
            }

            var actionName = action.ToString();
            if (parsed.TryGetValue(gesture, out var existing))
            {
                errors.Add($"Hotkey {gesture.Normalized} is assigned to both {existing} and {actionName}.");
                continue;
            }

            parsed[gesture] = actionName;
        }

        return errors;
    }

    /// <summary>Normalizes dictionary keys and gesture spellings after successful validation.</summary>
    public void Normalize()
    {
        Setup.TargetProcess = Setup.TargetProcess.Trim();
        Setup.ResumeStep = Math.Clamp(Setup.ResumeStep, SetupPreferences.WelcomeStep, SetupPreferences.MaxStepIndex);
        Integrations.TargetProcess = Integrations.TargetProcess.Trim();
        Onboarding.DismissedPages = Onboarding.DismissedPages
            .Select(page => page.Trim())
            .Where(page => page.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        Hotkeys.Bindings = new Dictionary<string, string>(Hotkeys.Bindings, StringComparer.OrdinalIgnoreCase);
        foreach (var key in Hotkeys.Bindings.Keys.ToList())
        {
            var value = Hotkeys.Bindings[key];
            if (string.IsNullOrWhiteSpace(value))
            {
                Hotkeys.Bindings.Remove(key);
                continue;
            }

            if (HotkeyGesture.TryParse(value, out var gesture))
            {
                Hotkeys.Bindings[key] = gesture.Normalized;
            }
        }
    }

    /// <summary>Builds splitter options from the persisted performance preferences.</summary>
    public SplitterOptions BuildSplitterOptions()
    {
        var preset = ProcessingModePresets.For(Performance.ProcessingMode);
        return new SplitterOptions
        {
            Mode = preset.Mode,
            FullMode = preset.FullMode,
            InputQueueCapacity = Performance.InputQueueCapacity,
            MovementQueueCapacity = Performance.MovementQueueCapacity,
            StuckKeyTimeout = TimeSpan.FromSeconds(Performance.StuckKeyTimeoutSeconds),
            StuckKeySweepInterval = preset.StuckKeySweepInterval,
            PerKeyStuckKeyTimeouts = preset.PerKeyStuckKeyTimeouts,
            PerDeviceStuckKeyTimeouts = preset.PerDeviceStuckKeyTimeouts,
        };
    }
}
