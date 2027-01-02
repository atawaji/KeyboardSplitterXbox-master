namespace Bread.Infrastructure.Masking;

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Bread.Core.Masking;

/// <summary>
/// Installs, verifies, updates and rolls back Bread's first-party hidshim helper from the
/// artifacts bundled beside the application. Bundled manifests are verified before any
/// file is replaced, the previous install is kept as a single-level rollback copy, and a
/// failed update leaves the existing install untouched.
/// </summary>
public sealed class HidShimInstaller : IHidShimInstaller
{
    public const string ExecutableFileName = "hidshim.exe";
    public const string ManifestFileName = "hidshim.manifest.json";
    private const int MaxManifestBytes = 256 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly object _sync = new();

    public HidShimInstaller(HidShimOptions? options = null)
    {
        var resolved = options ?? new HidShimOptions();
        InstallDirectory = ResolveInstallDirectory(resolved.InstallDirectory);
        RollbackDirectory = ResolveRollbackDirectory(InstallDirectory);
        BundledArtifactsDirectory = ResolveBundledArtifactsDirectory(resolved.BundledArtifactsDirectory);
    }

    /// <summary>Default per-user helper install directory.</summary>
    public static string DefaultInstallDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Bread",
        "hidshim",
        "bin");

    /// <summary>Default bundled-artifacts directory beside Bread.exe.</summary>
    public static string DefaultBundledArtifactsDirectory => Path.Combine(AppContext.BaseDirectory, "hidshim");

    public string InstallDirectory { get; }

    public string RollbackDirectory { get; }

    public string BundledArtifactsDirectory { get; }

    public HidShimInstallationStatus Inspect()
    {
        lock (_sync)
        {
            var bundled = VerifyDirectory(BundledArtifactsDirectory);
            var installed = VerifyDirectory(InstallDirectory);
            var rollback = VerifyDirectory(RollbackDirectory);

            var installedOk = installed.Manifest is not null;
            var hasRollback = rollback.Manifest is not null;
            var updateAvailable = bundled.Manifest is not null
                && installedOk
                && (!string.Equals(bundled.Manifest!.Version, installed.Manifest!.Version, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(bundled.Manifest.Sha256, installed.Manifest.Sha256, StringComparison.OrdinalIgnoreCase));

            return new HidShimInstallationStatus(
                BundledAvailable: bundled.Manifest is not null,
                BundledVersion: bundled.Manifest?.Version,
                BundledError: bundled.Manifest is null
                    ? bundled.Error ?? $"Bundled helper manifest was not found in '{BundledArtifactsDirectory}'."
                    : null,
                IsInstalled: installedOk,
                InstalledVersion: installed.Manifest?.Version,
                InstalledExecutablePath: installedOk ? Path.Combine(InstallDirectory, ExecutableFileName) : null,
                HasRollback: hasRollback,
                RollbackVersion: rollback.Manifest?.Version,
                UpdateAvailable: updateAvailable,
                InstalledError: installed.Manifest is null ? installed.Error : null);
        }
    }

    public HidShimInstallResult InstallOrUpdate()
    {
        lock (_sync)
        {
            var bundled = VerifyDirectory(BundledArtifactsDirectory);
            if (bundled.Manifest is null)
            {
                return new HidShimInstallResult(
                    false,
                    $"The bundled hidshim helper could not be verified: {bundled.Error ?? "bundled artifacts are missing."}");
            }

            var manifest = bundled.Manifest;
            var installed = VerifyDirectory(InstallDirectory);
            if (installed.Manifest is not null
                && string.Equals(installed.Manifest.Version, manifest.Version, StringComparison.OrdinalIgnoreCase)
                && string.Equals(installed.Manifest.Sha256, manifest.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                return new HidShimInstallResult(
                    true,
                    $"hidshim {manifest.Version} is already installed and matches the bundled helper.",
                    manifest.Version,
                    Updated: false,
                    ExecutablePath: Path.Combine(InstallDirectory, ExecutableFileName));
            }

            var previousVersion = installed.Manifest?.Version;
            var hadExistingFiles = Directory.Exists(InstallDirectory)
                && Directory.EnumerateFileSystemEntries(InstallDirectory).Any();
            string? staging = null;
            string? oldDirectory = null;
            var backupCreated = false;

            try
            {
                staging = CreateStagingDirectory(InstallDirectory);
                CopyVerifiedArtifacts(BundledArtifactsDirectory, manifest, staging);

                if (hadExistingFiles)
                {
                    // Keep the previous install as the rollback copy. A corrupt existing install
                    // cannot become a valid rollback target, so it is replaced without backup.
                    if (installed.Manifest is not null)
                    {
                        ReplaceDirectoryWithCopy(InstallDirectory, RollbackDirectory, verifiedManifest: installed.Manifest);
                        backupCreated = true;
                    }

                    oldDirectory = InstallDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                        + ".old-" + Guid.NewGuid().ToString("N");
                    Directory.Move(InstallDirectory, oldDirectory);
                }

                Directory.CreateDirectory(Path.GetDirectoryName(InstallDirectory)!);
                Directory.Move(staging, InstallDirectory);
                staging = null;

                if (oldDirectory is not null && Directory.Exists(oldDirectory))
                {
                    TryDeleteDirectory(oldDirectory);
                }

                var installedNow = VerifyDirectory(InstallDirectory);
                if (installedNow.Manifest is null)
                {
                    throw new IOException(
                        $"Installed helper failed verification: {installedNow.Error ?? "manifest missing."}");
                }

                if (!backupCreated && string.IsNullOrWhiteSpace(previousVersion))
                {
                    // No previous managed install existed; ensure no stale rollback copy remains.
                    TryDeleteDirectory(RollbackDirectory);
                }

                var message = string.IsNullOrWhiteSpace(previousVersion)
                    ? $"Installed hidshim {manifest.Version}."
                    : $"Updated hidshim from {previousVersion} to {manifest.Version}. The previous version is available for rollback.";
                return new HidShimInstallResult(
                    true,
                    message,
                    manifest.Version,
                    Updated: true,
                    ExecutablePath: Path.Combine(InstallDirectory, ExecutableFileName));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                if (oldDirectory is not null && Directory.Exists(oldDirectory) && !Directory.Exists(InstallDirectory))
                {
                    try
                    {
                        Directory.Move(oldDirectory, InstallDirectory);
                    }
                    catch (IOException)
                    {
                    }
                }

                return new HidShimInstallResult(
                    false,
                    $"Installing the hidshim helper failed: {exception.Message}");
            }
            finally
            {
                if (staging is not null)
                {
                    TryDeleteDirectory(staging);
                }

                if (oldDirectory is not null)
                {
                    TryDeleteDirectory(oldDirectory);
                }
            }
        }
    }

    public HidShimInstallResult Rollback()
    {
        lock (_sync)
        {
            var rollback = VerifyDirectory(RollbackDirectory);
            if (rollback.Manifest is null)
            {
                return new HidShimInstallResult(
                    false,
                    $"No verified hidshim helper rollback copy is available: {rollback.Error ?? "rollback data is missing."}");
            }

            var manifest = rollback.Manifest;
            string? staging = null;
            string? oldDirectory = null;
            try
            {
                staging = CreateStagingDirectory(InstallDirectory);
                CopyVerifiedArtifacts(RollbackDirectory, manifest, staging);

                if (Directory.Exists(InstallDirectory))
                {
                    oldDirectory = InstallDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                        + ".old-" + Guid.NewGuid().ToString("N");
                    Directory.Move(InstallDirectory, oldDirectory);
                }

                Directory.CreateDirectory(Path.GetDirectoryName(InstallDirectory)!);
                Directory.Move(staging, InstallDirectory);
                staging = null;

                if (oldDirectory is not null)
                {
                    TryDeleteDirectory(oldDirectory);
                    oldDirectory = null;
                }

                TryDeleteDirectory(RollbackDirectory);
                return new HidShimInstallResult(
                    true,
                    $"Rolled back hidshim to {manifest.Version}.",
                    manifest.Version,
                    RolledBack: true,
                    ExecutablePath: Path.Combine(InstallDirectory, ExecutableFileName));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                if (oldDirectory is not null && Directory.Exists(oldDirectory) && !Directory.Exists(InstallDirectory))
                {
                    try
                    {
                        Directory.Move(oldDirectory, InstallDirectory);
                    }
                    catch (IOException)
                    {
                    }
                }

                return new HidShimInstallResult(
                    false,
                    $"Rolling back the hidshim helper failed: {exception.Message}");
            }
            finally
            {
                if (staging is not null)
                {
                    TryDeleteDirectory(staging);
                }

                if (oldDirectory is not null)
                {
                    TryDeleteDirectory(oldDirectory);
                }
            }
        }
    }

    private static void ReplaceDirectoryWithCopy(string sourceDirectory, string destinationDirectory, HidShimManifest verifiedManifest)
    {
        TryDeleteDirectory(destinationDirectory);
        Directory.CreateDirectory(destinationDirectory);
        CopyVerifiedArtifacts(sourceDirectory, verifiedManifest, destinationDirectory);
        var sourceManifest = Path.Combine(sourceDirectory, ManifestFileName);
        if (File.Exists(sourceManifest))
        {
            File.Copy(sourceManifest, Path.Combine(destinationDirectory, ManifestFileName), overwrite: true);
        }
        else
        {
            File.WriteAllText(
                Path.Combine(destinationDirectory, ManifestFileName),
                JsonSerializer.Serialize(verifiedManifest, JsonOptions),
                new UTF8Encoding(false));
        }
    }

    private static void CopyVerifiedArtifacts(string sourceDirectory, HidShimManifest manifest, string destinationDirectory)
    {
        Directory.CreateDirectory(destinationDirectory);
        foreach (var file in GetRequiredFiles(manifest))
        {
            var safeRelative = ValidateRelativePath(file.RelativePath)
                ?? throw new InvalidDataException($"Unsafe artifact path '{file.RelativePath}'.");
            var sourcePath = Path.Combine(sourceDirectory, safeRelative);
            if (!File.Exists(sourcePath))
            {
                throw new InvalidDataException($"Bundled helper file is missing: {safeRelative}");
            }

            var actualHash = ComputeSha256(sourcePath);
            var actualSize = new FileInfo(sourcePath).Length;
            if (!FixedTimeEqualsSha256(file.Sha256, actualHash) || (file.SizeBytes > 0 && file.SizeBytes != actualSize))
            {
                throw new InvalidDataException($"Checksum verification failed for {safeRelative}.");
            }

            var destinationPath = Path.Combine(destinationDirectory, safeRelative);
            var parent = Path.GetDirectoryName(destinationPath);
            if (!string.IsNullOrEmpty(parent))
            {
                Directory.CreateDirectory(parent);
            }

            File.Copy(sourcePath, destinationPath, overwrite: true);
        }

        var sourceManifest = Path.Combine(sourceDirectory, ManifestFileName);
        if (!File.Exists(sourceManifest))
        {
            throw new InvalidDataException("Bundled helper manifest is missing.");
        }

        File.Copy(sourceManifest, Path.Combine(destinationDirectory, ManifestFileName), overwrite: true);
    }

    private static (HidShimManifest? Manifest, string? Error) VerifyDirectory(string directory)
    {
        try
        {
            var manifestPath = Path.Combine(directory, ManifestFileName);
            if (!File.Exists(manifestPath))
            {
                return (null, null);
            }

            var info = new FileInfo(manifestPath);
            if (info.Length > MaxManifestBytes)
            {
                return (null, "The helper manifest is too large.");
            }

            HidShimManifest? manifest;
            try
            {
                manifest = JsonSerializer.Deserialize<HidShimManifest>(File.ReadAllText(manifestPath), JsonOptions);
            }
            catch (JsonException exception)
            {
                return (null, $"The helper manifest is not valid JSON: {exception.Message}");
            }

            if (manifest is null)
            {
                return (null, "The helper manifest is empty.");
            }

            if (manifest.SchemaVersion != HidShimManifest.CurrentSchemaVersion)
            {
                return (null, $"Unsupported helper manifest schema {manifest.SchemaVersion}.");
            }

            if (string.IsNullOrWhiteSpace(manifest.Version))
            {
                return (null, "The helper manifest does not declare a version.");
            }

            var executable = ValidateRelativePath(manifest.Executable);
            if (!string.Equals(executable, ExecutableFileName, StringComparison.OrdinalIgnoreCase))
            {
                return (null, "The helper manifest does not name hidshim.exe as its executable.");
            }

            if (!IsSha256Hex(manifest.Sha256))
            {
                return (null, "The helper manifest does not contain a valid executable SHA-256.");
            }

            var files = GetRequiredFiles(manifest);
            foreach (var file in files)
            {
                var relative = ValidateRelativePath(file.RelativePath);
                if (relative is null)
                {
                    return (null, $"The helper manifest contains an unsafe path '{file.RelativePath}'.");
                }

                if (!IsSha256Hex(file.Sha256))
                {
                    return (null, $"The helper manifest has an invalid checksum for '{relative}'.");
                }

                var fullPath = Path.Combine(directory, relative);
                if (!File.Exists(fullPath))
                {
                    return (null, $"Helper file is missing: {relative}");
                }

                var actualSize = new FileInfo(fullPath).Length;
                if (file.SizeBytes > 0 && file.SizeBytes != actualSize)
                {
                    return (null, $"Size mismatch for {relative}.");
                }

                if (!FixedTimeEqualsSha256(file.Sha256, ComputeSha256(fullPath)))
                {
                    return (null, $"Checksum mismatch for {relative}.");
                }
            }

            var executableEntry = files.FirstOrDefault(file =>
                string.Equals(file.RelativePath, ExecutableFileName, StringComparison.OrdinalIgnoreCase));
            if (executableEntry is null)
            {
                return (null, "The helper manifest does not list hidshim.exe.");
            }

            if (!FixedTimeEqualsSha256(manifest.Sha256, executableEntry.Sha256))
            {
                return (null, "The helper manifest executable checksum does not match its file entry.");
            }

            if (manifest.SizeBytes > 0)
            {
                var executablePath = Path.Combine(directory, executableEntry.RelativePath);
                if (manifest.SizeBytes != new FileInfo(executablePath).Length)
                {
                    return (null, "The helper executable size does not match the manifest.");
                }
            }

            return (manifest, null);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return (null, exception.Message);
        }
    }

    private static IReadOnlyList<HidShimArtifactFile> GetRequiredFiles(HidShimManifest manifest)
    {
        if (manifest.Files is { Count: > 0 })
        {
            return manifest.Files;
        }

        return new[]
        {
            new HidShimArtifactFile
            {
                RelativePath = ExecutableFileName,
                Sha256 = manifest.Sha256,
                SizeBytes = manifest.SizeBytes,
            },
        };
    }

    private static string? ValidateRelativePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || Path.IsPathRooted(path))
        {
            return null;
        }

        var normalized = path.Trim().Replace('\\', '/');
        if (normalized.Split('/').Any(part => part is "" or "." or ".."))
        {
            return null;
        }

        if (normalized.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
        {
            return null;
        }

        return normalized.Replace('/', Path.DirectorySeparatorChar);
    }

    private static string CreateStagingDirectory(string installDirectory)
    {
        var parent = Path.GetDirectoryName(installDirectory)
            ?? throw new InvalidOperationException("The helper install directory has no parent directory.");
        Directory.CreateDirectory(parent);
        var staging = Path.Combine(parent, ".hidshim-staging-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        return staging;
    }

    private static string ComputeSha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private static bool IsSha256Hex(string? value) =>
        value is { Length: 64 }
        && value.All(character => character is (>= '0' and <= '9') or (>= 'a' and <= 'f') or (>= 'A' and <= 'F'));

    private static bool FixedTimeEqualsSha256(string expected, string actual)
    {
        try
        {
            var expectedBytes = Convert.FromHexString(expected);
            var actualBytes = Convert.FromHexString(actual);
            return expectedBytes.Length == actualBytes.Length
                && CryptographicOperations.FixedTimeEquals(expectedBytes, actualBytes);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static string ResolveInstallDirectory(string? configured)
    {
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return Path.GetFullPath(configured.Trim().Trim('"'));
        }

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localAppData))
        {
            localAppData = Path.GetTempPath();
        }

        return Path.Combine(localAppData, "Bread", "hidshim", "bin");
    }

    private static string ResolveRollbackDirectory(string installDirectory)
    {
        var normalized = Path.GetFullPath(installDirectory)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var parent = Path.GetDirectoryName(normalized);
        if (string.IsNullOrEmpty(parent))
        {
            return normalized + ".rollback";
        }

        var name = Path.GetFileName(normalized);
        if (string.Equals(name, "bin", StringComparison.OrdinalIgnoreCase))
        {
            return Path.Combine(parent, "rollback");
        }

        return Path.Combine(parent, name + ".rollback");
    }

    private static string ResolveBundledArtifactsDirectory(string? configured)
    {
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return Path.GetFullPath(configured.Trim().Trim('"'));
        }

        return Path.Combine(AppContext.BaseDirectory, "hidshim");
    }
}
