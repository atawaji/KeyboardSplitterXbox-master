namespace Bread.Infrastructure.Masking;

/// <summary>
/// Configuration for <see cref="HidShimMaskingService"/>.
/// </summary>
public sealed class HidShimOptions
{
    /// <summary>
    /// Gets the path to the hidshim-compatible CLI helper executable. The public
    /// <c>mattruggio/hidshim</c> proxy DLL is a different tool and is not compatible with this
    /// protocol. When omitted the service probes <c>HIDSHIM_PATH</c>, the application
    /// directory and <c>PATH</c> for <c>hidshim.exe</c>.
    /// </summary>
    public string? ExecutablePath { get; init; }

    /// <summary>
    /// Gets the directory where the generated rules configuration is stored. Defaults to
    /// <c>%LocalAppData%\Bread\hidshim</c>.
    /// </summary>
    public string? ConfigDirectory { get; init; }

    /// <summary>
    /// Gets the argument template used to apply rules. Supports <c>{config}</c> and
    /// <c>{configDir}</c> placeholders.
    /// </summary>
    public string ApplyArguments { get; init; } = "apply --config \"{config}\"";

    /// <summary>
    /// Gets the argument template used to clear rules. Supports <c>{config}</c> and
    /// <c>{configDir}</c> placeholders.
    /// </summary>
    public string ClearArguments { get; init; } = "clear --config \"{config}\"";

    /// <summary>
    /// Gets how long a proxy invocation may run before it is terminated.
    /// </summary>
    public TimeSpan CommandTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Gets the directory where the first-party helper is installed. Defaults to
    /// <c>%LocalAppData%\Bread\hidshim\bin</c>.
    /// </summary>
    public string? InstallDirectory { get; init; }

    /// <summary>
    /// Gets the directory containing the bundled helper artifacts
    /// (<c>hidshim.exe</c> and <c>hidshim.manifest.json</c>). Defaults to a
    /// <c>hidshim</c> folder beside the application executable.
    /// </summary>
    public string? BundledArtifactsDirectory { get; init; }

    /// <summary>
    /// Gets an optional provider used to suggest running applications or games as
    /// masking-rule targets. Primarily used by tests; when omitted running processes
    /// with visible windows are enumerated.
    /// </summary>
    public Func<IReadOnlyList<Core.Masking.HidShimProcessCandidate>>? ProcessCandidates { get; init; }
}
