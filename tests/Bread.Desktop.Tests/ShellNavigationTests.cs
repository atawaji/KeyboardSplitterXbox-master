namespace Bread.Desktop.Tests;

using System.Xml.Linq;
using Bread.Application;
using Bread.Application.Logging;
using Bread.Application.Settings;
using Bread.Application.Tests;
using Bread.Core.Settings;
using Bread.Desktop.Services;
using Bread.Desktop.ViewModels;
using Bread.Desktop.Views;

public sealed class ShellNavigationTests
{
    private static readonly XNamespace Avalonia = "https://github.com/avaloniaui";
    private static readonly XNamespace ShadUi = "clr-namespace:ShadUI;assembly=ShadUI";

    private sealed class FakeStartupRegistration : IStartupRegistration
    {
        public bool IsEnabled() => false;

        public bool SetEnabled(bool enabled, out string? error)
        {
            error = null;
            return true;
        }
    }

    private static (MainViewModel Vm, SettingsService Service, BreadHost Host, HostFixture Fixture) Create(
        Action<string>? seedSettingsFile = null)
    {
        var fixture = new HostFixture();
        var host = fixture.CreateHost();
        var settingsPath = fixture.Temp.File(SettingsStore.FileName);
        seedSettingsFile?.Invoke(settingsPath);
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

    [Fact]
    public void FreshProfileLoadsWithoutRetiredUiModeAndSavesCleanly()
    {
        var (vm, service, host, fixture) = Create();
        using var _ = fixture;
        using var __ = host;
        using var vmScope = vm;

        vm.Settings.StartMinimized = true;
        vm.Settings.Save();

        Assert.False(vm.Settings.IsStatusError);
        Assert.True(service.Current.General.StartMinimized);
        Assert.False(File.ReadAllText(service.FilePath).Contains("uiMode", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void LegacyUiModeProfileLoadsAndIsDroppedOnSave()
    {
        var (vm, service, host, fixture) = Create(path =>
            File.WriteAllText(
                path,
                "{ \"schemaVersion\": 1, \"general\": { \"theme\": \"Dark\", \"uiMode\": \"Simple\" } }"));
        using var _ = fixture;
        using var __ = host;
        using var vmScope = vm;

        Assert.Equal("Dark", service.Current.General.Theme);

        vm.Settings.CloseToTray = false;
        vm.Settings.Save();

        Assert.False(vm.Settings.IsStatusError);
        Assert.False(service.Current.General.CloseToTray);
        Assert.False(File.ReadAllText(service.FilePath).Contains("uiMode", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ShellNavigationDoesNotResolveRetiredHomePage()
    {
        Assert.False(ShellNavigation.TryResolve("Home", out _));
        Assert.True(ShellNavigation.TryResolve(ShellNavigation.Controllers, out var pageType));
        Assert.Equal("ControllersPage", pageType.Name);
    }

    [Fact]
    public void ShellNavigationResolvesAppsPage()
    {
        Assert.Equal("Apps", ShellNavigation.Apps);
        Assert.True(ShellNavigation.TryResolve(ShellNavigation.Apps, out var pageType));
        Assert.Equal(typeof(Bread.Desktop.Views.Pages.AppsPage), pageType);
    }

    [Fact]
    public void MainWindowSnapshotHasNoSimpleModeSwitcherOrHomeNavigation()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "UiSnapshot", "MainWindow.axaml");
        Assert.True(File.Exists(path), $"MainWindow snapshot not found at '{path}'.");
        var document = XDocument.Load(path);

        var sidebarItems = document.Descendants(ShadUi + "SidebarItem").ToList();
        Assert.DoesNotContain(sidebarItems, item => (string?)item.Attribute("Content") == "Home");
        Assert.Contains(sidebarItems, item => (string?)item.Attribute("Tag") == "Controllers");
        Assert.Contains(sidebarItems, item => (string?)item.Attribute("Tag") == "GameProfiles");
        Assert.Contains(sidebarItems, item => (string?)item.Attribute("Tag") == "Apps");
        Assert.Contains(sidebarItems, item => (string?)item.Attribute("Tag") == "Macros");

        var tags = sidebarItems.Select(item => (string?)item.Attribute("Tag")).ToList();
        var gameProfilesIndex = tags.IndexOf("GameProfiles");
        var appsIndex = tags.IndexOf("Apps");
        var maskingIndex = tags.IndexOf("Masking");
        Assert.True(appsIndex == gameProfilesIndex + 1, "Apps must follow Game Profiles in the navigation list.");
        Assert.True(maskingIndex == appsIndex + 1, "Apps must precede Masking in the navigation list.");
        var appsItem = sidebarItems[appsIndex];
        Assert.Equal("Apps", (string?)appsItem.Attribute("Content"));
        Assert.Contains(appsItem.Descendants(), element =>
            element.Name.LocalName == "SymbolIcon"
            && (string?)element.Attribute("Symbol") == "Apps24");

        var radioButtons = document.Descendants(Avalonia + "RadioButton").ToList();
        Assert.DoesNotContain(radioButtons, item =>
            (string?)item.Attribute("Content") is "Simple" or "Expert");

        Assert.DoesNotContain(
            document.Descendants().Attributes(),
            attribute => attribute.Value.Contains("IsSimpleMode", StringComparison.Ordinal)
                || attribute.Value.Contains("IsExpertMode", StringComparison.Ordinal));
    }

    [Fact]
    public void NavigateCommandRaisesRequestedKey()
    {
        var (vm, _, host, fixture) = Create();
        using var _ = fixture;
        using var __ = host;
        using var vmScope = vm;
        var navigation = new List<string>();
        vm.NavigationRequested += (_, key) => navigation.Add(key);

        vm.NavigateCommand.Execute("Devices");
        vm.NavigateCommand.Execute("ControllerTesting");
        vm.NavigateCommand.Execute(" ");

        Assert.Equal(new[] { "Devices", "ControllerTesting" }, navigation);
    }
}
