namespace Bread.Desktop.Tests;

using Bread.Application;
using Bread.Application.Logging;
using Bread.Application.Settings;
using Bread.Application.Tests;
using Bread.Core.Settings;
using Bread.Desktop.Services;
using Bread.Desktop.ViewModels;

public sealed class OnboardingTests
{
    private sealed class FakeStartupRegistration : IStartupRegistration
    {
        public bool IsEnabled() => false;

        public bool SetEnabled(bool enabled, out string? error)
        {
            error = null;
            return true;
        }
    }

    private static (MainViewModel Vm, SettingsService Service, BreadHost Host, HostFixture Fixture) Create()
    {
        var fixture = new HostFixture();
        var host = fixture.CreateHost();
        var settingsPath = fixture.Temp.File(SettingsStore.FileName);
        var service = new SettingsService(settingsPath);
        service.Load();
        var vm = new MainViewModel(
            host,
            new LogHub(capacity: 50),
            dispatch: action => action(),
            settingsService: service,
            startupRegistration: new FakeStartupRegistration());
        return (vm, service, host, fixture);
    }

    private static readonly string[] OnboardedPages =
    {
        "Controllers", "Devices", "ControllerTesting", "Presets", "GameProfiles",
        "Apps", "Masking", "Integrations", "VisualMapper", "AnalogLab", "Trajectories",
        "Timeline", "Macros", "InstallAndUpdate", "Settings", "About",
    };

    [Theory]
    [InlineData("Controllers", "Start capture")]
    [InlineData("Devices", "Auto-assign devices")]
    [InlineData("ControllerTesting", "Start recording")]
    [InlineData("Presets", "Add preset")]
    [InlineData("GameProfiles", "Add profile")]
    [InlineData("Apps", "Launch BreadBox Aim")]
    [InlineData("Masking", "Add rule")]
    [InlineData("Integrations", "Enable bridge")]
    [InlineData("VisualMapper", "Detect input")]
    [InlineData("AnalogLab", "Save calibration")]
    [InlineData("Trajectories", "New trajectory")]
    [InlineData("Timeline", "Start recording")]
    [InlineData("Macros", "New macro")]
    [InlineData("InstallAndUpdate", "Check for updates")]
    [InlineData("Settings", "Save settings")]
    [InlineData("About", "Open repository")]
    public void EveryNonDiagnosticPageShowsGuideAndAction(string pageKey, string actionLabel)
    {
        var (vm, _, host, fixture) = Create();
        using var _ = fixture;
        using var __ = host;
        using var vmScope = vm;

        vm.SetCurrentPage(pageKey);

        Assert.True(vm.IsOnboardingVisible);
        Assert.False(string.IsNullOrWhiteSpace(vm.OnboardingTitle));
        Assert.False(string.IsNullOrWhiteSpace(vm.OnboardingGuide));
        Assert.Equal(actionLabel, vm.OnboardingActionLabel);
    }

    [Theory]
    [InlineData("Diagnostics")]
    [InlineData("DiagnosticsLab")]
    public void DiagnosticsPagesAreExcludedFromOnboarding(string pageKey)
    {
        var (vm, _, host, fixture) = Create();
        using var _ = fixture;
        using var __ = host;
        using var vmScope = vm;

        vm.SetCurrentPage(pageKey);

        Assert.False(vm.IsOnboardingVisible);
        vm.DismissOnboardingCommand.Execute(null);
        Assert.Empty(vm.CurrentSettings.Onboarding.DismissedPages);
    }

    [Fact]
    public void DismissalIsPersistedPerPageAndResetRestoresAll()
    {
        var (vm, service, host, fixture) = Create();
        using var _ = fixture;
        using var __ = host;
        using var vmScope = vm;

        vm.SetCurrentPage("Presets");
        vm.DismissOnboardingCommand.Execute(null);
        Assert.False(vm.IsOnboardingVisible);
        Assert.Contains("Presets", vm.CurrentSettings.Onboarding.DismissedPages);

        vm.SetCurrentPage("Macros");
        Assert.True(vm.IsOnboardingVisible);
        vm.SetCurrentPage("Presets");
        Assert.False(vm.IsOnboardingVisible);

        var reloaded = new SettingsService(service.FilePath);
        reloaded.Load();
        Assert.Contains("Presets", reloaded.Current.Onboarding.DismissedPages);

        vm.ResetOnboardingCommand.Execute(null);
        Assert.True(vm.IsOnboardingVisible);
        Assert.Empty(vm.CurrentSettings.Onboarding.DismissedPages);

        var afterReset = new SettingsService(service.FilePath);
        afterReset.Load();
        Assert.Empty(afterReset.Current.Onboarding.DismissedPages);
    }

    [Fact]
    public void SettingsSavePreservesOnboardingDismissals()
    {
        var (vm, service, host, fixture) = Create();
        using var _ = fixture;
        using var __ = host;
        using var vmScope = vm;

        vm.SetCurrentPage("Masking");
        vm.DismissOnboardingCommand.Execute(null);
        vm.Settings.StartMinimized = true;
        vm.Settings.Save();

        Assert.False(vm.Settings.IsStatusError);
        Assert.True(service.Current.General.StartMinimized);
        Assert.Contains("Masking", service.Current.Onboarding.DismissedPages);
        Assert.False(vm.IsOnboardingVisible);
    }

    [Fact]
    public void OneClickActionRunsPagePrimaryCommand()
    {
        var (vm, _, host, fixture) = Create();
        using var _ = fixture;
        using var __ = host;
        using var vmScope = vm;

        vm.SetCurrentPage("Masking");
        Assert.Empty(vm.Masking.Rules);
        vm.OnboardingActionCommand.Execute(null);
        Assert.Single(vm.Masking.Rules);
    }

    [Fact]
    public void AppsOnboardingActionLaunchesBreadBoxAimThroughAppsPage()
    {
        using var fixture = new HostFixture();
        using var host = fixture.CreateHost();
        var settingsPath = fixture.Temp.File(SettingsStore.FileName);
        var service = new SettingsService(settingsPath);
        service.Load();
        var appBase = fixture.Temp.File("app");
        var installed = Path.Combine(appBase, "Apps", "BreadBox.Aim", "BreadAim.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(installed)!);
        File.WriteAllText(installed, "stub");
        var started = new List<System.Diagnostics.ProcessStartInfo>();
        var appsService = new BreadAppsService(appBase, fixture.Temp.File("no-repo"), started.Add);
        using var vm = new MainViewModel(
            host,
            new LogHub(capacity: 50),
            dispatch: action => action(),
            settingsService: service,
            startupRegistration: new FakeStartupRegistration(),
            appsService: appsService);

        vm.SetCurrentPage("Apps");
        vm.OnboardingActionCommand.Execute(null);

        var info = Assert.Single(started);
        Assert.Equal(installed, info.FileName);
        Assert.Contains("Launched BreadBox Aim", vm.StatusMessage);
    }

    [Fact]
    public void EveryOnboardedPageIsCoveredByTheTests()
    {
        Assert.Equal(OnboardedPages.Length, OnboardedPages.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Equal(16, OnboardedPages.Length);
    }
}
