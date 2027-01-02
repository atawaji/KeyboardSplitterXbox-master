namespace Bread.Infrastructure.Masking;

using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Bread.Core.Masking;
using Microsoft.Extensions.Logging;

/// <summary>
/// <see cref="IHidMaskingService"/> backed by a hidshim-style command line proxy.
/// </summary>
/// <remarks>
/// <para>The service owns the rule model and writes a JSON configuration describing the
/// rules and the target process ids. When a proxy executable is available it is invoked
/// with <c>apply</c> / <c>clear</c> and that configuration. The proxy is responsible for
/// hiding the configured physical HID devices from the target processes only; input
/// capture through Raw Input is not affected.</para>
/// <para>When no proxy is installed the service still stores rules and reports
/// <see cref="IsAvailable"/> as <see langword="false"/>; applying throws
/// <see cref="HidMaskingUnavailableException"/>.</para>
/// </remarks>
public sealed class HidShimMaskingService : IHidMaskingService, IHidShimInstaller
{
    private const string ProxyExecutableName = "hidshim.exe";
    private const string ProxyEnvironmentVariable = "HIDSHIM_PATH";
    private const string RulesFileName = "rules.json";

    private static readonly JsonSerializerOptions JsonOptions = CreateJsonOptions();
    private static readonly HashSet<string> NonCandidateProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer",
        "svchost",
        "dllhost",
        "ApplicationFrameHost",
        "ShellExperienceHost",
        "StartMenuExperienceHost",
        "SearchHost",
        "TextInputHost",
        "SystemSettings",
        "Taskmgr",
        "Bread",
    };

    private readonly object _sync = new();
    private readonly HidShimOptions _options;
    private readonly HidShimInstaller _installer;
    private readonly ILogger<HidShimMaskingService>? _logger;
    private readonly List<HidMaskingRule> _rules = new();
    private bool _disposed;

    public HidShimMaskingService(HidShimOptions? options = null, ILogger<HidShimMaskingService>? logger = null)
    {
        _options = options ?? new HidShimOptions();
        _logger = logger;
        _installer = new HidShimInstaller(_options);
        ProxyPath = ResolveProxyPath(_options.ExecutablePath);
        ConfigPath = Path.Combine(ResolveConfigDirectory(_options.ConfigDirectory), RulesFileName);
        LoadPersistedRules();
    }

    public event EventHandler? RulesChanged;

    public bool IsAvailable => ProxyPath is not null;

    public string? ProxyPath { get; private set; }

    public string ConfigPath { get; }

    public string InstallDirectory => _installer.InstallDirectory;

    public string RollbackDirectory => _installer.RollbackDirectory;

    public string BundledArtifactsDirectory => _installer.BundledArtifactsDirectory;

    public HidShimInstallationStatus Inspect() => _installer.Inspect();

    public HidShimInstallResult InstallOrUpdate()
    {
        ThrowIfDisposed();
        var result = _installer.InstallOrUpdate();
        RefreshProxyPath();
        return result;
    }

    public HidShimInstallResult Rollback()
    {
        ThrowIfDisposed();
        var result = _installer.Rollback();
        RefreshProxyPath();
        return result;
    }

    public void RefreshProxyPath()
    {
        ProxyPath = ResolveProxyPath(_options.ExecutablePath);
    }

    public IReadOnlyList<HidShimProcessCandidate> FindRunningProcessSuggestions()
    {
        if (_options.ProcessCandidates is not null)
        {
            return _options.ProcessCandidates()
                .Where(candidate => !string.IsNullOrWhiteSpace(candidate.ProcessName))
                .ToArray();
        }

        var suggestions = new List<HidShimProcessCandidate>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Process[] processes;
        try
        {
            processes = Process.GetProcesses();
        }
        catch (Exception exception)
        {
            _logger?.LogWarning(exception, "Unable to enumerate running processes for masking suggestions");
            return suggestions;
        }

        var currentId = Environment.ProcessId;
        foreach (var process in processes)
        {
            using (process)
            {
                try
                {
                    if (process.Id <= 4 || process.Id == currentId)
                    {
                        continue;
                    }

                    var processName = Core.Profiles.GameProfile.NormalizeProcessName(process.ProcessName);
                    if (string.IsNullOrWhiteSpace(processName) || NonCandidateProcesses.Contains(processName))
                    {
                        continue;
                    }

                    var title = process.MainWindowTitle;
                    if (process.MainWindowHandle == IntPtr.Zero && string.IsNullOrWhiteSpace(title))
                    {
                        continue;
                    }

                    if (!seen.Add(processName))
                    {
                        continue;
                    }

                    string? executablePath = null;
                    try
                    {
                        executablePath = process.MainModule?.FileName;
                    }
                    catch (Exception)
                    {
                        // Protected processes do not expose their module path.
                    }

                    suggestions.Add(new HidShimProcessCandidate(
                        process.Id,
                        processName,
                        string.IsNullOrWhiteSpace(title) ? null : title.Trim(),
                        executablePath));
                }
                catch (Exception)
                {
                    // The process exited or is protected between enumeration and inspection.
                }
            }
        }

        return suggestions
            .OrderBy(candidate => candidate.ProcessName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public IReadOnlyList<HidMaskingRule> Rules
    {
        get
        {
            lock (_sync)
            {
                return _rules.ToArray();
            }
        }
    }

    public void SetRules(IEnumerable<HidMaskingRule> rules)
    {
        ArgumentNullException.ThrowIfNull(rules);
        ThrowIfDisposed();

        var normalized = new List<HidMaskingRule>();
        foreach (var rule in rules)
        {
            ArgumentNullException.ThrowIfNull(rule);
            if (!rule.HideKeyboards && !rule.HideMice)
            {
                throw new ArgumentException("A masking rule must hide keyboards, mice or both.", nameof(rules));
            }

            var normalizedRule = rule.Normalize();
            if (!normalized.Contains(normalizedRule))
            {
                normalized.Add(normalizedRule);
            }
        }

        lock (_sync)
        {
            _rules.Clear();
            _rules.AddRange(normalized);
            WriteConfigLocked(BuildTargetsLocked());
        }

        RulesChanged?.Invoke(this, EventArgs.Empty);
    }

    public HidMaskingResult Apply()
    {
        ThrowIfDisposed();
        if (!IsAvailable)
        {
            throw new HidMaskingUnavailableException(
                "No hidshim-compatible CLI helper was found. Provide hidshim.exe implementing apply/clear --config or set HIDSHIM_PATH.");
        }

        IReadOnlyList<int> targets;
        lock (_sync)
        {
            targets = BuildTargetsLocked();
            WriteConfigLocked(targets);
        }

        var arguments = BuildArguments(_options.ApplyArguments);
        var (exitCode, output, error) = RunProxy(arguments);

        if (exitCode != 0)
        {
            throw new HidMaskingException(
                $"The hidshim proxy failed to apply rules (exit code {exitCode}). {FirstNonEmpty(error, output)}".Trim());
        }

        return new HidMaskingResult(
            Applied: true,
            ConfigPath: ConfigPath,
            TargetProcessIds: targets,
            Message: FirstNonEmpty(output, error));
    }

    public IReadOnlyList<int> FindTargetProcessIds()
    {
        lock (_sync)
        {
            return BuildTargetsLocked();
        }
    }

    public void Clear()
    {
        if (_disposed)
        {
            return;
        }

        lock (_sync)
        {
            if (_rules.Count > 0)
            {
                _rules.Clear();
            }

            WriteConfigLocked(Array.Empty<int>());
        }

        RulesChanged?.Invoke(this, EventArgs.Empty);

        if (IsAvailable)
        {
            try
            {
                var (exitCode, output, error) = RunProxy(BuildArguments(_options.ClearArguments));
                if (exitCode != 0)
                {
                    _logger?.LogWarning(
                        "The hidshim proxy failed to clear rules (exit code {ExitCode}): {Error}",
                        exitCode,
                        FirstNonEmpty(error, output));
                }
            }
            catch (HidMaskingException exception)
            {
                // Clearing is best effort: the rules were already removed locally and
                // a missing or hung proxy must not prevent shutdown or reconfiguration.
                _logger?.LogWarning(exception, "The hidshim proxy could not be run to clear rules");
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            if (Rules.Count > 0)
            {
                // Do not leave physical devices hidden after the service is gone.
                Clear();
            }
        }
        catch (Exception exception)
        {
            _logger?.LogWarning(exception, "Clearing HID masking rules during dispose failed");
        }

        _disposed = true;
    }

    private IReadOnlyList<int> BuildTargetsLocked()
    {
        if (_rules.Count == 0)
        {
            return Array.Empty<int>();
        }

        var processNames = new HashSet<string>(_rules.Select(r => r.ProcessName), StringComparer.OrdinalIgnoreCase);
        var result = new SortedSet<int>();
        Process[] processes;
        try
        {
            processes = Process.GetProcesses();
        }
        catch (Exception exception)
        {
            _logger?.LogWarning(exception, "Unable to enumerate processes for HID masking targets");
            return Array.Empty<int>();
        }

        foreach (var process in processes)
        {
            using (process)
            {
                try
                {
                    if (processNames.Contains(Core.Profiles.GameProfile.NormalizeProcessName(process.ProcessName)))
                    {
                        result.Add(process.Id);
                    }
                }
                catch (InvalidOperationException)
                {
                    // The process exited between enumeration and inspection.
                }
            }
        }

        return result.ToArray();
    }

    private void LoadPersistedRules()
    {
        try
        {
            if (!File.Exists(ConfigPath))
            {
                return;
            }

            var document = JsonSerializer.Deserialize<HidShimConfigDocument>(File.ReadAllText(ConfigPath), JsonOptions);
            if (document?.Rules is null)
            {
                return;
            }

            foreach (var rule in document.Rules)
            {
                if (rule.HideKeyboards || rule.HideMice)
                {
                    _rules.Add(rule);
                }
            }
        }
        catch (Exception exception)
        {
            _logger?.LogWarning(exception, "Ignoring unreadable hidshim rules file [{File}]", ConfigPath);
        }
    }

    private void WriteConfigLocked(IReadOnlyList<int> targetProcessIds)
    {
        var directory = Path.GetDirectoryName(ConfigPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var targetNames = new Dictionary<int, string>();
        foreach (var id in targetProcessIds)
        {
            try
            {
                using var process = Process.GetProcessById(id);
                targetNames[id] = process.ProcessName;
            }
            catch (ArgumentException)
            {
                // Exited while collecting names.
            }
            catch (InvalidOperationException)
            {
            }
        }

        var document = new HidShimConfigDocument
        {
            GeneratedBy = "Bread",
            UpdatedUtc = DateTimeOffset.UtcNow,
            Rules = _rules.ToList(),
            Targets = targetProcessIds
                .Select(id => new HidShimTarget
                {
                    ProcessId = id,
                    ProcessName = targetNames.GetValueOrDefault(id, string.Empty)
                })
                .ToList()
        };

        var json = JsonSerializer.Serialize(document, JsonOptions);
        var tempPath = ConfigPath + ".tmp";
        File.WriteAllText(tempPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        File.Move(tempPath, ConfigPath, overwrite: true);
    }

    private string BuildArguments(string template)
    {
        var arguments = template
            .Replace("{config}", ConfigPath, StringComparison.OrdinalIgnoreCase)
            .Replace("{configDir}", ConfigPath[..^RulesFileName.Length].TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase);
        return arguments;
    }

    private (int ExitCode, string Output, string Error) RunProxy(string arguments)
    {
        var timeout = _options.CommandTimeout > TimeSpan.Zero ? _options.CommandTimeout : TimeSpan.FromSeconds(10);
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = ProxyPath,
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = Path.GetDirectoryName(ConfigPath) ?? AppContext.BaseDirectory
            }
        };

        try
        {
            if (!process.Start())
            {
                throw new HidMaskingException("The hidshim proxy could not be started.");
            }
        }
        catch (HidMaskingException)
        {
            throw;
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            throw new HidMaskingUnavailableException(
                $"The hidshim proxy could not be started: {exception.Message}", exception);
        }

        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();

        if (!process.WaitForExit((int)Math.Clamp(timeout.TotalMilliseconds, 1, int.MaxValue)))
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
            }
            catch (System.ComponentModel.Win32Exception)
            {
            }

            throw new HidMaskingException($"The hidshim proxy did not finish within {timeout.TotalSeconds:0.#} seconds.");
        }

        try
        {
            Task.WaitAll(new Task[] { outputTask, errorTask }, TimeSpan.FromSeconds(2));
        }
        catch (AggregateException)
        {
        }

        return (
            process.ExitCode,
            outputTask.IsCompletedSuccessfully ? outputTask.Result : string.Empty,
            errorTask.IsCompletedSuccessfully ? errorTask.Result : string.Empty);
    }

    private static string FirstNonEmpty(string first, string second) =>
        !string.IsNullOrWhiteSpace(first) ? first.Trim() : second.Trim();

    private static string ResolveConfigDirectory(string? configured)
    {
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return configured;
        }

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localAppData))
        {
            localAppData = Path.GetTempPath();
        }

        return Path.Combine(localAppData, "Bread", "hidshim");
    }

    private static string? ResolveProxyPath(string? explicitPath)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            var candidate = explicitPath.Trim().Trim('"');
            if (Directory.Exists(candidate))
            {
                candidate = Path.Combine(candidate, ProxyExecutableName);
            }

            return File.Exists(candidate) ? candidate : null;
        }

        var environmentPath = Environment.GetEnvironmentVariable(ProxyEnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(environmentPath))
        {
            var candidate = environmentPath.Trim().Trim('"');
            if (Directory.Exists(candidate))
            {
                candidate = Path.Combine(candidate, ProxyExecutableName);
            }

            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        foreach (var directory in new[]
                 {
                     AppContext.BaseDirectory,
                     Environment.CurrentDirectory,
                     HidShimInstaller.DefaultInstallDirectory,
                 })
        {
            var candidate = Path.Combine(directory, ProxyExecutableName);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        var pathVariable = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrEmpty(pathVariable))
        {
            foreach (var directory in pathVariable.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                try
                {
                    var candidate = Path.Combine(directory.Trim('"'), ProxyExecutableName);
                    if (File.Exists(candidate))
                    {
                        return candidate;
                    }
                }
                catch (ArgumentException)
                {
                }
            }
        }

        return null;
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    private static JsonSerializerOptions CreateJsonOptions()
    {
        var options = new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNameCaseInsensitive = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };
        return options;
    }

    private sealed class HidShimConfigDocument
    {
        public string GeneratedBy { get; set; } = "Bread";

        public DateTimeOffset UpdatedUtc { get; set; }

        public List<HidMaskingRule> Rules { get; set; } = new();

        public List<HidShimTarget> Targets { get; set; } = new();
    }

    private sealed class HidShimTarget
    {
        public int ProcessId { get; set; }

        public string ProcessName { get; set; } = string.Empty;
    }
}
