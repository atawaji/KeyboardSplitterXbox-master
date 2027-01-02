namespace Bread.Desktop.Tests;

using Avalonia;
using Avalonia.Platform;
using Bread.Application;
using Bread.Application.Settings;
using Bread.Application.Tests;
using Bread.Core.Domain;
using Bread.Core.Input;
using Bread.Core.Settings;
using Bread.Desktop.Rendering;
using Bread.Desktop.Services;
using Bread.Desktop.ViewModels;

[CollectionDefinition("RenderDiagnostics", DisableParallelization = true)]
public sealed class RenderDiagnosticsCollectionDefinition
{
}

[Collection("RenderDiagnostics")]
public sealed class RenderingTests
{
    private sealed class NoopStartupRegistration : IStartupRegistration
    {
        public bool IsEnabled() => false;

        public bool SetEnabled(bool enabled, out string? error)
        {
            error = null;
            return true;
        }
    }

    [Fact]
    public void RenderingPreferences_DefaultFalseAndRoundTripAsCamelCaseJson()
    {
        using var fixture = new HostFixture();
        var path = fixture.Temp.File(SettingsStore.FileName);
        var store = new SettingsStore(path);

        var defaults = new AppSettings();
        Assert.False(defaults.Rendering.UseDedicatedGpu);
        Assert.Empty(defaults.Validate());

        defaults.Rendering.UseDedicatedGpu = true;
        var clone = defaults.Clone();
        clone.Rendering.UseDedicatedGpu = false;
        Assert.True(defaults.Rendering.UseDedicatedGpu);
        Assert.False(clone.Rendering.UseDedicatedGpu);

        store.Save(defaults);
        var json = File.ReadAllText(path);
        Assert.Contains("\"rendering\"", json);
        Assert.Contains("\"useDedicatedGpu\": true", json);
        Assert.True(store.Load().Rendering.UseDedicatedGpu);

        File.WriteAllText(path, "{ \"schemaVersion\": 1 }");
        var withoutSection = store.Load();
        Assert.NotNull(withoutSection.Rendering);
        Assert.False(withoutSection.Rendering.UseDedicatedGpu);
    }

    [Fact]
    public void SettingsService_RenderingChangeRequiresRestartAndReportsRendererMessage()
    {
        using var fixture = new HostFixture();
        var service = new SettingsService(fixture.Temp.File(SettingsStore.FileName));

        var initial = new AppSettings();
        var first = service.Save(initial);
        Assert.True(first.Success);
        Assert.False(first.RestartRequired);
        Assert.DoesNotContain("Graphics renderer", first.Message);

        var enabled = new AppSettings();
        enabled.Rendering.UseDedicatedGpu = true;
        Assert.True(SettingsService.RequiresRestart(initial, enabled));
        Assert.False(SettingsService.RequiresRestart(initial, initial.Clone()));

        var saved = service.Save(enabled);
        Assert.True(saved.Success);
        Assert.True(saved.RestartRequired);
        Assert.Contains("Graphics renderer changes take effect the next time Bread starts.", saved.Message);
        Assert.True(service.Current.Rendering.UseDedicatedGpu);

        var reloaded = new SettingsService(service.FilePath);
        Assert.True(reloaded.Load().Rendering.UseDedicatedGpu);
    }

    [Fact]
    public void SettingsViewModel_TogglesDedicatedGpuPersistsAndReportsRestart()
    {
        using var fixture = new HostFixture();
        using var host = fixture.CreateHost();
        var path = fixture.Temp.File(SettingsStore.FileName);
        var service = new SettingsService(path);
        service.Load();
        var vm = new SettingsViewModel(service, host, new NoopStartupRegistration());

        Assert.False(vm.UseDedicatedGpu);
        vm.UseDedicatedGpu = true;
        vm.Save();

        Assert.False(vm.IsStatusError);
        Assert.True(vm.UseDedicatedGpu);
        Assert.Contains(
            "Graphics renderer changes take effect the next time Bread starts.",
            vm.StatusMessage);
        Assert.True(service.Current.Rendering.UseDedicatedGpu);

        var reloaded = new SettingsService(path);
        Assert.True(reloaded.Load().Rendering.UseDedicatedGpu);

        vm.UseDedicatedGpu = false;
        vm.RevertCommand.Execute(null);
        Assert.True(vm.UseDedicatedGpu);
    }

    [Fact]
    public void RendererStartup_LoadsPersistedFlagAndFailsClosed()
    {
        using var fixture = new HostFixture();
        var path = fixture.Temp.File(SettingsStore.FileName);

        Assert.False(RendererStartup.LoadUseDedicatedGpu(path));
        Assert.False(RendererStartup.LoadUseDedicatedGpu(fixture.Temp.File("missing.json")));

        var store = new SettingsStore(path);
        var settings = new AppSettings();
        settings.Rendering.UseDedicatedGpu = true;
        store.Save(settings);
        Assert.True(RendererStartup.LoadUseDedicatedGpu(path));

        File.WriteAllText(path, "{ not json");
        Assert.False(RendererStartup.LoadUseDedicatedGpu(path));

        File.WriteAllText(
            path,
            "{ \"schemaVersion\": 1, \"rendering\": { \"useDedicatedGpu\": true }, \"performance\": { \"inputQueueCapacity\": 2 } }");
        Assert.False(RendererStartup.LoadUseDedicatedGpu(path));
    }

    [Fact]
    public void RendererStartup_CreatesDefaultOrDedicatedWin32Options()
    {
        var defaultOptions = RendererStartup.CreateWin32PlatformOptions(useDedicatedGpu: false);
        var freshOptions = new Win32PlatformOptions();
        Assert.Null(defaultOptions.GraphicsAdapterSelectionCallback);
        Assert.Equal(freshOptions.RenderingMode, defaultOptions.RenderingMode);

        var dedicated = RendererStartup.CreateWin32PlatformOptions(useDedicatedGpu: true);
        Assert.Equal(
            new[] { Win32RenderingMode.AngleEgl, Win32RenderingMode.Software },
            dedicated.RenderingMode);
        Assert.NotNull(dedicated.GraphicsAdapterSelectionCallback);

        static int CustomSelector(IReadOnlyList<PlatformGraphicsDeviceAdapterDescription> _) => 7;
        var custom = RendererStartup.CreateWin32PlatformOptions(
            useDedicatedGpu: true,
            adapterSelector: CustomSelector);
        Assert.Equal(7, custom.GraphicsAdapterSelectionCallback!(Array.Empty<PlatformGraphicsDeviceAdapterDescription>()));
    }

    [Fact]
    public void GpuAdapterSelector_PrefersDiscreteOverIntegratedAndPenalizesSoftware()
    {
        var adapters = new[]
        {
            new PlatformGraphicsDeviceAdapterDescription { Description = "Intel(R) UHD Graphics 620" },
            new PlatformGraphicsDeviceAdapterDescription { Description = "NVIDIA GeForce RTX 3060" },
        };
        Assert.Equal(1, GpuAdapterSelector.SelectIndex(adapters));
        Assert.Equal(0, GpuAdapterSelector.SelectIndex(Array.Empty<PlatformGraphicsDeviceAdapterDescription>()));

        var softwareSecond = new[]
        {
            new PlatformGraphicsDeviceAdapterDescription { Description = "AMD Radeon RX 6800" },
            new PlatformGraphicsDeviceAdapterDescription { Description = "Microsoft Basic Render Driver" },
        };
        Assert.Equal(0, GpuAdapterSelector.SelectIndex(softwareSecond));

        var softwareFirst = softwareSecond.Reverse().ToArray();
        Assert.Equal(1, GpuAdapterSelector.SelectIndex(softwareFirst));
    }

    [Fact]
    public void SelectAdapterWithDiagnostics_ReportsAdapterFallbackAndRenderBackend()
    {
        try
        {
            RenderDiagnostics.ResetForTests();
            RenderDiagnostics.ConfigureStartup(useDedicatedGpu: true);
            Assert.True(RenderDiagnostics.UseDedicatedGpuRequested);
            Assert.Contains("dedicated GPU requested", RenderDiagnostics.CurrentStatusText);

            var events = 0;
            var emptyEvents = 0;
            RenderDiagnostics.Changed += OnChanged;
            try
            {
                var adapters = new[]
                {
                    new PlatformGraphicsDeviceAdapterDescription { Description = "Intel(R) Iris Xe Graphics" },
                    new PlatformGraphicsDeviceAdapterDescription { Description = "NVIDIA GeForce RTX 4070" },
                };
                var index = RendererStartup.SelectAdapterWithDiagnostics(adapters);
                Assert.Equal(1, index);
                Assert.Equal("NVIDIA GeForce RTX 4070", RenderDiagnostics.SelectedAdapter);
                Assert.Null(RenderDiagnostics.FallbackReason);
                Assert.True(events >= 1);

                RenderDiagnostics.ReportRenderBackend(usingGpu: true);
                Assert.True(RenderDiagnostics.UsingGpu);
                Assert.Contains(
                    "Renderer: GPU accelerated via NVIDIA GeForce RTX 4070.",
                    RenderDiagnostics.CurrentStatusText);

                RenderDiagnostics.Changed += OnEmptyChanged;
                try
                {
                    Assert.Equal(0, RendererStartup.SelectAdapterWithDiagnostics(Array.Empty<PlatformGraphicsDeviceAdapterDescription>()));
                    Assert.Null(RenderDiagnostics.SelectedAdapter);
                    Assert.Contains("No graphics adapters", RenderDiagnostics.FallbackReason);

                    RenderDiagnostics.ReportRenderBackend(usingGpu: false);
                    Assert.False(RenderDiagnostics.UsingGpu);
                    Assert.Contains("Renderer: software fallback", RenderDiagnostics.CurrentStatusText);
                    Assert.Contains("No graphics adapters", RenderDiagnostics.CurrentStatusText);
                    Assert.True(emptyEvents >= 1);
                }
                finally
                {
                    RenderDiagnostics.Changed -= OnEmptyChanged;
                }
            }
            finally
            {
                RenderDiagnostics.Changed -= OnChanged;
            }

            void OnChanged(object? sender, EventArgs e) => events++;
            void OnEmptyChanged(object? sender, EventArgs e) => emptyEvents++;
        }
        finally
        {
            RenderDiagnostics.ResetForTests();
        }
    }

    [Fact]
    public void SelectAdapterWithDiagnostics_NullAdaptersFallsBackToIndexZero()
    {
        try
        {
            RenderDiagnostics.ResetForTests();
            RenderDiagnostics.ConfigureStartup(useDedicatedGpu: true);

            var index = RendererStartup.SelectAdapterWithDiagnostics(null!);

            Assert.Equal(0, index);
            Assert.Null(RenderDiagnostics.SelectedAdapter);
            Assert.Contains("No graphics adapters", RenderDiagnostics.FallbackReason);
        }
        finally
        {
            RenderDiagnostics.ResetForTests();
        }
    }

    [Fact]
    public void VisualMapperViewModel_TracksRendererStatusAndStopsAfterDispose()
    {
        try
        {
            RenderDiagnostics.ResetForTests();
            RenderDiagnostics.ConfigureStartup(useDedicatedGpu: false);

            using var fixture = new HostFixture();
            using var host = fixture.CreateHost();
            using var store = new InputStateStore();
            var registry = new VisualLayoutRegistry();
            var profile = new MappingProfile(
                "test-profile",
                "Test profile",
                AnsiKeyboardLayout.LayoutId,
                XboxControllerLayout.LayoutId);
            var status = new StatusRecorder();
            var vm = new VisualMapperViewModel(host, status.Report, store, registry, profile);
            var changed = new List<string?>();
            vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

            Assert.Equal(RenderDiagnostics.CurrentStatusText, vm.RendererStatusText);
            Assert.Contains("automatic", vm.RendererStatusText);

            RenderDiagnostics.ReportRenderBackend(usingGpu: true);
            Assert.Contains("GPU accelerated", vm.RendererStatusText);
            Assert.Contains(nameof(VisualMapperViewModel.RendererStatusText), changed);

            var beforeDispose = vm.RendererStatusText;
            vm.Dispose();

            RenderDiagnostics.ConfigureStartup(useDedicatedGpu: true);
            RenderDiagnostics.ReportRenderBackend(usingGpu: false);
            Assert.Equal(beforeDispose, vm.RendererStatusText);
        }
        finally
        {
            RenderDiagnostics.ResetForTests();
        }
    }
}
