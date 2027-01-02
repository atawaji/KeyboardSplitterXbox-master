namespace Bread.Application;

using Bread.Core.Analog;
using Bread.Core.Emulation;
using Bread.Core.Input;
using Bread.Core.Macros;
using Bread.Core.Preset;
using Bread.Core.Services;
using Bread.Application.Integrations;
using Bread.Core.Translation;
using Bread.Infrastructure.Masking;
using Bread.Integrations.Protocol;

/// <summary>
/// Settings used to compose and configure a <see cref="BreadHost"/>.
/// </summary>
public sealed class BreadHostOptions
{
    public const string GameProfilesFileName = "game_profiles.yaml";

    /// <summary>
    /// Gets the default data directory (<c>%LocalAppData%\Bread</c>).
    /// </summary>
    public static string DefaultDataDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Bread");

    /// <summary>Gets the presets file path (legacy compatible UTF-16 XML).</summary>
    public string PresetsFilePath { get; init; } = Path.Combine(DefaultDataDirectory, PresetManager.PresetsFileName);

    /// <summary>Gets the game profiles file path (YAML or JSON by extension).</summary>
    public string GameProfilesFilePath { get; init; } = Path.Combine(DefaultDataDirectory, GameProfilesFileName);

    /// <summary>Gets the visual mapping profiles JSON file path.</summary>
    public string MappingProfilesFilePath { get; init; } = Path.Combine(DefaultDataDirectory, MappingProfileStore.FileName);

    /// <summary>Gets the analogue trajectory library JSON file path.</summary>
    public string TrajectoriesFilePath { get; init; } = Path.Combine(DefaultDataDirectory, TrajectoryLibraryStore.FileName);

    /// <summary>Gets the macro studio library JSON file path.</summary>
    public string MacrosFilePath { get; init; } = Path.Combine(DefaultDataDirectory, MacroLibraryStore.FileName);

    /// <summary>Gets how many macros may run at the same time (1-8).</summary>
    public int MaxConcurrentMacros { get; init; } = 2;

    /// <summary>Gets a value indicating whether the hidshim-style masking service is composed.</summary>
    public bool EnableHidMasking { get; init; } = true;

    /// <summary>Gets the options used to locate and invoke the masking proxy.</summary>
    public HidShimOptions HidShimOptions { get; init; } = new();

    /// <summary>Gets the options of the translation pipeline (async channel, watchdog, SOCD...).</summary>
    public SplitterOptions SplitterOptions { get; init; } = new();

    /// <summary>Gets the options of the emulation manager (slot limit, start/stop throttle...).</summary>
    public EmulationManagerOptions EmulationManagerOptions { get; init; } = new();

    /// <summary>Gets how many slots are created when the host starts (1-4).</summary>
    public int InitialSlotCount { get; init; } = 1;

    /// <summary>Gets the preset name assigned to new slots when available; falls back to the built-in default.</summary>
    public string DefaultPresetName { get; init; } = Preset.Default.Name;

    /// <summary>
    /// Gets how often running processes are polled to activate a matching game profile.
    /// Use <see cref="TimeSpan.Zero"/> to disable periodic polling.
    /// </summary>
    public TimeSpan GameProfilePollInterval { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>Gets the persisted integrations grant store path.</summary>
    public string IntegrationGrantsFilePath { get; init; } =
        Path.Combine(DefaultDataDirectory, "integrations", IntegrationGrantStore.FileName);

    /// <summary>Gets the local named pipe the integrations bridge listens on.</summary>
    public string IntegrationPipeName { get; init; } = BreadPipeName.ForCurrentUser();

    /// <summary>Gets whether the integrations bridge is enabled automatically when emulation starts.</summary>
    public bool IntegrationsAutoStart { get; init; }

    /// <summary>Gets the executable or process name the integrations target-process gate waits for; empty means always open.</summary>
    public string IntegrationsTargetProcess { get; init; } = string.Empty;

    /// <summary>Gets the integrations state lease lifetime in milliseconds.</summary>
    public int IntegrationLeaseTtlMs { get; init; } = IntegrationProtocol.LeaseTtlMs;

    /// <summary>Gets the integrations approval request timeout in milliseconds.</summary>
    public int IntegrationApprovalTimeoutMs { get; init; } = IntegrationProtocol.ApprovalTimeoutMs;

    /// <summary>Gets the sustained integrations state message rate per second.</summary>
    public int IntegrationMaxStateMessagesPerSecond { get; init; } = IntegrationProtocol.MaxStateMessagesPerSecond;

    /// <summary>Gets the integrations state message burst allowance.</summary>
    public int IntegrationStateBurst { get; init; } = IntegrationProtocol.StateBurst;

    /// <summary>Gets the maximum concurrent integrations client connections.</summary>
    public int IntegrationMaxConnections { get; init; } = IntegrationProtocol.MaxConnections;

    /// <summary>
    /// Gets client id prefixes whose integration approvals are scoped to the live connection
    /// only. Defaults to <c>breadbox.aim</c> covering <c>breadbox.aim</c> and
    /// <c>breadbox.aim.*</c>.
    /// </summary>
    public IReadOnlyList<string> IntegrationSessionScopedClientIdPrefixes { get; init; } = new[] { "breadbox.aim" };

    /// <summary>Gets an optional predicate that marks integration client ids as session-scoped.</summary>
    public Func<string, bool>? IntegrationSessionScopedClientPredicate { get; init; }
}
