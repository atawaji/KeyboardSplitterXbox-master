namespace Bread.Desktop.Tests;

using Bread.Application;
using Bread.Application.Tests;
using Bread.Core.Domain;
using Bread.Core.Preset;
using Bread.Desktop.ViewModels;

public class PresetsPhase5ATests
{
    private static PresetsViewModel CreateViewModel(BreadHost host, StatusRecorder status) =>
        new(host, status.Report);

    [Fact]
    public void Diagnostics_ShowWarningsAndErrorsAndWarningsStillAllowSaving()
    {
        using var fixture = new HostFixture();
        using var host = fixture.CreateHost();
        var status = new StatusRecorder();
        var vm = CreateViewModel(host, status);

        vm.NewPresetName = "warn";
        vm.AddPresetCommand.Execute(null);
        var customItem = vm.SelectedPresetItem!;
        vm.SelectedPreset!.Reset();

        // Force a selection refresh so diagnostics reflect the direct model edit.
        vm.SelectedPresetItem = vm.PresetItems.Single(item => item.Model.Name == "default");
        vm.SelectedPresetItem = customItem;

        Assert.False(vm.HasValidationErrors);
        Assert.True(vm.HasValidationWarnings);
        Assert.NotEmpty(vm.ValidationWarnings);
        Assert.Contains(vm.ValidationWarnings, warning => warning.Contains("unused", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("Not saved to the presets file yet.", vm.ChangeSummary);
        Assert.False(vm.HasChangeDetails);
        Assert.False(vm.CanResetSelectedPreset);

        vm.SavePresetsCommand.Execute(null);
        Assert.True(File.Exists(vm.PresetsFilePath));
        Assert.False(status.Last.IsError);
        Assert.False(vm.HasUnsavedChanges);
        Assert.True(vm.HasValidationWarnings);

        var broken = new Preset { Name = "broken" };
        broken.Chords.Add(new PresetChord((uint)XboxButton.A));
        host.PresetManager.AddPreset(broken);
        vm.RefreshFromHost(broken);

        Assert.True(vm.HasValidationErrors);
        Assert.NotEmpty(vm.ValidationErrors);
        Assert.Contains(vm.ValidationErrors, error => error.Contains("no keys assigned", StringComparison.OrdinalIgnoreCase));

        vm.SavePresetsCommand.Execute(null);
        Assert.True(status.Last.IsError);
        Assert.Contains("Preset 'broken' is invalid", status.Last.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ChangeSummaryAndReset_RevertSelectedCustomPresetToSavedCopy()
    {
        using var fixture = new HostFixture();
        using var host = fixture.CreateHost();
        var status = new StatusRecorder();
        var vm = CreateViewModel(host, status);

        vm.NewPresetName = "alpha";
        vm.AddPresetCommand.Execute(null);
        vm.NewButton = XboxButton.B;
        vm.NewKey = InputKey.K;
        vm.AddButtonBindingCommand.Execute(null);
        vm.SavePresetsCommand.Execute(null);

        var preset = vm.SelectedPreset!;
        Assert.Equal("Matches the saved presets file.", vm.ChangeSummary);
        Assert.False(vm.HasChangeDetails);
        Assert.Empty(vm.ChangeDetails);
        Assert.False(vm.CanResetSelectedPreset);
        Assert.False(vm.ResetPresetCommand.CanExecute(null));

        vm.SelectedPresetSocd = SocdMode.LastInputWins;

        Assert.True(vm.HasUnsavedChanges);
        Assert.True(vm.CanResetSelectedPreset);
        Assert.True(vm.ResetPresetCommand.CanExecute(null));
        Assert.True(vm.HasChangeDetails);
        Assert.Contains(vm.ChangeDetails, change => change.Contains("SOCD mode: None -> LastInputWins", StringComparison.Ordinal));
        Assert.Contains("1 unsaved change", vm.ChangeSummary, StringComparison.Ordinal);
        Assert.Equal(SocdMode.LastInputWins, preset.SocdMode);

        vm.ResetPresetCommand.Execute(null);

        Assert.Same(preset, vm.SelectedPreset);
        Assert.Equal(SocdMode.None, preset.SocdMode);
        Assert.False(vm.HasUnsavedChanges);
        Assert.Equal("Matches the saved presets file.", vm.ChangeSummary);
        Assert.Empty(vm.ChangeDetails);
        Assert.False(vm.CanResetSelectedPreset);
        Assert.Equal("Preset 'alpha' reset to the saved copy.", status.Last.Message);
        Assert.False(status.Last.IsError);
    }

    [Fact]
    public void JsonExportImport_RoundTripsAndRenamesDuplicateCustomPreset()
    {
        using var fixture = new HostFixture();
        using var host = fixture.CreateHost();
        var status = new StatusRecorder();
        var vm = CreateViewModel(host, status);
        var expectedDefaultPath = Path.Combine(
            Path.GetDirectoryName(Path.GetFullPath(host.PresetManager.PresetsFilePath))!,
            "preset-export.breadctrl");
        Assert.Equal(expectedDefaultPath, vm.ExchangePath);

        vm.NewPresetName = "source";
        vm.AddPresetCommand.Execute(null);
        vm.NewButton = XboxButton.Y;
        vm.NewKey = InputKey.J;
        vm.AddButtonBindingCommand.Execute(null);
        var exportPath = fixture.Temp.File("preset-exchange.json");
        vm.ExchangePath = exportPath;
        Assert.True(vm.ExportPresetJsonCommand.CanExecute(null));
        Assert.True(vm.ImportPresetJsonCommand.CanExecute(null));

        vm.ExportPresetJsonCommand.Execute(null);

        Assert.True(File.Exists(exportPath));
        var json = File.ReadAllText(exportPath);
        Assert.Contains("\"format\": \"bread-preset\"", json, StringComparison.Ordinal);
        Assert.Contains("\"schemaVersion\": 1", json, StringComparison.Ordinal);
        Assert.Contains("source", json, StringComparison.Ordinal);
        Assert.StartsWith("Exported preset 'source' to ", status.Last.Message, StringComparison.Ordinal);
        Assert.False(status.Last.IsError);

        var changed = 0;
        vm.PresetsChanged += (_, _) => changed++;
        var beforeCount = vm.PresetItems.Count;

        vm.ImportPresetJsonCommand.Execute(null);

        Assert.Equal(1, changed);
        Assert.Equal(beforeCount + 1, vm.PresetItems.Count);
        Assert.Equal("source copy", vm.SelectedPreset?.Name);
        Assert.False(vm.SelectedPresetItem?.IsProtected ?? true);
        Assert.True(vm.HasUnsavedChanges);
        var imported = host.PresetManager.FindPreset("source copy");
        Assert.NotNull(imported);
        Assert.Equal(InputKey.J, Assert.Single(imported.Buttons).Key);
        Assert.Equal((uint)XboxButton.Y, imported.Buttons[0].Button);
        Assert.StartsWith("Imported 1 preset(s) from ", status.Last.Message, StringComparison.Ordinal);
        Assert.Contains("(json).", status.Last.Message, StringComparison.Ordinal);
        Assert.False(status.Last.IsError);

        vm.ImportPresetJsonCommand.Execute(null);

        Assert.Equal(2, changed);
        Assert.Equal("source copy 2", vm.SelectedPreset?.Name);
        Assert.NotNull(host.PresetManager.FindPreset("source copy 2"));
        Assert.Equal(beforeCount + 2, vm.PresetItems.Count);
    }

    [Fact]
    public void JsonImport_RejectsMalformedContentAndInvalidPresetsWithoutAddingThem()
    {
        using var fixture = new HostFixture();
        using var host = fixture.CreateHost();
        var status = new StatusRecorder();
        var vm = CreateViewModel(host, status);
        var importPath = fixture.Temp.File("import.json");
        vm.ExchangePath = importPath;
        var initialCount = vm.PresetItems.Count;

        File.WriteAllText(importPath, "{ not valid json");
        vm.ImportPresetJsonCommand.Execute(null);

        Assert.True(status.Last.IsError);
        Assert.Contains("Importing preset failed", status.Last.Message, StringComparison.Ordinal);
        Assert.Equal(initialCount, vm.PresetItems.Count);

        File.WriteAllText(
            importPath,
            """
            {
              "format": "bread-preset",
              "schemaVersion": 1,
              "presets": [
                { "name": "broken", "chords": [ { "button": 4096, "keys": "" } ] }
              ]
            }
            """);
        vm.ImportPresetJsonCommand.Execute(null);

        Assert.True(status.Last.IsError);
        Assert.Contains("Import rejected", status.Last.Message, StringComparison.Ordinal);
        Assert.Contains("broken", status.Last.Message, StringComparison.Ordinal);
        Assert.Equal(initialCount, vm.PresetItems.Count);
        Assert.Null(host.PresetManager.FindPreset("broken"));

        File.WriteAllText(
            importPath,
            """
            {
              "format": "bread-preset",
              "schemaVersion": 1,
              "presets": [
                { "name": "good", "buttons": [ { "button": 4096, "key": 83 } ] },
                { "name": "broken", "chords": [ { "button": 4096, "keys": "" } ] }
              ]
            }
            """);
        vm.ImportPresetJsonCommand.Execute(null);

        Assert.Equal(initialCount + 1, vm.PresetItems.Count);
        Assert.Equal("good", vm.SelectedPreset?.Name);
        Assert.False(vm.SelectedPresetItem?.IsProtected ?? true);
        Assert.NotNull(host.PresetManager.FindPreset("good"));
        Assert.Null(host.PresetManager.FindPreset("broken"));
        Assert.True(status.Last.IsError);
        Assert.Contains("Imported 1 preset(s)", status.Last.Message, StringComparison.Ordinal);
        Assert.Contains("Skipped 1 invalid preset(s)", status.Last.Message, StringComparison.Ordinal);
    }
}
