namespace Bread.Desktop.Rendering;

using Avalonia;
using Avalonia.Platform;
using Bread.Application;
using Bread.Core.Settings;

/// <summary>
/// Loads the persisted renderer preference before Avalonia initializes and builds the Win32
/// platform options. The dedicated-GPU path requests ANGLE/Direct3D 11 first and keeps the
/// software renderer as the safe fallback.
/// </summary>
public static class RendererStartup
{
    /// <summary>
    /// Reads <c>settings.json</c> from the default Bread data directory without touching the
    /// full application host. Missing, unreadable or invalid settings fail closed to the
    /// default automatic renderer.
    /// </summary>
    public static bool LoadUseDedicatedGpu(string? settingsFilePath = null)
    {
        var path = settingsFilePath
            ?? Path.Combine(BreadHostOptions.DefaultDataDirectory, SettingsStore.FileName);
        try
        {
            var store = new SettingsStore(path);
            var loaded = store.Load();
            if (loaded.Validate().Count > 0)
            {
                return false;
            }

            return loaded.Rendering?.UseDedicatedGpu == true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Creates the Win32 platform options for the chosen renderer mode. Disabled mode leaves
    /// Avalonia's defaults untouched (no rendering mode list and no adapter callback).
    /// </summary>
    public static Win32PlatformOptions CreateWin32PlatformOptions(
        bool useDedicatedGpu,
        Func<IReadOnlyList<PlatformGraphicsDeviceAdapterDescription>, int>? adapterSelector = null)
    {
        if (!useDedicatedGpu)
        {
            return new Win32PlatformOptions();
        }

        return new Win32PlatformOptions
        {
            RenderingMode = new[]
            {
                Win32RenderingMode.AngleEgl,
                Win32RenderingMode.Software,
            },
            GraphicsAdapterSelectionCallback = adapterSelector ?? SelectAdapterWithDiagnostics,
        };
    }

    /// <summary>
    /// Avalonia adapter callback used when the dedicated-GPU option is enabled. Reports the
    /// chosen adapter or the fallback reason and always returns a valid index.
    /// </summary>
    public static int SelectAdapterWithDiagnostics(
        IReadOnlyList<PlatformGraphicsDeviceAdapterDescription> adapters)
    {
        if (adapters is null || adapters.Count == 0)
        {
            RenderDiagnostics.ReportAdapterSelectionFallback(
                "No graphics adapters were reported by ANGLE; using the default software fallback.");
            return 0;
        }

        try
        {
            var index = GpuAdapterSelector.SelectIndex(adapters);
            if (index < 0 || index >= adapters.Count)
            {
                index = 0;
            }

            RenderDiagnostics.ReportAdapterSelection(adapters[index].Description);
            return index;
        }
        catch (Exception exception)
        {
            RenderDiagnostics.ReportAdapterSelectionFallback(
                $"Adapter selection failed ({exception.Message}); using the default software fallback.");
            return 0;
        }
    }
}
