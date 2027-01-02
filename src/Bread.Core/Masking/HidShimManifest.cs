namespace Bread.Core.Masking;

/// <summary>One file shipped with the first-party hidshim helper.</summary>
public sealed class HidShimArtifactFile
{
    /// <summary>Gets or sets the file name relative to the helper directory.</summary>
    public string RelativePath { get; set; } = string.Empty;

    /// <summary>Gets or sets the lowercase SHA-256 digest of the file.</summary>
    public string Sha256 { get; set; } = string.Empty;

    /// <summary>Gets or sets the file length in bytes.</summary>
    public long SizeBytes { get; set; }
}

/// <summary>
/// Manifest describing a bundled or installed first-party hidshim helper build. It is
/// produced beside the bundled artifacts and copied into the install directory so the
/// installer can verify every artifact and support rollback.
/// </summary>
public sealed class HidShimManifest
{
    /// <summary>Current manifest schema version.</summary>
    public const int CurrentSchemaVersion = 1;

    /// <summary>Gets or sets the manifest schema version.</summary>
    public int SchemaVersion { get; set; } = CurrentSchemaVersion;

    /// <summary>Gets or sets the helper version.</summary>
    public string Version { get; set; } = string.Empty;

    /// <summary>Gets or sets the executable file name.</summary>
    public string Executable { get; set; } = "hidshim.exe";

    /// <summary>Gets or sets the lowercase SHA-256 digest of the executable.</summary>
    public string Sha256 { get; set; } = string.Empty;

    /// <summary>Gets or sets the executable size in bytes.</summary>
    public long SizeBytes { get; set; }

    /// <summary>Gets or sets every shipped helper file with its digest.</summary>
    public List<HidShimArtifactFile> Files { get; set; } = new();

    /// <summary>Gets the UTC creation timestamp recorded when the manifest was generated.</summary>
    public DateTimeOffset GeneratedUtc { get; set; } = DateTimeOffset.UtcNow;
}
