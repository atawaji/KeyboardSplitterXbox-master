namespace Bread.Core.Masking;

/// <summary>
/// Manages per-process hiding of physical HID keyboards and mice. Raw Input cannot
/// suppress input globally, so a proxy (hidshim-style) is used to hide selected devices
/// from specific game processes while leaving the capture path untouched.
/// </summary>
public interface IHidMaskingService : IDisposable
{
    /// <summary>
    /// Raised after <see cref="Rules"/> changes.
    /// </summary>
    event EventHandler? RulesChanged;

    /// <summary>
    /// Gets whether the hiding proxy is installed and ready to apply rules.
    /// </summary>
    bool IsAvailable { get; }

    /// <summary>
    /// Gets the proxy executable path when one was located.
    /// </summary>
    string? ProxyPath { get; }

    /// <summary>
    /// Gets the current masking rules.
    /// </summary>
    IReadOnlyList<HidMaskingRule> Rules { get; }

    /// <summary>
    /// Replaces the rule set and persists it.
    /// </summary>
    void SetRules(IEnumerable<HidMaskingRule> rules);

    /// <summary>
    /// Applies the current rules to the proxy. The proxy hides matching physical devices
    /// from the target processes while they run.
    /// </summary>
    HidMaskingResult Apply();

    /// <summary>
    /// Finds target processes currently running that match the active rules.
    /// </summary>
    IReadOnlyList<int> FindTargetProcessIds();

    /// <summary>
    /// Clears the rules and asks the proxy to stop hiding devices.
    /// </summary>
    void Clear();

    /// <summary>
    /// Re-resolves the proxy executable after the helper was installed, updated or rolled back.
    /// </summary>
    void RefreshProxyPath()
    {
    }

    /// <summary>
    /// Returns running applications or games that can be offered as one-click masking rule
    /// suggestions. Suggestions never create or apply rules on their own.
    /// </summary>
    IReadOnlyList<HidShimProcessCandidate> FindRunningProcessSuggestions() => Array.Empty<HidShimProcessCandidate>();
}
