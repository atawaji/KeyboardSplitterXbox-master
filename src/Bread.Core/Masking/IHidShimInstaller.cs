namespace Bread.Core.Masking;

/// <summary>Snapshot of bundled and installed first-party hidshim helper state.</summary>
public sealed record HidShimInstallationStatus(
    bool BundledAvailable,
    string? BundledVersion,
    string? BundledError,
    bool IsInstalled,
    string? InstalledVersion,
    string? InstalledExecutablePath,
    bool HasRollback,
    string? RollbackVersion,
    bool UpdateAvailable,
    string? InstalledError);

/// <summary>Outcome of installing, updating or rolling back the helper.</summary>
public sealed record HidShimInstallResult(
    bool Success,
    string Message,
    string? Version = null,
    bool Updated = false,
    bool RolledBack = false,
    string? ExecutablePath = null);

/// <summary>
/// Installs, verifies and rolls back the first-party hidshim helper from artifacts bundled
/// with Bread. Installation is per-user and never writes outside the configured helper
/// directories.
/// </summary>
public interface IHidShimInstaller
{
    /// <summary>Gets the directory managed by the installer.</summary>
    string InstallDirectory { get; }

    /// <summary>Gets the directory containing the single-level rollback copy.</summary>
    string RollbackDirectory { get; }

    /// <summary>Gets the directory containing the bundled helper artifacts.</summary>
    string BundledArtifactsDirectory { get; }

    /// <summary>Inspects bundled, installed and rollback helper state without changing files.</summary>
    HidShimInstallationStatus Inspect();

    /// <summary>Installs a fresh helper or updates/repairs an existing one after verification.</summary>
    HidShimInstallResult InstallOrUpdate();

    /// <summary>Restores the previous validated helper copy saved by the last install/update.</summary>
    HidShimInstallResult Rollback();
}

/// <summary>One running application or game suggested as a masking rule target.</summary>
public sealed record HidShimProcessCandidate(
    int ProcessId,
    string ProcessName,
    string? WindowTitle = null,
    string? ExecutablePath = null)
{
    /// <summary>Gets a human-readable label for the process picker.</summary>
    public string DisplayName => string.IsNullOrWhiteSpace(WindowTitle)
        ? $"{ProcessName} (PID {ProcessId})"
        : $"{WindowTitle} - {ProcessName} (PID {ProcessId})";
}
