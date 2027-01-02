namespace Bread.Application.Settings;

using Bread.Core.Settings;
using Bread.Core.Translation;

/// <summary>Result of validating, persisting and applying edited settings.</summary>
public sealed record SettingsSaveResult(
    bool Success,
    string Message,
    IReadOnlyList<string> Errors,
    bool RestartRequired);

/// <summary>
/// Application settings service. Owns the persisted <see cref="AppSettings"/>, builds the
/// host options that consume startup preferences, and applies live runtime preferences
/// through explicit <see cref="BreadHost"/> APIs. Desktop-only preferences (tray, theme,
/// startup, hotkeys) are applied by the shell which subscribes to <see cref="Changed"/>.
/// </summary>
public sealed class SettingsService
{
    private readonly SettingsStore _store;
    private AppSettings _current;

    public SettingsService(string filePath)
    {
        _store = new SettingsStore(filePath);
        _current = new AppSettings();
    }

    /// <summary>Raised after a successful save with the newly applied settings.</summary>
    public event EventHandler<AppSettings>? Changed;

    public string FilePath => _store.FilePath;

    public AppSettings Current => _current;

    public bool LastLoadRecoveredFromBackup => _store.LastLoadRecoveredFromBackup;

    public string? LastLoadError => _store.LastLoadError;

    /// <summary>Loads persisted settings, falling back to validated defaults on failure.</summary>
    public AppSettings Load()
    {
        var loaded = _store.Load();
        if (loaded.Validate().Count == 0)
        {
            loaded.Normalize();
            _current = loaded;
        }
        else
        {
            _current = new AppSettings();
        }

        return _current;
    }

    /// <summary>
    /// Validates a candidate, persists it atomically, updates <see cref="Current"/> and
    /// applies live runtime effects to the host when supplied. Invalid candidates change
    /// nothing and return every validation error.
    /// </summary>
    public SettingsSaveResult Save(AppSettings candidate, BreadHost? host = null)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        var validation = candidate.Validate();
        if (validation.Count > 0)
        {
            return new SettingsSaveResult(
                false,
                "Settings were not saved: " + string.Join(" ", validation),
                validation,
                RestartRequired: false);
        }

        var normalized = candidate.Clone();
        normalized.Normalize();
        try
        {
            _store.Save(normalized);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return new SettingsSaveResult(
                false,
                $"Settings could not be saved: {exception.Message}",
                new[] { exception.Message },
                RestartRequired: false);
        }

        var previous = _current;
        _current = normalized;
        string? liveWarning = null;
        if (host is not null)
        {
            liveWarning = ApplyToHost(host, normalized);
        }

        Changed?.Invoke(this, normalized);
        var performanceRestart = PerformanceRequiresRestart(previous, normalized);
        var renderingRestart = RenderingRequiresRestart(previous, normalized);
        var restartRequired = performanceRestart || renderingRestart;
        var message = liveWarning is null
            ? "Settings saved."
            : $"Settings saved. {liveWarning}";
        if (performanceRestart)
        {
            message += " Performance changes take effect the next time Bread starts.";
        }

        if (renderingRestart)
        {
            message += " Graphics renderer changes take effect the next time Bread starts.";
        }

        return new SettingsSaveResult(true, message, Array.Empty<string>(), restartRequired);
    }

    /// <summary>Applies live host preferences; returns a warning when a preference cannot apply.</summary>
    public static string? ApplyToHost(BreadHost host, AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(settings);
        string? warning = null;
        if (!host.SetMouseMoveDeadZone(settings.Input.MouseMoveDeadZone))
        {
            warning = "The composed input monitor does not support live mouse dead-zone changes.";
        }

        host.SetAutomaticProfileSwitching(settings.Profiles.AutomaticSwitchingEnabled);
        host.SetGameProfilePollIntervalSeconds(settings.Profiles.PollIntervalSeconds);
        host.SetIntegrationsTargetProcess(settings.Integrations.TargetProcess);
        host.SetIntegrationsAutoStart(settings.Integrations.AutoStart);
        return warning;
    }

    /// <summary>
    /// Builds host options that consume persisted startup/performance preferences while
    /// preserving every path and option from the supplied base options.
    /// </summary>
    public static BreadHostOptions CreateHostOptions(BreadHostOptions baseOptions, AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(baseOptions);
        ArgumentNullException.ThrowIfNull(settings);
        var splitter = settings.BuildSplitterOptions();
        return new BreadHostOptions
        {
            PresetsFilePath = baseOptions.PresetsFilePath,
            GameProfilesFilePath = baseOptions.GameProfilesFilePath,
            MappingProfilesFilePath = baseOptions.MappingProfilesFilePath,
            TrajectoriesFilePath = baseOptions.TrajectoriesFilePath,
            MacrosFilePath = baseOptions.MacrosFilePath,
            MaxConcurrentMacros = baseOptions.MaxConcurrentMacros,
            EnableHidMasking = baseOptions.EnableHidMasking,
            HidShimOptions = baseOptions.HidShimOptions,
            SplitterOptions = splitter,
            EmulationManagerOptions = baseOptions.EmulationManagerOptions,
            InitialSlotCount = baseOptions.InitialSlotCount,
            DefaultPresetName = baseOptions.DefaultPresetName,
            GameProfilePollInterval = TimeSpan.FromSeconds(settings.Profiles.PollIntervalSeconds),
            IntegrationGrantsFilePath = baseOptions.IntegrationGrantsFilePath,
            IntegrationPipeName = baseOptions.IntegrationPipeName,
            IntegrationsAutoStart = settings.Integrations.AutoStart,
            IntegrationsTargetProcess = settings.Integrations.TargetProcess,
            IntegrationLeaseTtlMs = baseOptions.IntegrationLeaseTtlMs,
            IntegrationApprovalTimeoutMs = baseOptions.IntegrationApprovalTimeoutMs,
            IntegrationMaxStateMessagesPerSecond = baseOptions.IntegrationMaxStateMessagesPerSecond,
            IntegrationStateBurst = baseOptions.IntegrationStateBurst,
            IntegrationMaxConnections = baseOptions.IntegrationMaxConnections,
        };
    }

    /// <summary>
    /// True when a change only takes effect on the next host composition or the next Bread
    /// process start (performance pipeline or graphics renderer preferences).
    /// </summary>
    public static bool RequiresRestart(AppSettings previous, AppSettings next)
    {
        ArgumentNullException.ThrowIfNull(previous);
        ArgumentNullException.ThrowIfNull(next);
        return PerformanceRequiresRestart(previous, next)
            || RenderingRequiresRestart(previous, next);
    }

    private static bool PerformanceRequiresRestart(AppSettings previous, AppSettings next)
    {
        var left = previous.Performance;
        var right = next.Performance;
        return left.ProcessingMode != right.ProcessingMode
            || left.InputQueueCapacity != right.InputQueueCapacity
            || left.MovementQueueCapacity != right.MovementQueueCapacity
            || left.StuckKeyTimeoutSeconds != right.StuckKeyTimeoutSeconds;
    }

    private static bool RenderingRequiresRestart(AppSettings previous, AppSettings next) =>
        previous.Rendering.UseDedicatedGpu != next.Rendering.UseDedicatedGpu;

    /// <summary>Applies performance preferences to a host under construction (helper for tests/callers).</summary>
    public static SplitterOptions BuildSplitterOptions(AppSettings settings) => settings.BuildSplitterOptions();
}
