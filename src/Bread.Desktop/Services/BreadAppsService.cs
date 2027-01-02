namespace Bread.Desktop.Services;

using System.Diagnostics;

/// <summary>Build result reported by <see cref="BreadAppsService.BuildAsync"/>.</summary>
public sealed record BreadAppBuildResult(bool Success, string Message);

/// <summary>Launch or folder-open result reported by the Bread apps service.</summary>
public sealed record BreadAppActionResult(bool Success, string Message);

/// <summary>Describes a first-party companion application shipped alongside Bread.</summary>
public sealed record BreadAppDefinition(
    string Id,
    string Name,
    string Summary,
    string InstallFolderName,
    string ExecutableFileName,
    string RepositoryProjectRelativePath);

/// <summary>The catalog of first-party Bread apps.</summary>
public static class BreadAppsCatalog
{
    public const string BreadBoxAimId = "breadbox.aim";

    public const string BreadBoxAimProjectRelativePath =
        "src\\Bread.Apps\\BreadBox.Aim\\src\\Bread.Aim.App\\Bread.Aim.App.csproj";

    public static readonly BreadAppDefinition BreadBoxAim = new(
        BreadBoxAimId,
        "BreadBox Aim",
        "AI aim companion that contributes virtual controller input through Bread's integrations bridge. It runs standalone and connects only through the local integration pipe after you approve it in Integrations.",
        "BreadBox.Aim",
        "BreadAim.exe",
        BreadBoxAimProjectRelativePath);

    public static IReadOnlyList<BreadAppDefinition> All { get; } = new[] { BreadBoxAim };
}

/// <summary>
/// Locates, launches and builds the first-party Bread apps. Shipped builds live under
/// <c>Apps\&lt;name&gt;</c> beside Bread.exe; during development an already-built app output in
/// the repository checkout is accepted as well. Builds publish the app without adding a
/// project reference to Bread.
/// </summary>
public sealed class BreadAppsService
{
    private readonly string _appBaseDirectory;
    private readonly string? _repositoryRoot;
    private readonly Action<ProcessStartInfo> _processStarter;
    private readonly Func<BreadAppDefinition, string, CancellationToken, Task<BreadAppBuildResult>> _buildRunner;

    public BreadAppsService(
        string? appBaseDirectory = null,
        string? repositoryRoot = null,
        Action<ProcessStartInfo>? processStarter = null,
        Func<BreadAppDefinition, string, CancellationToken, Task<BreadAppBuildResult>>? buildRunner = null)
    {
        _appBaseDirectory = string.IsNullOrWhiteSpace(appBaseDirectory)
            ? AppContext.BaseDirectory
            : appBaseDirectory;
        _repositoryRoot = repositoryRoot;
        _processStarter = processStarter ?? StartWithShell;
        _buildRunner = buildRunner ?? PublishWithDotnetAsync;
    }

    /// <summary>Directory where shipped apps are installed next to Bread.exe.</summary>
    public string AppsDirectory => Path.Combine(_appBaseDirectory, "Apps");

    /// <summary>Returns the installed executable path for <paramref name="app"/>.</summary>
    public string GetInstalledExecutablePath(BreadAppDefinition app)
    {
        ArgumentNullException.ThrowIfNull(app);
        return Path.Combine(AppsDirectory, app.InstallFolderName, app.ExecutableFileName);
    }

    /// <summary>Returns the installed app folder for <paramref name="app"/>.</summary>
    public string GetInstalledFolderPath(BreadAppDefinition app)
    {
        ArgumentNullException.ThrowIfNull(app);
        return Path.Combine(AppsDirectory, app.InstallFolderName);
    }

    /// <summary>
    /// Finds a runnable executable for <paramref name="app"/>. The shipped copy beside Bread
    /// wins; otherwise a development-checkout publish or build output is used.
    /// </summary>
    public string? FindExecutable(BreadAppDefinition app)
    {
        ArgumentNullException.ThrowIfNull(app);
        var installed = GetInstalledExecutablePath(app);
        if (File.Exists(installed))
        {
            return installed;
        }

        var repoRoot = ResolveRepositoryRoot();
        if (repoRoot is null)
        {
            return null;
        }

        foreach (var candidate in GetRepositoryExecutableCandidates(app, repoRoot))
        {
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    /// <summary>Returns the location of the app project in the development checkout, if present.</summary>
    public string? FindProjectFile(BreadAppDefinition app)
    {
        ArgumentNullException.ThrowIfNull(app);
        var repoRoot = ResolveRepositoryRoot();
        if (repoRoot is null)
        {
            return null;
        }

        var project = Path.Combine(repoRoot, app.RepositoryProjectRelativePath);
        return File.Exists(project) ? project : null;
    }

    /// <summary>Launches the app executable when it is available.</summary>
    public BreadAppActionResult Launch(BreadAppDefinition app)
    {
        ArgumentNullException.ThrowIfNull(app);
        var executable = FindExecutable(app);
        if (executable is null)
        {
            return new BreadAppActionResult(
                false,
                $"{app.Name} is not built yet. Use Build to compile it, then launch it again.");
        }

        try
        {
            _processStarter(new ProcessStartInfo(executable)
            {
                UseShellExecute = true,
                WorkingDirectory = Path.GetDirectoryName(executable) ?? _appBaseDirectory,
            });
            return new BreadAppActionResult(
                true,
                $"Launched {app.Name}. Approve its connection on the Integrations page when prompted.");
        }
        catch (Exception exception)
        {
            return new BreadAppActionResult(false, $"Launching {app.Name} failed: {exception.Message}");
        }
    }

    /// <summary>Opens the installed app folder in the shell, creating it when missing.</summary>
    public BreadAppActionResult OpenFolder(BreadAppDefinition app)
    {
        ArgumentNullException.ThrowIfNull(app);
        var executable = FindExecutable(app);
        var folder = executable is not null
            ? Path.GetDirectoryName(executable) ?? GetInstalledFolderPath(app)
            : GetInstalledFolderPath(app);
        try
        {
            Directory.CreateDirectory(folder);
            _processStarter(new ProcessStartInfo(folder) { UseShellExecute = true });
            return new BreadAppActionResult(true, $"Opened the {app.Name} folder.");
        }
        catch (Exception exception)
        {
            return new BreadAppActionResult(false, $"Opening the {app.Name} folder failed: {exception.Message}");
        }
    }

    /// <summary>
    /// Builds and publishes <paramref name="app"/> to the shipped Apps folder when the
    /// development project is available.
    /// </summary>
    public async Task<BreadAppBuildResult> BuildAsync(
        BreadAppDefinition app,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(app);
        var project = FindProjectFile(app);
        if (project is null)
        {
            return new BreadAppBuildResult(
                false,
                $"The {app.Name} project was not found in a development checkout. Install a Bread build that ships {app.Name}.");
        }

        try
        {
            return await _buildRunner(app, project, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            return new BreadAppBuildResult(false, $"Building {app.Name} failed: {exception.Message}");
        }
    }

    /// <summary>Resolves the repository checkout containing the app projects, if any.</summary>
    public string? ResolveRepositoryRoot()
    {
        if (!string.IsNullOrWhiteSpace(_repositoryRoot) && Directory.Exists(_repositoryRoot))
        {
            return _repositoryRoot;
        }

        var directory = new DirectoryInfo(_appBaseDirectory);
        for (var depth = 0; directory is not null && depth < 10; depth++, directory = directory.Parent)
        {
            var marker = Path.Combine(
                directory.FullName,
                "src",
                "Bread.Apps",
                "BreadBox.Aim",
                "src",
                "Bread.Aim.App",
                "Bread.Aim.App.csproj");
            if (File.Exists(marker))
            {
                return directory.FullName;
            }
        }

        return null;
    }

    private string GetInstalledDestinationForPublish(BreadAppDefinition app) => GetInstalledFolderPath(app);

    private static IEnumerable<string> GetRepositoryExecutableCandidates(BreadAppDefinition app, string repositoryRoot)
    {
        var appRoot = Path.Combine(repositoryRoot, "src", "Bread.Apps", "BreadBox.Aim");
        yield return Path.Combine(appRoot, "publish", "directml", app.ExecutableFileName);
        yield return Path.Combine(appRoot, "publish", "cuda", app.ExecutableFileName);
        yield return Path.Combine(
            appRoot,
            "src",
            "Bread.Aim.App",
            "bin",
            "Release",
            "net10.0-windows",
            "win-x64",
            app.ExecutableFileName);
        yield return Path.Combine(
            appRoot,
            "src",
            "Bread.Aim.App",
            "bin",
            "Debug",
            "net10.0-windows",
            "win-x64",
            app.ExecutableFileName);
    }

    private async Task<BreadAppBuildResult> PublishWithDotnetAsync(
        BreadAppDefinition app,
        string projectFile,
        CancellationToken cancellationToken)
    {
        var destination = GetInstalledDestinationForPublish(app);
        Directory.CreateDirectory(destination);

        var info = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(projectFile) ?? _appBaseDirectory,
        };
        info.ArgumentList.Add("publish");
        info.ArgumentList.Add(projectFile);
        info.ArgumentList.Add("-c");
        info.ArgumentList.Add("Release");
        info.ArgumentList.Add("-r");
        info.ArgumentList.Add("win-x64");
        info.ArgumentList.Add("-p:IsCuda=false");
        info.ArgumentList.Add("-o");
        info.ArgumentList.Add(destination);

        using var process = new Process { StartInfo = info };
        if (!process.Start())
        {
            return new BreadAppBuildResult(false, $"Building {app.Name} failed: dotnet could not be started.");
        }

        var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var error = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        var stdout = await output.ConfigureAwait(false);
        var stderr = await error.ConfigureAwait(false);

        if (process.ExitCode != 0)
        {
            var detail = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
            return new BreadAppBuildResult(
                false,
                $"Building {app.Name} failed (exit code {process.ExitCode}): {Summarize(detail)}");
        }

        return File.Exists(GetInstalledExecutablePath(app))
            ? new BreadAppBuildResult(true, $"Built {app.Name} into {destination}.")
            : new BreadAppBuildResult(false, $"Building {app.Name} finished without producing {app.ExecutableFileName}.");
    }

    private static string Summarize(string text)
    {
        var trimmed = text.Trim();
        if (trimmed.Length <= 400)
        {
            return trimmed;
        }

        return trimmed[^400..];
    }

    private static void StartWithShell(ProcessStartInfo info) => Process.Start(info);
}
