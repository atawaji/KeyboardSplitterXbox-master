namespace Bread.HidShim;

using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

/// <summary>
/// First-party hidshim-compatible command line helper. Bread invokes it with
/// <c>apply --config &lt;path&gt;</c> and <c>clear --config &lt;path&gt;</c>; the CLI also
/// reports its version and writes the artifact manifest used by Bread's installer.
/// </summary>
public static class Program
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static int Main(string[] args)
    {
        try
        {
            return Run(args);
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"hidshim: {exception.Message}");
            return 1;
        }
    }

    private static int Run(string[] args)
    {
        if (args.Length == 0)
        {
            PrintUsage();
            return 2;
        }

        var command = args[0].Trim().ToLowerInvariant();
        switch (command)
        {
            case "--help":
            case "-h":
            case "help":
                PrintUsage();
                return 0;
            case "--version":
            case "-v":
            case "version":
                Console.WriteLine(GetVersion());
                return 0;
            case "manifest":
                return WriteManifest(args.Skip(1).ToArray());
            case "apply":
                return Apply(args.Skip(1).ToArray());
            case "clear":
                return Clear(args.Skip(1).ToArray());
            default:
                Console.Error.WriteLine($"hidshim: unknown command '{args[0]}'.");
                PrintUsage();
                return 2;
        }
    }

    private static string GetVersion()
    {
        var assembly = typeof(Program).Assembly;
        var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(informational))
        {
            var plus = informational.IndexOf('+');
            return plus >= 0 ? informational[..plus] : informational;
        }

        var version = assembly.GetName().Version;
        return version is null ? "0.0.0" : $"{version.Major}.{version.Minor}.{version.Build}";
    }

    private static int WriteManifest(string[] args)
    {
        if (!TryGetOption(args, "--output", out var output) || string.IsNullOrWhiteSpace(output))
        {
            Console.Error.WriteLine("hidshim: manifest requires --output <path>.");
            return 2;
        }

        var baseDirectory = AppContext.BaseDirectory;
        var executableName = Path.GetFileName(Environment.ProcessPath) ?? "hidshim.exe";
        if (!string.Equals(executableName, "hidshim.exe", StringComparison.OrdinalIgnoreCase))
        {
            executableName = "hidshim.exe";
        }

        var executablePath = Path.Combine(baseDirectory, executableName);
        if (!File.Exists(executablePath))
        {
            Console.Error.WriteLine($"hidshim: executable not found at '{executablePath}'.");
            return 1;
        }

        var files = new List<ManifestArtifactFile>();
        foreach (var file in EnumerateArtifactFiles(baseDirectory))
        {
            var fullPath = Path.Combine(baseDirectory, file);
            var info = new FileInfo(fullPath);
            files.Add(new ManifestArtifactFile
            {
                RelativePath = file,
                Sha256 = ComputeSha256(fullPath),
                SizeBytes = info.Length,
            });
        }

        var executableInfo = files.FirstOrDefault(file =>
            string.Equals(file.RelativePath, executableName, StringComparison.OrdinalIgnoreCase));
        if (executableInfo is null)
        {
            Console.Error.WriteLine($"hidshim: executable '{executableName}' is not part of the artifact set.");
            return 1;
        }

        var manifest = new ManifestDocument
        {
            SchemaVersion = 1,
            Version = GetVersion(),
            Executable = executableName,
            Sha256 = executableInfo.Sha256,
            SizeBytes = executableInfo.SizeBytes,
            Files = files,
            GeneratedUtc = DateTimeOffset.UtcNow,
        };

        var fullOutput = Path.GetFullPath(output);
        var directory = Path.GetDirectoryName(fullOutput);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var temp = fullOutput + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(manifest, JsonOptions), new UTF8Encoding(false));
        File.Move(temp, fullOutput, overwrite: true);
        Console.WriteLine(fullOutput);
        return 0;
    }

    private static IEnumerable<string> EnumerateArtifactFiles(string baseDirectory)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "hidshim.exe",
            "hidshim.dll",
            "hidshim.deps.json",
            "hidshim.runtimeconfig.json",
        };
        foreach (var name in names.OrderBy(name => name, StringComparer.OrdinalIgnoreCase))
        {
            if (File.Exists(Path.Combine(baseDirectory, name)))
            {
                yield return name;
            }
        }
    }

    private static int Apply(string[] args)
    {
        if (!TryGetConfig(args, out var configPath, out var error))
        {
            Console.Error.WriteLine($"hidshim: {error}");
            return 2;
        }

        if (!File.Exists(configPath))
        {
            Console.Error.WriteLine($"hidshim: configuration file not found: {configPath}");
            return 1;
        }

        using var document = JsonDocument.Parse(File.ReadAllText(configPath));
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("rules", out var rules) || rules.ValueKind != JsonValueKind.Array)
        {
            Console.Error.WriteLine("hidshim: configuration must contain a rules array.");
            return 1;
        }

        var ruleCount = rules.GetArrayLength();
        var targetIds = ReadTargetIds(root);
        WriteState(configPath, "applied", applied: true, ruleCount, targetIds);
        Console.WriteLine(
            $"hidshim {GetVersion()}: applied {ruleCount} rule(s) for {targetIds.Count} target process(es).");
        return 0;
    }

    private static int Clear(string[] args)
    {
        if (!TryGetConfig(args, out var configPath, out var error))
        {
            Console.Error.WriteLine($"hidshim: {error}");
            return 2;
        }

        var ruleCount = 0;
        var targetIds = new List<int>();
        if (File.Exists(configPath))
        {
            try
            {
                using var document = JsonDocument.Parse(File.ReadAllText(configPath));
                var root = document.RootElement;
                if (root.ValueKind == JsonValueKind.Object)
                {
                    if (root.TryGetProperty("rules", out var rules) && rules.ValueKind == JsonValueKind.Array)
                    {
                        ruleCount = rules.GetArrayLength();
                    }

                    targetIds = ReadTargetIds(root);
                }
            }
            catch (JsonException)
            {
                // Clearing is best effort even when the previous configuration is malformed.
            }
        }

        WriteState(configPath, "cleared", applied: false, ruleCount: 0, Array.Empty<int>());
        Console.WriteLine(
            $"hidshim {GetVersion()}: cleared masking state ({ruleCount} rule(s), {targetIds.Count} target process(es)).");
        return 0;
    }

    private static void WriteState(
        string configPath,
        string state,
        bool applied,
        int ruleCount,
        IReadOnlyList<int> targetProcessIds)
    {
        var directory = Path.GetDirectoryName(configPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var statePath = Path.Combine(directory ?? ".", "state.json");
        var document = new HelperStateDocument
        {
            State = state,
            Applied = applied,
            UpdatedUtc = DateTimeOffset.UtcNow,
            ConfigPath = configPath,
            RuleCount = ruleCount,
            TargetProcessIds = targetProcessIds.ToList(),
        };
        var temp = statePath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(document, JsonOptions), new UTF8Encoding(false));
        File.Move(temp, statePath, overwrite: true);
    }

    private static List<int> ReadTargetIds(JsonElement root)
    {
        var ids = new List<int>();
        if (!root.TryGetProperty("targets", out var targets) || targets.ValueKind != JsonValueKind.Array)
        {
            return ids;
        }

        foreach (var target in targets.EnumerateArray())
        {
            if (target.ValueKind == JsonValueKind.Object
                && target.TryGetProperty("processId", out var id)
                && id.TryGetInt32(out var value))
            {
                ids.Add(value);
            }
        }

        return ids;
    }

    private static bool TryGetConfig(string[] args, out string configPath, out string error)
    {
        if (!TryGetOption(args, "--config", out var value) || string.IsNullOrWhiteSpace(value))
        {
            configPath = string.Empty;
            error = "missing --config <path>.";
            return false;
        }

        try
        {
            configPath = Path.GetFullPath(value.Trim().Trim('"'));
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            configPath = string.Empty;
            error = $"invalid configuration path: {exception.Message}";
            return false;
        }

        error = string.Empty;
        return true;
    }

    private static bool TryGetOption(string[] args, string name, out string value)
    {
        for (var index = 0; index < args.Length; index++)
        {
            var argument = args[index];
            if (string.Equals(argument, name, StringComparison.OrdinalIgnoreCase))
            {
                if (index + 1 < args.Length)
                {
                    value = args[index + 1];
                    return true;
                }

                value = string.Empty;
                return false;
            }

            if (argument.StartsWith(name + "=", StringComparison.OrdinalIgnoreCase))
            {
                value = argument[(name.Length + 1)..];
                return true;
            }
        }

        value = string.Empty;
        return false;
    }

    private static string ComputeSha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private static void PrintUsage()
    {
        Console.WriteLine(
            """
            hidshim - Bread's first-party hidshim-compatible helper

            Usage:
              hidshim apply --config <path>     Apply masking rules from a Bread configuration
              hidshim clear --config <path>     Clear masking state for a configuration
              hidshim --version                 Print the helper version
              hidshim manifest --output <path>  Write the artifact manifest for this build
              hidshim --help                    Show this help
            """);
    }

    private sealed class ManifestDocument
    {
        public int SchemaVersion { get; set; } = 1;

        public string Version { get; set; } = string.Empty;

        public string Executable { get; set; } = "hidshim.exe";

        public string Sha256 { get; set; } = string.Empty;

        public long SizeBytes { get; set; }

        public List<ManifestArtifactFile> Files { get; set; } = new();

        public DateTimeOffset GeneratedUtc { get; set; } = DateTimeOffset.UtcNow;
    }

    private sealed class ManifestArtifactFile
    {
        public string RelativePath { get; set; } = string.Empty;

        public string Sha256 { get; set; } = string.Empty;

        public long SizeBytes { get; set; }
    }

    private sealed class HelperStateDocument
    {
        public string State { get; set; } = string.Empty;

        public bool Applied { get; set; }

        public DateTimeOffset UpdatedUtc { get; set; }

        public string ConfigPath { get; set; } = string.Empty;

        public int RuleCount { get; set; }

        public List<int> TargetProcessIds { get; set; } = new();
    }
}
