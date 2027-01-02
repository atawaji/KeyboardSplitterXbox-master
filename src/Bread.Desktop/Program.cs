namespace Bread.Desktop;

using Avalonia;
using Bread.Desktop.Rendering;

/// <summary>
/// Avalonia process entry point. Keeps the explicit startup so the app can be launched
/// through the normal Windows executable without generated WPF plumbing.
/// </summary>
public static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        var useDedicatedGpu = RendererStartup.LoadUseDedicatedGpu();
        RenderDiagnostics.ConfigureStartup(useDedicatedGpu);
        BuildAvaloniaApp(useDedicatedGpu).StartWithClassicDesktopLifetime(args);
    }

    /// <summary>
    /// Avalonia entry point kept callable without loading user settings (tests and design
    /// tooling use the default automatic renderer path).
    /// </summary>
    public static AppBuilder BuildAvaloniaApp() => BuildAvaloniaApp(useDedicatedGpu: false);

    /// <summary>Builds the Avalonia app with the persisted dedicated-GPU choice applied.</summary>
    public static AppBuilder BuildAvaloniaApp(bool useDedicatedGpu)
    {
        var builder = AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
        if (useDedicatedGpu)
        {
            builder = builder.With(RendererStartup.CreateWin32PlatformOptions(useDedicatedGpu: true));
        }

        return builder;
    }
}
