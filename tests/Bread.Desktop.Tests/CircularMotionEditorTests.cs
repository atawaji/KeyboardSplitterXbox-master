namespace Bread.Desktop.Tests;

using Bread.Application;
using Bread.Application.Tests;
using Bread.Core.Analog;
using Bread.Core.Domain;
using Bread.Core.Input;
using Bread.Core.Preset;
using Bread.Desktop.ViewModels;

public class CircularMotionEditorTests
{
    [Fact]
    public void CircularEditor_DefaultsToOffAndWritesPerStickSettingsToSelectedPreset()
    {
        using var fixture = new HostFixture();
        using var host = fixture.CreateHost();
        var status = new StatusRecorder();
        var vm = new PresetsViewModel(host, status.Report);

        vm.NewPresetName = "circular-test";
        vm.AddPresetCommand.Execute(null);
        var preset = Assert.IsType<Preset>(vm.SelectedPreset);
        var left = vm.Circular.LeftStick;
        var right = vm.Circular.RightStick;

        Assert.Same(preset, vm.Circular.Preset);
        Assert.True(vm.Circular.IsEditable);
        Assert.True(left.IsEditable);
        Assert.True(right.IsEditable);
        Assert.False(left.Enabled);
        Assert.False(right.Enabled);
        Assert.Equal("Off", left.StateText);
        Assert.Equal(CircularDirection.ShortestPath, left.Direction);
        Assert.Equal(CircularDurationMode.HalfTurnDuration, left.DurationMode);
        Assert.Equal(StickCircularMotionSettings.DefaultHalfTurnDurationMs, left.HalfTurnDurationMs);
        Assert.Equal(CircularEasingKind.Linear, left.Easing);
        Assert.Equal(CircularInterruptionPolicy.Replace, left.InterruptionPolicy);
        Assert.Equal(InputKey.None, left.EnableKey);
        Assert.Equal(CircularEnableMode.Held, left.EnableKeyMode);
        Assert.False(left.IsAdvancedExpanded);
        Assert.Contains("Off", left.Summary);

        left.IsAdvancedExpanded = true;
        Assert.True(left.IsAdvancedExpanded);

        left.Enabled = true;
        Assert.Equal("On", left.StateText);
        Assert.True(preset.CircularMotion.LeftStick.Enabled);
        Assert.False(preset.CircularMotion.RightStick.Enabled);

        left.Direction = CircularDirection.Clockwise;
        left.DurationMode = CircularDurationMode.AngularSpeed;
        Assert.True(left.IsAngularSpeedMode);
        Assert.False(left.IsHalfTurnMode);
        left.AngularSpeedDegreesPerSecond = 720;
        left.Easing = CircularEasingKind.Custom;
        Assert.True(left.IsCustomEasing);
        left.CustomAcceleration = 0.2;
        left.CustomDeceleration = 0.4;
        left.InterruptionPolicy = CircularInterruptionPolicy.Queue;
        Assert.True(left.IsQueuePolicy);
        left.QueueCapacity = 6;
        left.EnableKey = InputKey.LeftAlt;
        Assert.True(left.HasEnableKey);
        left.EnableKeyMode = CircularEnableMode.Toggle;

        var model = preset.CircularMotion.LeftStick;
        Assert.Equal(CircularDirection.Clockwise, model.Direction);
        Assert.Equal(CircularDurationMode.AngularSpeed, model.DurationMode);
        Assert.Equal(720, model.AngularSpeedDegreesPerSecond);
        Assert.Equal(CircularEasingKind.Custom, model.Easing);
        Assert.Equal(0.2, model.CustomAcceleration);
        Assert.Equal(0.4, model.CustomDeceleration);
        Assert.Equal(CircularInterruptionPolicy.Queue, model.InterruptionPolicy);
        Assert.Equal(6, model.QueueCapacity);
        Assert.Equal(InputKey.LeftAlt, model.EnableKey);
        Assert.Equal(CircularEnableMode.Toggle, model.EnableKeyMode);
        Assert.Contains("clockwise", left.Summary);
        Assert.Contains("720", left.Summary);
        Assert.Contains("Left Alt", left.Summary);

        // Values are clamped/sanitized before reaching the model.
        left.QueueCapacity = 999;
        Assert.Equal(64, left.QueueCapacity);
        left.HalfTurnDurationMs = -10;
        Assert.Equal(1, left.HalfTurnDurationMs);
        left.CustomAcceleration = 5;
        Assert.Equal(1, left.CustomAcceleration);
        left.AngularSpeedDegreesPerSecond = double.NaN;
        Assert.Equal(StickCircularMotionSettings.DefaultAngularSpeedDegreesPerSecond, left.AngularSpeedDegreesPerSecond);

        // Each stick keeps its own settings.
        right.Enabled = true;
        right.HalfTurnDurationMs = 200;
        Assert.True(preset.CircularMotion.RightStick.Enabled);
        Assert.Equal(200, preset.CircularMotion.RightStick.HalfTurnDurationMs);
        Assert.Equal(CircularDirection.Clockwise, preset.CircularMotion.LeftStick.Direction);
        Assert.Equal("On", right.StateText);

        var item = vm.PresetItems.Single(entry => ReferenceEquals(entry.Model, preset));
        Assert.Contains("circular L+R", item.Summary);
        Assert.Contains("circular L+R", item.DetailSummary);
    }

    [Fact]
    public void CircularEditor_DefaultPresetIsEditable()
    {
        using var fixture = new HostFixture();
        using var host = fixture.CreateHost();
        var status = new StatusRecorder();
        var vm = new PresetsViewModel(host, status.Report);
        var preset = Assert.IsType<Preset>(vm.SelectedPreset);

        Assert.False(vm.SelectedPresetItem?.IsProtected ?? true);
        Assert.True(vm.Circular.IsEditable);
        Assert.True(vm.Circular.LeftStick.IsEditable);
        Assert.True(vm.Circular.RightStick.IsEditable);
        Assert.Contains("Editing preset 'default'", vm.Circular.EditNote);

        vm.Circular.LeftStick.Enabled = true;
        vm.Circular.LeftStick.Direction = CircularDirection.Clockwise;
        vm.Circular.RightStick.Easing = CircularEasingKind.EaseInOut;

        Assert.True(preset.CircularMotion.LeftStick.Enabled);
        Assert.Equal(CircularDirection.Clockwise, preset.CircularMotion.LeftStick.Direction);
        Assert.Equal(CircularEasingKind.EaseInOut, preset.CircularMotion.RightStick.Easing);

        vm.Circular.NewRotationKey = InputKey.Q;
        Assert.True(vm.Circular.AddFullRotationCommand.CanExecute(null));
        vm.Circular.AddFullRotationCommand.Execute(null);
        var rotation = Assert.Single(preset.FullRotations);
        Assert.Equal(InputKey.Q, rotation.Key);
        Assert.Single(vm.Circular.FullRotations);
        Assert.Equal(InputKey.Q, vm.Circular.NewRotationKey);
    }

    [Fact]
    public void SharedEditor_EditsSamePresetAcrossPresetsAndVisualMapperAndPersists()
    {
        using var fixture = new HostFixture();
        using var host = fixture.CreateHost();
        var status = new StatusRecorder();
        using var store = new InputStateStore();
        var registry = new VisualLayoutRegistry();
        var profile = new MappingProfile(
            "test-profile",
            "Test profile",
            AnsiKeyboardLayout.LayoutId,
            XboxControllerLayout.LayoutId);

        var editor = new PresetCircularMotionViewModel(host);
        var presets = new PresetsViewModel(host, status.Report, editor);
        presets.NewPresetName = "shared-circular";
        presets.AddPresetCommand.Execute(null);
        var custom = Assert.IsType<Preset>(presets.SelectedPreset);

        using var mapper = new VisualMapperViewModel(host, status.Report, store, registry, profile, editor);
        Assert.Same(editor, presets.Circular);
        Assert.Same(editor, mapper.Circular);
        Assert.Same(custom, mapper.SelectedCircularPreset);
        Assert.Contains(mapper.CircularPresets, preset => ReferenceEquals(preset, custom));
        Assert.Contains(mapper.CircularPresets, preset => preset.Name == "default");

        // Edit from Visual Mapper; the Presets tab sees the same canonical preset model.
        mapper.Circular.LeftStick.Enabled = true;
        mapper.Circular.LeftStick.HalfTurnDurationMs = 200;
        Assert.True(custom.CircularMotion.LeftStick.Enabled);
        Assert.Equal(200, custom.CircularMotion.LeftStick.HalfTurnDurationMs);
        Assert.True(presets.Circular.LeftStick.Enabled);
        Assert.Equal(200, presets.Circular.LeftStick.HalfTurnDurationMs);
        Assert.Contains("circular L", presets.SelectedPresetItem!.Summary);

        // Add a full-rotation binding from Presets; Visual Mapper sees the same binding.
        presets.Circular.NewRotationStick = AnalogStickId.Left;
        presets.Circular.NewRotationDirection = FullRotationDirection.CounterClockwise;
        presets.Circular.NewRotationKey = InputKey.Q;
        Assert.True(presets.Circular.AddFullRotationCommand.CanExecute(null));
        presets.Circular.AddFullRotationCommand.Execute(null);
        var rotation = Assert.Single(custom.FullRotations);
        Assert.Equal(AnalogStickId.Left, rotation.Stick);
        Assert.Equal(FullRotationDirection.CounterClockwise, rotation.Direction);
        Assert.Equal(InputKey.Q, rotation.Key);
        Assert.Single(mapper.Circular.FullRotations);

        // Edit the right stick from Presets; the shared editor reflects it live.
        presets.Circular.RightStick.Enabled = true;
        presets.Circular.RightStick.HalfTurnDurationMs = 75;
        Assert.True(mapper.Circular.RightStick.Enabled);
        Assert.Equal(75, mapper.Circular.RightStick.HalfTurnDurationMs);
        Assert.True(custom.CircularMotion.RightStick.Enabled);
        Assert.Equal(75, custom.CircularMotion.RightStick.HalfTurnDurationMs);

        // Save and reload through the real preset file.
        presets.SavePresetsCommand.Execute(null);
        Assert.True(File.Exists(presets.PresetsFilePath));
        presets.ReloadPresetsCommand.Execute(null);

        var reloaded = host.PresetManager.FindPreset("shared-circular");
        Assert.NotNull(reloaded);
        Assert.NotSame(custom, reloaded);
        Assert.True(reloaded.CircularMotion.LeftStick.Enabled);
        Assert.Equal(200, reloaded.CircularMotion.LeftStick.HalfTurnDurationMs);
        Assert.True(reloaded.CircularMotion.RightStick.Enabled);
        Assert.Equal(75, reloaded.CircularMotion.RightStick.HalfTurnDurationMs);
        var reloadedRotation = Assert.Single(reloaded.FullRotations);
        Assert.Equal(InputKey.Q, reloadedRotation.Key);
        Assert.Equal(FullRotationDirection.CounterClockwise, reloadedRotation.Direction);
        Assert.Same(reloaded, presets.Circular.Preset);
        Assert.Same(reloaded, mapper.SelectedCircularPreset);
        Assert.Same(reloaded, mapper.Circular.Preset);
        Assert.Single(mapper.Circular.FullRotations);
    }

    [Fact]
    public void VisualMapper_RefreshCircularPresetsKeepsSelectionAndFallsBackAfterDeletion()
    {
        using var fixture = new HostFixture();
        using var host = fixture.CreateHost();
        var status = new StatusRecorder();
        using var store = new InputStateStore();
        var registry = new VisualLayoutRegistry();
        var profile = new MappingProfile(
            "test-profile",
            "Test profile",
            AnsiKeyboardLayout.LayoutId,
            XboxControllerLayout.LayoutId);
        using var mapper = new VisualMapperViewModel(host, status.Report, store, registry, profile);

        var defaultPreset = Assert.Single(mapper.CircularPresets);
        Assert.Equal("default", defaultPreset.Name);
        Assert.Same(defaultPreset, mapper.SelectedCircularPreset);

        var custom = new Preset { Name = "mapper-circular" };
        host.PresetManager.AddPreset(custom);
        mapper.RefreshCircularPresets();
        Assert.Equal(2, mapper.CircularPresets.Count);
        Assert.Same(defaultPreset, mapper.SelectedCircularPreset);

        var changed = new List<string?>();
        mapper.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        mapper.SelectedCircularPreset = custom;
        Assert.Same(custom, mapper.Circular.Preset);
        Assert.Contains(nameof(VisualMapperViewModel.SelectedCircularPreset), changed);
        mapper.Circular.LeftStick.Enabled = true;
        Assert.True(custom.CircularMotion.LeftStick.Enabled);

        Assert.True(host.PresetManager.DeletePreset(custom));
        mapper.RefreshCircularPresets();
        Assert.Single(mapper.CircularPresets);
        Assert.Same(defaultPreset, mapper.SelectedCircularPreset);
        Assert.Same(defaultPreset, mapper.Circular.Preset);
        Assert.False(mapper.Circular.LeftStick.Enabled);
    }

    [Fact]
    public void FullRotationCommands_AddDeduplicateRemoveAndSwitchWithSelection()
    {
        using var fixture = new HostFixture();
        using var host = fixture.CreateHost();
        var status = new StatusRecorder();
        var vm = new PresetsViewModel(host, status.Report);
        vm.NewPresetName = "rotation-test";
        vm.AddPresetCommand.Execute(null);
        var preset = Assert.IsType<Preset>(vm.SelectedPreset);
        var circular = vm.Circular;

        Assert.False(circular.AddFullRotationCommand.CanExecute(null));
        circular.AddFullRotationCommand.Execute(null);
        Assert.Empty(preset.FullRotations);

        circular.NewRotationStick = AnalogStickId.Left;
        circular.NewRotationDirection = FullRotationDirection.Clockwise;
        circular.NewRotationKey = InputKey.Q;
        Assert.True(circular.CanAddFullRotation);
        Assert.True(circular.AddFullRotationCommand.CanExecute(null));
        Assert.Equal(InputKey.Q, circular.NewRotationKey);
        Assert.Equal(FullRotationDirection.Clockwise, circular.NewRotationDirection);
        circular.AddFullRotationCommand.Execute(null);

        var binding = Assert.Single(circular.FullRotations);
        var rotation = Assert.Single(preset.FullRotations);
        Assert.Equal("Left stick", binding.StickName);
        Assert.Equal("Clockwise", binding.DirectionName);
        Assert.Equal("Q", binding.KeyName);
        Assert.Contains("360\u00b0", binding.Description);
        Assert.Equal(InputKey.Q, rotation.Key);

        // Adding the same triple again does not duplicate it.
        circular.AddFullRotationCommand.Execute(null);
        Assert.Single(circular.FullRotations);
        Assert.Single(preset.FullRotations);

        // A different direction is a distinct binding.
        circular.NewRotationDirection = FullRotationDirection.CounterClockwise;
        circular.AddFullRotationCommand.Execute(null);
        Assert.Equal(2, circular.FullRotations.Count);
        Assert.Equal(2, preset.FullRotations.Count);

        Assert.True(circular.RemoveFullRotationCommand.CanExecute(binding));
        circular.RemoveFullRotationCommand.Execute(binding);
        Assert.Single(circular.FullRotations);
        Assert.Equal(FullRotationDirection.CounterClockwise, preset.FullRotations[0].Direction);

        // Switching to the editable default preset loads its own (empty) rotation list.
        vm.SelectedPresetItem = vm.PresetItems.Single(item => item.Model.Name == "default");
        Assert.True(circular.IsEditable);
        Assert.Empty(circular.FullRotations);
        Assert.True(circular.AddFullRotationCommand.CanExecute(null));

        // Clearing the selection disables editing.
        vm.SelectedPresetItem = null;
        Assert.False(circular.IsEditable);
        Assert.False(circular.AddFullRotationCommand.CanExecute(null));

        // Returning to the custom preset restores its bindings.
        vm.SelectedPresetItem = vm.PresetItems.Single(item => ReferenceEquals(item.Model, preset));
        Assert.True(circular.IsEditable);
        Assert.Single(circular.FullRotations);
        Assert.False(circular.LeftStick.IsAdvancedExpanded);
    }

    [Fact]
    public void SlotCard_ShowsCircularStateAndLiveStickPreview()
    {
        using var fixture = new HostFixture();
        ViewModelTestHelpers.AddDefaultDevices(fixture);
        using var host = fixture.CreateHost();
        var status = new StatusRecorder();
        using var vm = new SlotViewModel(host, host.EmulationManager.Slots[0], action => action(), status.Report);

        Assert.Equal("Circular motion: Off (instant)", vm.LeftCircularStateText);
        Assert.Equal("Circular motion: Off (instant)", vm.RightCircularStateText);
        Assert.Equal(41, vm.LeftStickMarkerX, 3);
        Assert.Equal(41, vm.LeftStickMarkerY, 3);
        Assert.Equal(41, vm.RightStickMarkerX, 3);
        Assert.Equal(41, vm.RightStickMarkerY, 3);

        var preset = new Preset { Name = "slot-circular" };
        preset.CircularMotion.LeftStick.Enabled = true;
        host.PresetManager.AddPreset(preset);
        host.SelectPresetForSlot(1, preset);
        host.StartEmulation();
        vm.RefreshFromHost();

        Assert.Equal("Circular motion: On (idle)", vm.LeftCircularStateText);
        Assert.Equal("Circular motion: Off (instant)", vm.RightCircularStateText);

        var slot = host.EmulationManager.Slots[0];
        Assert.True(host.IsEmulationStarted);
        Assert.Same(slot, host.EmulationManager.Slots.FirstOrDefault());
        Assert.True(host.SubmitPresetAxis(slot, (uint)XboxAxis.X, short.MaxValue, fixture.Time.Timestamp));
        var timer = Assert.Single(fixture.Time.ActiveTimers, candidate => candidate.Period == TimeSpan.FromMilliseconds(8));
        vm.RefreshLive();
        Assert.Contains("turning", vm.LeftCircularStateText);
        Assert.Equal(41, vm.LeftStickMarkerX, 3);

        fixture.Time.Advance(TimeSpan.FromMilliseconds(150));
        timer.Fire();
        vm.RefreshLive();
        Assert.Equal("Circular motion: On (idle)", vm.LeftCircularStateText);
        Assert.Equal(81, vm.LeftStickMarkerX, 3);
        Assert.Equal(41, vm.LeftStickMarkerY, 3);
        Assert.Equal("Circular motion: Off (instant)", vm.RightCircularStateText);

        Assert.True(host.SubmitPresetAxis(slot, (uint)XboxAxis.X, 0, fixture.Time.Timestamp));
        fixture.Time.Advance(TimeSpan.FromMilliseconds(150));
        timer.Fire();
        vm.RefreshLive();
        Assert.Equal(41, vm.LeftStickMarkerX, 3);
        Assert.Equal(41, vm.LeftStickMarkerY, 3);
        Assert.Equal("Circular motion: On (idle)", vm.LeftCircularStateText);
    }
}
