namespace Bread.Desktop.Tests;

using System.Diagnostics;
using System.Reflection;
using System.Xml.Linq;
using Bread.Application.Tests;
using Bread.Desktop.Services;
using Bread.Desktop.ViewModels;
using Bread.Desktop.Views;
using Bread.Desktop.Views.Pages;

public sealed class BreadAppsServiceTests
{
    private static string CreateRepositoryLayout(string root)
    {
        var project = Path.Combine(
            root,
            "src",
            "Bread.Apps",
            "BreadBox.Aim",
            "src",
            "Bread.Aim.App",
            "Bread.Aim.App.csproj");
        Directory.CreateDirectory(Path.GetDirectoryName(project)!);
        File.WriteAllText(project, "<Project />");
        return project;
    }

    [Fact]
    public void Catalog_DescribesBreadBoxAimAsStandaloneIntegrationApp()
    {
        var app = BreadAppsCatalog.BreadBoxAim;
        Assert.Equal("breadbox.aim", BreadAppsCatalog.BreadBoxAimId);
        Assert.Equal("BreadBox Aim", app.Name);
        Assert.Equal("BreadBox.Aim", app.InstallFolderName);
        Assert.Equal("BreadAim.exe", app.ExecutableFileName);
        Assert.Equal(
            "src\\Bread.Apps\\BreadBox.Aim\\src\\Bread.Aim.App\\Bread.Aim.App.csproj",
            app.RepositoryProjectRelativePath);
        Assert.Contains("standalone", app.Summary, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("integrations bridge", app.Summary, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(app, Assert.Single(BreadAppsCatalog.All));
    }

    [Fact]
    public void InstalledPaths_ResolveUnderAppsBesideBread()
    {
        using var fixture = new HostFixture();
        var service = new BreadAppsService(appBaseDirectory: fixture.Temp.Path);
        var app = BreadAppsCatalog.BreadBoxAim;

        Assert.Equal(Path.Combine(fixture.Temp.Path, "Apps"), service.AppsDirectory);
        Assert.Equal(
            Path.Combine(fixture.Temp.Path, "Apps", "BreadBox.Aim", "BreadAim.exe"),
            service.GetInstalledExecutablePath(app));
        Assert.Equal(
            Path.Combine(fixture.Temp.Path, "Apps", "BreadBox.Aim"),
            service.GetInstalledFolderPath(app));
    }

    [Fact]
    public void FindExecutable_PrefersInstalledCopyOverRepositoryBuilds()
    {
        using var fixture = new HostFixture();
        var appBase = fixture.Temp.File("app");
        var repo = fixture.Temp.File("repo");
        Directory.CreateDirectory(appBase);
        CreateRepositoryLayout(repo);
        var published = Path.Combine(
            repo, "src", "Bread.Apps", "BreadBox.Aim", "publish", "directml", "BreadAim.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(published)!);
        File.WriteAllText(published, "stub");

        var service = new BreadAppsService(appBase, repo);
        Assert.Equal(published, service.FindExecutable(BreadAppsCatalog.BreadBoxAim));

        var installed = service.GetInstalledExecutablePath(BreadAppsCatalog.BreadBoxAim);
        Directory.CreateDirectory(Path.GetDirectoryName(installed)!);
        File.WriteAllText(installed, "stub");
        Assert.Equal(installed, service.FindExecutable(BreadAppsCatalog.BreadBoxAim));
    }

    [Fact]
    public void FindExecutable_FallsBackThroughRepositoryCandidatesInOrder()
    {
        using var fixture = new HostFixture();
        var appBase = fixture.Temp.File("app");
        var repo = fixture.Temp.File("repo");
        Directory.CreateDirectory(appBase);
        CreateRepositoryLayout(repo);

        var appRoot = Path.Combine(repo, "src", "Bread.Apps", "BreadBox.Aim");
        var debug = Path.Combine(
            appRoot, "src", "Bread.Aim.App", "bin", "Debug", "net10.0-windows", "win-x64", "BreadAim.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(debug)!);
        File.WriteAllText(debug, "stub");

        var service = new BreadAppsService(appBase, repo);
        Assert.Equal(debug, service.FindExecutable(BreadAppsCatalog.BreadBoxAim));

        var release = Path.Combine(
            appRoot, "src", "Bread.Aim.App", "bin", "Release", "net10.0-windows", "win-x64", "BreadAim.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(release)!);
        File.WriteAllText(release, "stub");
        Assert.Equal(release, service.FindExecutable(BreadAppsCatalog.BreadBoxAim));

        var cuda = Path.Combine(appRoot, "publish", "cuda", "BreadAim.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(cuda)!);
        File.WriteAllText(cuda, "stub");
        Assert.Equal(cuda, service.FindExecutable(BreadAppsCatalog.BreadBoxAim));

        var directml = Path.Combine(appRoot, "publish", "directml", "BreadAim.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(directml)!);
        File.WriteAllText(directml, "stub");
        Assert.Equal(directml, service.FindExecutable(BreadAppsCatalog.BreadBoxAim));
    }

    [Fact]
    public void FindExecutable_ReturnsNullWhenNothingExists()
    {
        using var fixture = new HostFixture();
        var service = new BreadAppsService(appBaseDirectory: fixture.Temp.Path);
        Assert.Null(service.FindExecutable(BreadAppsCatalog.BreadBoxAim));
    }

    [Fact]
    public void ResolveRepositoryRoot_FindsExplicitRootAndWalksUpFromAppBase()
    {
        using var fixture = new HostFixture();
        var repo = fixture.Temp.File("repo");
        var project = CreateRepositoryLayout(repo);
        var nestedAppBase = Path.Combine(repo, "src", "Bread.Desktop", "bin", "x64", "Debug");
        Directory.CreateDirectory(nestedAppBase);

        var explicitService = new BreadAppsService(fixture.Temp.Path, repo);
        Assert.Equal(repo, explicitService.ResolveRepositoryRoot());
        Assert.Equal(project, explicitService.FindProjectFile(BreadAppsCatalog.BreadBoxAim));

        var walkingService = new BreadAppsService(nestedAppBase);
        Assert.Equal(repo, walkingService.ResolveRepositoryRoot());
        Assert.Equal(project, walkingService.FindProjectFile(BreadAppsCatalog.BreadBoxAim));
    }

    [Fact]
    public void FindProjectFile_ReturnsNullWhenProjectIsMissing()
    {
        using var fixture = new HostFixture();
        var repo = fixture.Temp.File("repo");
        Directory.CreateDirectory(repo);
        var service = new BreadAppsService(fixture.Temp.Path, repo);
        Assert.Null(service.FindProjectFile(BreadAppsCatalog.BreadBoxAim));
    }

    [Fact]
    public void Launch_WhenNotBuilt_ReturnsActionableFailureWithoutStartingProcess()
    {
        using var fixture = new HostFixture();
        var started = new List<ProcessStartInfo>();
        var service = new BreadAppsService(
            appBaseDirectory: fixture.Temp.Path,
            repositoryRoot: fixture.Temp.File("no-repo"),
            processStarter: started.Add);

        var result = service.Launch(BreadAppsCatalog.BreadBoxAim);

        Assert.False(result.Success);
        Assert.Contains("not built yet", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(started);
    }

    [Fact]
    public void Launch_StartsInstalledExecutableWithShellExecute()
    {
        using var fixture = new HostFixture();
        var started = new List<ProcessStartInfo>();
        var service = new BreadAppsService(
            appBaseDirectory: fixture.Temp.Path,
            repositoryRoot: fixture.Temp.File("no-repo"),
            processStarter: started.Add);
        var installed = service.GetInstalledExecutablePath(BreadAppsCatalog.BreadBoxAim);
        Directory.CreateDirectory(Path.GetDirectoryName(installed)!);
        File.WriteAllText(installed, "stub");

        var result = service.Launch(BreadAppsCatalog.BreadBoxAim);

        Assert.True(result.Success);
        Assert.Contains("Launched BreadBox Aim", result.Message);
        var info = Assert.Single(started);
        Assert.Equal(installed, info.FileName);
        Assert.True(info.UseShellExecute);
        Assert.Equal(Path.GetDirectoryName(installed), info.WorkingDirectory);
    }

    [Fact]
    public void Launch_WhenStarterThrows_ReportsFailure()
    {
        using var fixture = new HostFixture();
        var service = new BreadAppsService(
            appBaseDirectory: fixture.Temp.Path,
            repositoryRoot: fixture.Temp.File("no-repo"),
            processStarter: _ => throw new InvalidOperationException("shell unavailable"));
        var installed = service.GetInstalledExecutablePath(BreadAppsCatalog.BreadBoxAim);
        Directory.CreateDirectory(Path.GetDirectoryName(installed)!);
        File.WriteAllText(installed, "stub");

        var result = service.Launch(BreadAppsCatalog.BreadBoxAim);

        Assert.False(result.Success);
        Assert.Contains("Launching BreadBox Aim failed: shell unavailable", result.Message);
    }

    [Fact]
    public void OpenFolder_CreatesInstalledFolderAndStartsShell()
    {
        using var fixture = new HostFixture();
        var started = new List<ProcessStartInfo>();
        var service = new BreadAppsService(
            appBaseDirectory: fixture.Temp.Path,
            repositoryRoot: fixture.Temp.File("no-repo"),
            processStarter: started.Add);
        var expectedFolder = service.GetInstalledFolderPath(BreadAppsCatalog.BreadBoxAim);
        Assert.False(Directory.Exists(expectedFolder));

        var result = service.OpenFolder(BreadAppsCatalog.BreadBoxAim);

        Assert.True(result.Success);
        Assert.Contains("Opened the BreadBox Aim folder.", result.Message);
        Assert.True(Directory.Exists(expectedFolder));
        var info = Assert.Single(started);
        Assert.Equal(expectedFolder, info.FileName);
        Assert.True(info.UseShellExecute);
    }

    [Fact]
    public void OpenFolder_UsesDevelopmentExecutableFolderWhenPresent()
    {
        using var fixture = new HostFixture();
        var started = new List<ProcessStartInfo>();
        var repo = fixture.Temp.File("repo");
        CreateRepositoryLayout(repo);
        var published = Path.Combine(
            repo, "src", "Bread.Apps", "BreadBox.Aim", "publish", "directml", "BreadAim.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(published)!);
        File.WriteAllText(published, "stub");
        var service = new BreadAppsService(fixture.Temp.Path, repo, processStarter: started.Add);

        var result = service.OpenFolder(BreadAppsCatalog.BreadBoxAim);

        Assert.True(result.Success);
        Assert.Equal(Path.GetDirectoryName(published), Assert.Single(started).FileName);
    }

    [Fact]
    public void OpenFolder_WhenStarterThrows_ReportsFailure()
    {
        using var fixture = new HostFixture();
        var service = new BreadAppsService(
            appBaseDirectory: fixture.Temp.Path,
            repositoryRoot: fixture.Temp.File("no-repo"),
            processStarter: _ => throw new UnauthorizedAccessException("denied"));

        var result = service.OpenFolder(BreadAppsCatalog.BreadBoxAim);

        Assert.False(result.Success);
        Assert.Contains("Opening the BreadBox Aim folder failed: denied", result.Message);
    }

    [Fact]
    public async Task BuildAsync_WithoutProject_ReturnsFailureWithoutRunningBuilder()
    {
        using var fixture = new HostFixture();
        var builderCalls = 0;
        var service = new BreadAppsService(
            appBaseDirectory: fixture.Temp.Path,
            repositoryRoot: fixture.Temp.File("no-repo"),
            buildRunner: (_, _, _) =>
            {
                builderCalls++;
                return Task.FromResult(new BreadAppBuildResult(true, "should not run"));
            });

        var result = await service.BuildAsync(BreadAppsCatalog.BreadBoxAim);

        Assert.False(result.Success);
        Assert.Contains("project was not found", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, builderCalls);
    }

    [Fact]
    public async Task BuildAsync_PassesResolvedProjectAndReturnsBuilderResult()
    {
        using var fixture = new HostFixture();
        var repo = fixture.Temp.File("repo");
        var project = CreateRepositoryLayout(repo);
        string? seenProject = null;
        var service = new BreadAppsService(
            appBaseDirectory: fixture.Temp.Path,
            repositoryRoot: repo,
            buildRunner: (app, projectFile, _) =>
            {
                seenProject = projectFile;
                return Task.FromResult(new BreadAppBuildResult(true, $"Built {app.Name}."));
            });

        var result = await service.BuildAsync(BreadAppsCatalog.BreadBoxAim);

        Assert.True(result.Success);
        Assert.Equal("Built BreadBox Aim.", result.Message);
        Assert.Equal(project, seenProject);
    }

    [Fact]
    public async Task BuildAsync_WhenBuilderThrows_ReportsFailure()
    {
        using var fixture = new HostFixture();
        var repo = fixture.Temp.File("repo");
        CreateRepositoryLayout(repo);
        var service = new BreadAppsService(
            appBaseDirectory: fixture.Temp.Path,
            repositoryRoot: repo,
            buildRunner: (_, _, _) => throw new InvalidOperationException("dotnet missing"));

        var result = await service.BuildAsync(BreadAppsCatalog.BreadBoxAim);

        Assert.False(result.Success);
        Assert.Contains("Building BreadBox Aim failed: dotnet missing", result.Message);
    }
}

public sealed class AppsViewModelTests
{
    private static (AppsViewModel Vm, StatusRecorder Status, List<ProcessStartInfo> Started) Create(
        string appBase,
        string? repo = null,
        Func<BreadAppDefinition, string, CancellationToken, Task<BreadAppBuildResult>>? buildRunner = null,
        Action<Action>? dispatch = null)
    {
        var started = new List<ProcessStartInfo>();
        var service = new BreadAppsService(appBase, repo, started.Add, buildRunner);
        var status = new StatusRecorder();
        var vm = new AppsViewModel(status.Report, dispatch ?? (action => action()), service);
        return (vm, status, started);
    }

    [Fact]
    public void Constructor_RequiresStatusAndDispatch()
    {
        Assert.Throws<ArgumentNullException>(() => new AppsViewModel(null!, _ => { }));
        Assert.Throws<ArgumentNullException>(() => new AppsViewModel((_, _) => { }, null!));
    }

    [Fact]
    public void Constructor_PopulatesCatalogAndNotBuiltState()
    {
        using var fixture = new HostFixture();
        var (vm, _, _) = Create(fixture.Temp.Path);
        using var _vm = vm;

        Assert.True(vm.HasApps);
        var item = Assert.Single(vm.Apps);
        Assert.Equal("BreadBox Aim", item.Name);
        Assert.Equal(BreadAppsCatalog.BreadBoxAim.Summary, item.Summary);
        Assert.False(item.HasExecutable);
        Assert.Equal("Not built", item.StatusText);
        Assert.Equal("Launch", item.LaunchText);
        Assert.Equal(
            Path.Combine(fixture.Temp.Path, "Apps", "BreadBox.Aim", "BreadAim.exe"),
            item.ExecutablePathText);
        Assert.True(item.LaunchCommand.CanExecute(null));
        Assert.True(item.OpenFolderCommand.CanExecute(null));
        Assert.True(item.BuildCommand.CanExecute(null));
        Assert.True(vm.LaunchFirstCommand.CanExecute(null));
    }

    [Fact]
    public void ReadyApp_ReportsExecutableAndLaunchesThroughCommand()
    {
        using var fixture = new HostFixture();
        var (vm, status, started) = Create(fixture.Temp.Path);
        using var _vm = vm;
        var item = vm.Apps[0];
        var installed = Path.Combine(fixture.Temp.Path, "Apps", "BreadBox.Aim", "BreadAim.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(installed)!);
        File.WriteAllText(installed, "stub");

        vm.Refresh();

        Assert.True(item.HasExecutable);
        Assert.Equal("Ready to launch", item.StatusText);
        Assert.Equal(installed, item.ExecutablePathText);

        item.LaunchCommand.Execute(null);

        Assert.Equal(installed, Assert.Single(started).FileName);
        var entry = status.Last;
        Assert.False(entry.IsError);
        Assert.Contains("Launched BreadBox Aim", entry.Message);
    }

    [Fact]
    public void MissingAppLaunch_ReportsError()
    {
        using var fixture = new HostFixture();
        var (vm, status, started) = Create(fixture.Temp.Path);
        using var _vm = vm;

        vm.LaunchFirstCommand.Execute(null);

        Assert.Empty(started);
        var entry = status.Last;
        Assert.True(entry.IsError);
        Assert.Contains("not built yet", entry.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void OpenFolderCommand_CreatesFolderAndReportsSuccess()
    {
        using var fixture = new HostFixture();
        var (vm, status, started) = Create(fixture.Temp.Path);
        using var _vm = vm;

        vm.Apps[0].OpenFolderCommand.Execute(null);

        var folder = Path.Combine(fixture.Temp.Path, "Apps", "BreadBox.Aim");
        Assert.True(Directory.Exists(folder));
        Assert.Equal(folder, Assert.Single(started).FileName);
        Assert.False(status.Last.IsError);
    }

    [Fact]
    public async Task BuildCommand_TracksBusyStateAndRefreshesAfterCompletion()
    {
        using var fixture = new HostFixture();
        var repo = fixture.Temp.File("repo");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(
            repo, "src", "Bread.Apps", "BreadBox.Aim", "src", "Bread.Aim.App", "Bread.Aim.App.csproj"))!);
        File.WriteAllText(
            Path.Combine(repo, "src", "Bread.Apps", "BreadBox.Aim", "src", "Bread.Aim.App", "Bread.Aim.App.csproj"),
            "<Project />");

        var buildGate = new TaskCompletionSource<BreadAppBuildResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var dispatchDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var installed = Path.Combine(fixture.Temp.Path, "Apps", "BreadBox.Aim", "BreadAim.exe");
        string? seenProject = null;
        var (vm, status, _) = Create(
            fixture.Temp.Path,
            repo,
            buildRunner: (_, project, _) =>
            {
                seenProject = project;
                return buildGate.Task;
            },
            dispatch: action =>
            {
                action();
                dispatchDone.TrySetResult();
            });
        using var _vm = vm;
        var item = vm.Apps[0];
        var changed = ViewModelTestHelpers.RecordPropertyChanged(item);

        item.BuildCommand.Execute(null);

        Assert.True(item.IsBusy);
        Assert.Equal("Working...", item.LaunchText);
        Assert.False(item.LaunchCommand.CanExecute(null));
        Assert.False(item.OpenFolderCommand.CanExecute(null));
        Assert.False(item.BuildCommand.CanExecute(null));
        Assert.False(vm.LaunchFirstCommand.CanExecute(null));
        Assert.Contains(nameof(BreadAppItemViewModel.IsBusy), changed);
        Assert.Contains(nameof(BreadAppItemViewModel.LaunchText), changed);

        Directory.CreateDirectory(Path.GetDirectoryName(installed)!);
        File.WriteAllText(installed, "stub");
        buildGate.SetResult(new BreadAppBuildResult(true, "Built BreadBox Aim."));
        await dispatchDone.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.False(item.IsBusy);
        Assert.Equal("Launch", item.LaunchText);
        Assert.True(item.HasExecutable);
        Assert.Equal("Ready to launch", item.StatusText);
        Assert.Equal("Built BreadBox Aim.", status.Last.Message);
        Assert.False(status.Last.IsError);
        Assert.True(vm.LaunchFirstCommand.CanExecute(null));
        Assert.NotNull(seenProject);
        Assert.EndsWith("Bread.Aim.App.csproj", seenProject, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BuildCommand_FailureReportsErrorAndReleasesBusyState()
    {
        using var fixture = new HostFixture();
        var repo = fixture.Temp.File("repo");
        var project = Path.Combine(
            repo, "src", "Bread.Apps", "BreadBox.Aim", "src", "Bread.Aim.App", "Bread.Aim.App.csproj");
        Directory.CreateDirectory(Path.GetDirectoryName(project)!);
        File.WriteAllText(project, "<Project />");
        var dispatchDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (vm, status, _) = Create(
            fixture.Temp.Path,
            repo,
            buildRunner: (_, _, _) =>
                Task.FromResult(new BreadAppBuildResult(false, "Building BreadBox Aim failed (exit code 1).")),
            dispatch: action =>
            {
                action();
                dispatchDone.TrySetResult();
            });
        using var _vm = vm;
        var item = vm.Apps[0];

        item.BuildCommand.Execute(null);
        await dispatchDone.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.False(item.IsBusy);
        Assert.True(status.Last.IsError);
        Assert.Equal("Building BreadBox Aim failed (exit code 1).", status.Last.Message);
        Assert.False(item.HasExecutable);
    }

    [Fact]
    public async Task BuildingItem_IgnoresLaunchAndBuildUntilFinished()
    {
        using var fixture = new HostFixture();
        var repo = fixture.Temp.File("repo");
        var project = Path.Combine(
            repo, "src", "Bread.Apps", "BreadBox.Aim", "src", "Bread.Aim.App", "Bread.Aim.App.csproj");
        Directory.CreateDirectory(Path.GetDirectoryName(project)!);
        File.WriteAllText(project, "<Project />");
        var gate = new TaskCompletionSource<BreadAppBuildResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var dispatchDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new List<ProcessStartInfo>();
        var status = new StatusRecorder();
        var service = new BreadAppsService(
            fixture.Temp.Path,
            repo,
            started.Add,
            (_, _, _) => gate.Task);
        using var vm = new AppsViewModel(
            status.Report,
            action =>
            {
                action();
                dispatchDone.TrySetResult();
            },
            service);
        var item = vm.Apps[0];

        item.BuildCommand.Execute(null);

        // Commands are disabled while busy, so direct Execute calls are no-ops.
        item.LaunchCommand.Execute(null);
        item.OpenFolderCommand.Execute(null);
        item.BuildCommand.Execute(null);
        Assert.Empty(started);
        Assert.Empty(status.Entries);

        gate.SetResult(new BreadAppBuildResult(true, "Built."));
        await dispatchDone.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(item.IsBusy);
    }

    [Fact]
    public async Task Dispose_PreventsLateBuildCompletionFromTouchingItems()
    {
        using var fixture = new HostFixture();
        var repo = fixture.Temp.File("repo");
        var project = Path.Combine(
            repo, "src", "Bread.Apps", "BreadBox.Aim", "src", "Bread.Aim.App", "Bread.Aim.App.csproj");
        Directory.CreateDirectory(Path.GetDirectoryName(project)!);
        File.WriteAllText(project, "<Project />");
        var gate = new TaskCompletionSource<BreadAppBuildResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var dispatchDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (vm, status, _) = Create(
            fixture.Temp.Path,
            repo,
            buildRunner: (_, _, _) => gate.Task,
            dispatch: action =>
            {
                action();
                dispatchDone.TrySetResult();
            });
        var item = vm.Apps[0];

        item.BuildCommand.Execute(null);
        Assert.True(item.IsBusy);
        vm.Dispose();
        vm.Dispose();

        gate.SetResult(new BreadAppBuildResult(true, "Built."));
        await dispatchDone.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(item.IsBusy);
        Assert.Empty(status.Entries);

        // Refresh is a no-op after disposal.
        var path = Path.Combine(fixture.Temp.Path, "Apps", "BreadBox.Aim", "BreadAim.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "stub");
        vm.Refresh();
        Assert.False(item.HasExecutable);
    }
}

public sealed class AppsPageContractTests
{
    private static readonly XNamespace Avalonia = "https://github.com/avaloniaui";
    private static readonly XNamespace Xaml = "http://schemas.microsoft.com/winfx/2006/xaml";

    private static readonly Lazy<XDocument> Page = new(
        () => Load("AppsPage.axaml"),
        LazyThreadSafetyMode.ExecutionAndPublication);

    private static XDocument Load(string fileName)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "UiSnapshot", fileName);
        Assert.True(File.Exists(path), $"UI snapshot not found at '{path}'.");
        return XDocument.Load(path);
    }

    private static XElement Root => Page.Value.Root!;

    private static IEnumerable<XElement> AllElements() => Root.DescendantsAndSelf();

    private static string? Attr(XElement element, string name) => (string?)element.Attribute(name);

    private static IReadOnlyList<string> ElementClasses(XElement element) =>
        ((string?)element.Attribute("Classes") ?? string.Empty)
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    private static bool HasClass(XElement element, string className) =>
        ElementClasses(element).Contains(className, StringComparer.Ordinal);

    private static string? BindingPath(string? value)
    {
        var trimmed = value?.Trim();
        if (trimmed is null
            || !trimmed.StartsWith("{Binding", StringComparison.Ordinal)
            || !trimmed.EndsWith("}", StringComparison.Ordinal))
        {
            return null;
        }

        var inner = trimmed["{Binding".Length..^1].Trim();
        if (inner.Length == 0)
        {
            return string.Empty;
        }

        var first = inner.Split(',')[0].Trim();
        return first.Contains('=') ? string.Empty : first;
    }

    private static bool HasPublicMember(Type type, string name) =>
        type.GetProperty(name, BindingFlags.Public | BindingFlags.Instance) is not null;

    [Fact]
    public void Page_IsAUserControlWithCentredPageColumn()
    {
        Assert.Equal("UserControl", Root.Name.LocalName);
        Assert.Equal("Bread.Desktop.Views.Pages.AppsPage", (string?)Root.Attribute(Xaml + "Class"));

        var grid = Root.Elements(Avalonia + "Grid").Single();
        Assert.Equal("{StaticResource PageContentPadding}", Attr(grid, "Margin"));
        Assert.Equal("{StaticResource PageContentMaxWidth}", Attr(grid, "MaxWidth"));
        Assert.Equal("Stretch", Attr(grid, "HorizontalAlignment"));
    }

    [Fact]
    public void Header_DescribesStandaloneApps()
    {
        var title = AllElements().Single(element =>
            element.Name == Avalonia + "TextBlock" && HasClass(element, "PageTitleText"));
        Assert.Equal("Apps", Attr(title, "Text"));

        var subtitle = AllElements().Single(element =>
            element.Name == Avalonia + "TextBlock" && HasClass(element, "PageSubtitleText"));
        Assert.Contains("standalone", Attr(subtitle, "Text"), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("integrations bridge", Attr(subtitle, "Text"), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void List_BindsAppsCollectionAndItemTemplateContract()
    {
        var itemsControl = AllElements().Single(element =>
            element.Name == Avalonia + "ItemsControl"
            && BindingPath(Attr(element, "ItemsSource")) is not null);
        Assert.Equal("Apps.Apps", BindingPath(Attr(itemsControl, "ItemsSource")));

        var template = itemsControl.Element(Avalonia + "ItemsControl.ItemTemplate")!
            .Element(Avalonia + "DataTemplate")!;
        var bindings = template.DescendantsAndSelf()
            .SelectMany(element => element.Attributes()
                .Select(attribute => (Element: element, Attribute: attribute, Path: BindingPath(attribute.Value)))
                .Where(entry => entry.Path is not null))
            .ToList();

        var expected = new[]
        {
            "Name", "Summary", "StatusText", "HasExecutable", "ExecutablePathText",
            "LaunchText", "LaunchCommand", "OpenFolderCommand", "BuildCommand",
        };
        foreach (var path in expected)
        {
            Assert.Contains(bindings, binding => binding.Path == path);
            Assert.True(
                HasPublicMember(typeof(BreadAppItemViewModel), path),
                $"AppsPage item template binds unknown '{path}'.");
        }

        Assert.All(bindings, binding =>
            Assert.True(
                binding.Path is not null && HasPublicMember(typeof(BreadAppItemViewModel), binding.Path),
                $"Unknown item-template binding '{binding.Path}'."));
    }

    [Fact]
    public void PageBindings_ResolveToAppsViewModelOrMainShellNavigation()
    {
        var bindings = AllElements()
            .Where(element => !element.Ancestors(Avalonia + "DataTemplate").Any())
            .SelectMany(element => element.Attributes()
                .Select(attribute => (Element: element, Path: BindingPath(attribute.Value)))
                .Where(entry => entry.Path is not null))
            .Where(binding => !binding.Path!.StartsWith("{", StringComparison.Ordinal))
            .ToList();

        foreach (var (element, path) in bindings)
        {
            if (path is null || path.Length == 0)
            {
                Assert.Equal("CommandParameter", element.Name.LocalName);
                continue;
            }

            if (path.StartsWith("Apps.", StringComparison.Ordinal))
            {
                var member = path["Apps.".Length..].Split('.')[0];
                Assert.True(
                    HasPublicMember(typeof(AppsViewModel), member)
                    || HasPublicMember(typeof(MainViewModel), member),
                    $"AppsPage binds unknown member '{member}' on '{path}'.");
                continue;
            }

            var root = path.Split('.')[0];
            Assert.True(
                HasPublicMember(typeof(MainViewModel), root),
                $"AppsPage page binding '{path}' does not resolve on the shell or Apps view model.");
        }

        Assert.Contains(bindings, binding => binding.Path == "Apps.Apps");
        Assert.Contains(bindings, binding => binding.Path == "NavigateCommand");
    }

    [Fact]
    public void OpenIntegrationsButton_NavigatesToIntegrationsPage()
    {
        var button = AllElements().Single(element =>
            element.Name == Avalonia + "Button"
            && (string?)element.Attribute("Content") == "Open Integrations");
        Assert.Equal("{Binding NavigateCommand}", Attr(button, "Command"));
        Assert.Equal("Integrations", Attr(button, "CommandParameter"));
        Assert.Equal("Secondary", Attr(button, "Classes"));
    }

    [Fact]
    public void Buttons_UseSharedClassesAndCommands()
    {
        var buttons = AllElements().Where(element => element.Name == Avalonia + "Button").ToList();
        Assert.Equal(4, buttons.Count);

        var allowed = new HashSet<string> { "Primary", "Secondary", "Destructive", "Outline" };
        foreach (var button in buttons)
        {
            Assert.True(
                ElementClasses(button).Any(allowed.Contains),
                $"Button '{Attr(button, "Content")}' must use a shared button class.");
            Assert.NotNull(Attr(button, "Command"));
        }

        Assert.Single(buttons, button => HasClass(button, "Primary"));
        Assert.Contains(buttons, button => Attr(button, "Content") == "Open folder");
        Assert.Contains(buttons, button => Attr(button, "Content") == "Build");
    }

    [Fact]
    public void Styles_UseSharedClassesWithoutInlineOverrides()
    {
        var textClasses = new HashSet<string>
        {
            "PageTitleText", "PageSubtitleText", "SectionTitleText", "SectionBodyText", "CaptionText",
            "FieldLabel", "MonoText", "MetricLabel", "MetricValue", "EmptyState", "InlineEmptyState",
            "StatusPillText",
        };

        foreach (var element in AllElements())
        {
            foreach (var cssClass in ElementClasses(element))
            {
                if (textClasses.Contains(cssClass))
                {
                    Assert.Equal("TextBlock", element.Name.LocalName);
                }

                if (cssClass is "SectionCard" or "SectionDivider")
                {
                    Assert.Equal("Border", element.Name.LocalName);
                }

                if (cssClass is "PageHeader" or "ActionRow")
                {
                    Assert.Equal("StackPanel", element.Name.LocalName);
                }

                if (cssClass is "StatusDot" or "StatusPill" or "Badge")
                {
                    Assert.Contains(element.Name.LocalName, new[] { "Ellipse", "Border" });
                }
            }

            Assert.Null(Attr(element, "Style"));
            foreach (var attribute in element.Attributes())
            {
                if (attribute.Name.LocalName is "Foreground" or "Background" or "Fill" or "BorderBrush")
                {
                    Assert.StartsWith("{DynamicResource ", attribute.Value, StringComparison.Ordinal);
                }
            }

            if (element.Name == Avalonia + "Border")
            {
                Assert.Null(Attr(element, "Background"));
            }
        }
    }

    [Fact]
    public void Page_HasNoClickHandlers()
    {
        foreach (var element in AllElements())
        {
            Assert.DoesNotContain(element.Attributes(), attribute => attribute.Name.LocalName == "Click");
        }
    }

    [Fact]
    public void ShellNavigation_ResolvesAppsPage()
    {
        Assert.Equal("Apps", ShellNavigation.Apps);
        Assert.True(ShellNavigation.TryResolve(ShellNavigation.Apps, out var pageType));
        Assert.Equal(typeof(AppsPage), pageType);
    }
}
