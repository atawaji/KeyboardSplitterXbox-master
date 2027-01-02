namespace Bread.Desktop.Views;

using Bread.Desktop.Views.Pages;

/// <summary>
/// Maps stable shell navigation keys to page types. View models raise navigation by key so
/// they never reference WPF page types directly.
/// </summary>
public static class ShellNavigation
{
    public const string Controllers = "Controllers";
    public const string Devices = "Devices";
    public const string ControllerTesting = "ControllerTesting";
    public const string Presets = "Presets";
    public const string GameProfiles = "GameProfiles";
    public const string Apps = "Apps";
    public const string Masking = "Masking";
    public const string Integrations = "Integrations";
    public const string Diagnostics = "Diagnostics";
    public const string DiagnosticsLab = "DiagnosticsLab";
    public const string VisualMapper = "VisualMapper";
    public const string AnalogLab = "AnalogLab";
    public const string Trajectories = "Trajectories";
    public const string Timeline = "Timeline";
    public const string Macros = "Macros";
    public const string InstallAndUpdate = "InstallAndUpdate";
    public const string Settings = "Settings";
    public const string About = "About";

    private static readonly IReadOnlyDictionary<string, Type> Pages =
        new Dictionary<string, Type>(StringComparer.OrdinalIgnoreCase)
        {
            [Controllers] = typeof(ControllersPage),
            [Devices] = typeof(DevicesPage),
            [ControllerTesting] = typeof(ControllerTestingPage),
            [Presets] = typeof(PresetsPage),
            [GameProfiles] = typeof(GameProfilesPage),
            [Apps] = typeof(AppsPage),
            [Masking] = typeof(MaskingPage),
            [Integrations] = typeof(IntegrationsPage),
            [Diagnostics] = typeof(DiagnosticsPage),
            [DiagnosticsLab] = typeof(DiagnosticsLabPage),
            [VisualMapper] = typeof(VisualMapperPage),
            [AnalogLab] = typeof(AnalogLabPage),
            [Trajectories] = typeof(TrajectoryEditorPage),
            [Timeline] = typeof(TimelinePage),
            [Macros] = typeof(MacroStudioPage),
            [InstallAndUpdate] = typeof(InstallAndUpdatePage),
            [Settings] = typeof(SettingsPage),
            [About] = typeof(AboutPage),
        };

    public static bool TryResolve(string? key, out Type pageType)
    {
        if (!string.IsNullOrWhiteSpace(key) && Pages.TryGetValue(key, out var resolved))
        {
            pageType = resolved;
            return true;
        }

        pageType = typeof(ControllersPage);
        return false;
    }
}
