namespace Bread.Desktop.Rendering;

/// <summary>
/// Process-wide snapshot of the renderer configuration and what the 3D viewport actually
/// rendered with. Avalonia's adapter callback runs before any window exists and Skia reports
/// the GPU/software context while drawing a frame, so the state is published here and the
/// Visual Mapper view model subscribes to it.
/// </summary>
public static class RenderDiagnostics
{
    private static readonly object Sync = new();

    private static bool _useDedicatedGpuRequested;
    private static bool _adapterSelectionReported;
    private static string? _selectedAdapter;
    private static string? _adapterSelectionNote;
    private static bool? _usingGpu;
    private static string? _fallbackReason;
    private static string _statusText = BuildStatus(
        useDedicatedGpu: false,
        selectedAdapter: null,
        usingGpu: null,
        fallbackReason: null);

    /// <summary>Raised when the displayed renderer status changes.</summary>
    public static event EventHandler? Changed;

    public static bool UseDedicatedGpuRequested
    {
        get
        {
            lock (Sync)
            {
                return _useDedicatedGpuRequested;
            }
        }
    }

    public static bool? UsingGpu
    {
        get
        {
            lock (Sync)
            {
                return _usingGpu;
            }
        }
    }

    public static string? SelectedAdapter
    {
        get
        {
            lock (Sync)
            {
                return _selectedAdapter;
            }
        }
    }

    public static string? FallbackReason
    {
        get
        {
            lock (Sync)
            {
                return _fallbackReason;
            }
        }
    }

    public static string CurrentStatusText
    {
        get
        {
            lock (Sync)
            {
                return _statusText;
            }
        }
    }

    /// <summary>
    /// Records the persisted dedicated-GPU choice loaded before Avalonia starts and clears
    /// any render observations from an earlier startup.
    /// </summary>
    public static void ConfigureStartup(bool useDedicatedGpu)
    {
        var changed = false;
        lock (Sync)
        {
            var status = BuildStatus(useDedicatedGpu, selectedAdapter: null, usingGpu: null, fallbackReason: null);
            changed = _useDedicatedGpuRequested != useDedicatedGpu
                || _usingGpu is not null
                || _statusText != status;
            _useDedicatedGpuRequested = useDedicatedGpu;
            _adapterSelectionReported = false;
            _selectedAdapter = null;
            _adapterSelectionNote = null;
            _usingGpu = null;
            _fallbackReason = null;
            _statusText = status;
        }

        if (changed)
        {
            Changed?.Invoke(null, EventArgs.Empty);
        }
    }

    /// <summary>Records the adapter chosen by Avalonia's Win32 adapter selection callback.</summary>
    public static void ReportAdapterSelection(string? adapterDescription, string? note = null)
    {
        Update(useDedicatedGpu => (useDedicatedGpu,
            SelectedAdapter: string.IsNullOrWhiteSpace(adapterDescription) ? null : adapterDescription.Trim(),
            FallbackReason: null,
            AdapterSelectionReported: true,
            AdapterSelectionNote: note,
            UsingGpu: _usingGpu));
    }

    /// <summary>Records that adapter selection or GPU context creation fell back to defaults.</summary>
    public static void ReportAdapterSelectionFallback(string reason)
    {
        Update(useDedicatedGpu => (useDedicatedGpu,
            SelectedAdapter: null,
            FallbackReason: string.IsNullOrWhiteSpace(reason) ? null : reason,
            AdapterSelectionReported: true,
            AdapterSelectionNote: reason,
            UsingGpu: _usingGpu));
    }

    /// <summary>
    /// Records whether the latest custom Skia draw operation leased a GPU context
    /// (<c>GrContext != null</c>) or a CPU/software context.
    /// </summary>
    public static void ReportRenderBackend(bool usingGpu)
    {
        Update(useDedicatedGpu =>
        {
            var fallback = usingGpu
                ? null
                : useDedicatedGpu
                    ? _adapterSelectionNote
                        ?? "ANGLE/Direct3D 11 produced no GPU context; using Skia software rendering."
                    : null;
            return (useDedicatedGpu,
                SelectedAdapter: _selectedAdapter,
                FallbackReason: fallback,
                AdapterSelectionReported: _adapterSelectionReported,
                AdapterSelectionNote: _adapterSelectionNote,
                UsingGpu: usingGpu);
        });
    }

    /// <summary>Resets the report to the unconfigured startup state (unit tests).</summary>
    public static void ResetForTests()
    {
        ConfigureStartup(useDedicatedGpu: false);
    }

    private static void Update(
        Func<bool, (bool UseDedicatedGpu, string? SelectedAdapter, string? FallbackReason, bool AdapterSelectionReported, string? AdapterSelectionNote, bool? UsingGpu)> update)
    {
        var changed = false;
        lock (Sync)
        {
            var next = update(_useDedicatedGpuRequested);
            var status = BuildStatus(next.UseDedicatedGpu, next.SelectedAdapter, next.UsingGpu, next.FallbackReason);
            changed = _selectedAdapter != next.SelectedAdapter
                || _adapterSelectionReported != next.AdapterSelectionReported
                || _adapterSelectionNote != next.AdapterSelectionNote
                || _usingGpu != next.UsingGpu
                || _fallbackReason != next.FallbackReason
                || _statusText != status;
            _useDedicatedGpuRequested = next.UseDedicatedGpu;
            _selectedAdapter = next.SelectedAdapter;
            _fallbackReason = next.FallbackReason;
            _adapterSelectionReported = next.AdapterSelectionReported;
            _adapterSelectionNote = next.AdapterSelectionNote;
            _usingGpu = next.UsingGpu;
            _statusText = status;
        }

        if (changed)
        {
            Changed?.Invoke(null, EventArgs.Empty);
        }
    }

    private static string BuildStatus(
        bool useDedicatedGpu,
        string? selectedAdapter,
        bool? usingGpu,
        string? fallbackReason)
    {
        if (usingGpu is null)
        {
            return useDedicatedGpu
                ? "Renderer: dedicated GPU requested (waiting for the first 3D frame)."
                : "Renderer: automatic (waiting for the first 3D frame).";
        }

        if (usingGpu == true)
        {
            if (!string.IsNullOrWhiteSpace(selectedAdapter))
            {
                return $"Renderer: GPU accelerated via {selectedAdapter}.";
            }

            return "Renderer: GPU accelerated (Skia GPU context).";
        }

        if (useDedicatedGpu)
        {
            var reason = string.IsNullOrWhiteSpace(fallbackReason)
                ? "GPU acceleration unavailable; using Skia software rendering."
                : fallbackReason;
            return $"Renderer: software fallback ({reason})";
        }

        return "Renderer: software (Skia CPU).";
    }
}
