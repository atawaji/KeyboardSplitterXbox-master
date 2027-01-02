namespace Bread.Infrastructure.Tests;

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Bread.Core.Masking;
using Bread.Infrastructure.Masking;

public class HidShimInstallerTests
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private sealed class TempDirectory : IDisposable
    {
        public TempDirectory()
        {
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                "Bread.HidShimInstallerTests",
                Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public string Dir(string name) => System.IO.Path.Combine(Path, name);

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Path))
                {
                    Directory.Delete(Path, recursive: true);
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private static string Sha256(string content) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content))).ToLowerInvariant();

    private static void WriteBundle(string directory, string version, string executableContent)
    {
        Directory.CreateDirectory(directory);
        var exePath = Path.Combine(directory, "hidshim.exe");
        File.WriteAllText(exePath, executableContent, new UTF8Encoding(false));
        var hash = Sha256(executableContent);
        var manifest = new HidShimManifest
        {
            SchemaVersion = 1,
            Version = version,
            Executable = "hidshim.exe",
            Sha256 = hash,
            SizeBytes = Encoding.UTF8.GetByteCount(executableContent),
            Files = new List<HidShimArtifactFile>
            {
                new()
                {
                    RelativePath = "hidshim.exe",
                    Sha256 = hash,
                    SizeBytes = Encoding.UTF8.GetByteCount(executableContent),
                },
            },
            GeneratedUtc = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
        };
        File.WriteAllText(
            Path.Combine(directory, "hidshim.manifest.json"),
            JsonSerializer.Serialize(manifest, JsonOptions),
            new UTF8Encoding(false));
    }

    private static HidShimInstaller CreateInstaller(TempDirectory temp, string bundled, string bin) =>
        new(new HidShimOptions
        {
            BundledArtifactsDirectory = temp.Dir(bundled),
            InstallDirectory = temp.Dir(bin),
        });

    [Fact]
    public void Inspect_WithoutBundledArtifacts_ReportsUnavailableAndInstallFails()
    {
        using var temp = new TempDirectory();
        var installer = CreateInstaller(temp, "bundled", "bin");

        var status = installer.Inspect();
        Assert.False(status.BundledAvailable);
        Assert.False(status.IsInstalled);
        Assert.False(status.HasRollback);
        Assert.NotNull(status.BundledError);

        var result = installer.InstallOrUpdate();
        Assert.False(result.Success);
        Assert.False(status.UpdateAvailable);
        Assert.False(Directory.Exists(installer.InstallDirectory));
    }

    [Fact]
    public void InstallOrUpdate_CopiesVerifiesAndReportsInstalledState()
    {
        using var temp = new TempDirectory();
        WriteBundle(temp.Dir("bundled"), "1.0.0", "fake helper v1");
        var installer = CreateInstaller(temp, "bundled", "bin");

        var before = installer.Inspect();
        Assert.True(before.BundledAvailable);
        Assert.Equal("1.0.0", before.BundledVersion);
        Assert.False(before.IsInstalled);
        Assert.False(before.UpdateAvailable);

        var result = installer.InstallOrUpdate();

        Assert.True(result.Success);
        Assert.True(result.Updated);
        Assert.Equal("1.0.0", result.Version);
        Assert.Equal(Path.Combine(installer.InstallDirectory, "hidshim.exe"), result.ExecutablePath);
        Assert.Equal("fake helper v1", File.ReadAllText(Path.Combine(installer.InstallDirectory, "hidshim.exe")));
        Assert.True(File.Exists(Path.Combine(installer.InstallDirectory, "hidshim.manifest.json")));

        var after = installer.Inspect();
        Assert.True(after.IsInstalled);
        Assert.Equal("1.0.0", after.InstalledVersion);
        Assert.False(after.HasRollback);
        Assert.False(after.UpdateAvailable);
        Assert.Equal(result.ExecutablePath, after.InstalledExecutablePath);
    }

    [Fact]
    public void InstallOrUpdate_WhenUpToDate_IsANoOp()
    {
        using var temp = new TempDirectory();
        WriteBundle(temp.Dir("bundled"), "1.0.0", "fake helper v1");
        var installer = CreateInstaller(temp, "bundled", "bin");
        Assert.True(installer.InstallOrUpdate().Success);

        var result = installer.InstallOrUpdate();

        Assert.True(result.Success);
        Assert.False(result.Updated);
        Assert.Contains("already installed", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(installer.Inspect().HasRollback);
    }

    [Fact]
    public void InstallOrUpdate_ChecksumMismatch_FailsAndLeavesExistingInstallUntouched()
    {
        using var temp = new TempDirectory();
        WriteBundle(temp.Dir("bundled"), "1.0.0", "fake helper v1");
        var installer = CreateInstaller(temp, "bundled", "bin");
        Assert.True(installer.InstallOrUpdate().Success);

        WriteBundle(temp.Dir("bundled"), "2.0.0", "fake helper v2");
        var manifestPath = Path.Combine(temp.Dir("bundled"), "hidshim.manifest.json");
        File.WriteAllText(manifestPath, File.ReadAllText(manifestPath).Replace(Sha256("fake helper v2"), new string('0', 64)));
        // Also corrupt the executable itself to exercise checksum verification of bundled files.
        File.WriteAllText(Path.Combine(temp.Dir("bundled"), "hidshim.exe"), "tampered helper v2");

        var result = installer.InstallOrUpdate();

        Assert.False(result.Success);
        Assert.Equal("fake helper v1", File.ReadAllText(Path.Combine(installer.InstallDirectory, "hidshim.exe")));
        var status = installer.Inspect();
        Assert.True(status.IsInstalled);
        Assert.Equal("1.0.0", status.InstalledVersion);
        Assert.False(status.HasRollback);
    }

    [Fact]
    public void Update_ThenRollback_RestoresPreviousVersionAndClearsRollbackCopy()
    {
        using var temp = new TempDirectory();
        WriteBundle(temp.Dir("bundled"), "1.0.0", "fake helper v1");
        var installer = CreateInstaller(temp, "bundled", "bin");
        Assert.True(installer.InstallOrUpdate().Success);

        WriteBundle(temp.Dir("bundled"), "2.0.0", "fake helper v2");
        var updated = installer.Inspect();
        Assert.True(updated.UpdateAvailable);

        var update = installer.InstallOrUpdate();

        Assert.True(update.Success);
        Assert.True(update.Updated);
        Assert.Equal("2.0.0", update.Version);
        Assert.Equal("fake helper v2", File.ReadAllText(Path.Combine(installer.InstallDirectory, "hidshim.exe")));
        var afterUpdate = installer.Inspect();
        Assert.True(afterUpdate.IsInstalled);
        Assert.Equal("2.0.0", afterUpdate.InstalledVersion);
        Assert.True(afterUpdate.HasRollback);
        Assert.Equal("1.0.0", afterUpdate.RollbackVersion);
        Assert.False(afterUpdate.UpdateAvailable);

        var rollback = installer.Rollback();

        Assert.True(rollback.Success);
        Assert.True(rollback.RolledBack);
        Assert.Equal("1.0.0", rollback.Version);
        Assert.Equal("fake helper v1", File.ReadAllText(Path.Combine(installer.InstallDirectory, "hidshim.exe")));
        var afterRollback = installer.Inspect();
        Assert.Equal("1.0.0", afterRollback.InstalledVersion);
        Assert.False(afterRollback.HasRollback);
        Assert.True(afterRollback.UpdateAvailable);
    }

    [Fact]
    public void Rollback_WithoutVerifiedCopy_FailsWithoutChangingInstall()
    {
        using var temp = new TempDirectory();
        WriteBundle(temp.Dir("bundled"), "1.0.0", "fake helper v1");
        var installer = CreateInstaller(temp, "bundled", "bin");
        Assert.True(installer.InstallOrUpdate().Success);

        var result = installer.Rollback();

        Assert.False(result.Success);
        Assert.Equal("fake helper v1", File.ReadAllText(Path.Combine(installer.InstallDirectory, "hidshim.exe")));
        Assert.Equal("1.0.0", installer.Inspect().InstalledVersion);
    }

    [Fact]
    public void CorruptInstalledManifest_IsReportedAndCanBeRepaired()
    {
        using var temp = new TempDirectory();
        WriteBundle(temp.Dir("bundled"), "1.0.0", "fake helper v1");
        var installer = CreateInstaller(temp, "bundled", "bin");
        Assert.True(installer.InstallOrUpdate().Success);

        File.WriteAllText(Path.Combine(installer.InstallDirectory, "hidshim.exe"), "corrupted");
        var broken = installer.Inspect();
        Assert.False(broken.IsInstalled);
        Assert.NotNull(broken.InstalledError);

        var repaired = installer.InstallOrUpdate();
        Assert.True(repaired.Success);
        Assert.True(installer.Inspect().IsInstalled);
        Assert.Equal("fake helper v1", File.ReadAllText(Path.Combine(installer.InstallDirectory, "hidshim.exe")));
    }

    [Fact]
    public void Service_CanRefreshProxyPathAfterExplicitExecutableAppears()
    {
        using var temp = new TempDirectory();
        var explicitPath = temp.Dir("hidshim.exe");
        using var service = new HidShimMaskingService(new HidShimOptions
        {
            ExecutablePath = explicitPath,
            ConfigDirectory = temp.Path,
        });
        Assert.False(service.IsAvailable);

        File.WriteAllText(explicitPath, "fake");
        service.RefreshProxyPath();

        Assert.True(service.IsAvailable);
        Assert.Equal(explicitPath, service.ProxyPath);
    }
}
