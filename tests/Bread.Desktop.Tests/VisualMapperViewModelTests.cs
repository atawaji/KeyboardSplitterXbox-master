namespace Bread.Desktop.Tests;

using Bread.Application;
using Bread.Application.Tests;
using Bread.Core.Domain;
using Bread.Core.Input;
using Bread.Desktop.ViewModels;

public class VisualMapperViewModelTests
{
    private sealed class TestContext : IDisposable
    {
        public TestContext()
        {
            Fixture = new HostFixture();
            Host = Fixture.CreateHost();
            Status = new StatusRecorder();
            Store = new InputStateStore();
            Registry = new VisualLayoutRegistry();
            Profile = new MappingProfile(
                "test-profile",
                "Test profile",
                AnsiKeyboardLayout.LayoutId,
                XboxControllerLayout.LayoutId);
            Vm = new VisualMapperViewModel(Host, Status.Report, Store, Registry, Profile);
        }

        public HostFixture Fixture { get; }

        public BreadHost Host { get; }

        public StatusRecorder Status { get; }

        public InputStateStore Store { get; }

        public VisualLayoutRegistry Registry { get; }

        public MappingProfile Profile { get; }

        public VisualMapperViewModel Vm { get; }

        public void Dispose()
        {
            Vm.Dispose();
            Store.Dispose();
            Host.Dispose();
            Fixture.Dispose();
        }
    }

    private static void CreateKeyboardToGamepadMapping(VisualMapperViewModel vm, InputKey key, string controlId)
    {
        vm.StartMapping(MappingDirection.KeyboardToGamepad);
        vm.SelectKey(key);
        vm.SelectControl(controlId);
    }

    private static uint Fnv1a(string text)
    {
        var hash = 2166136261u;
        foreach (var character in text)
        {
            hash ^= character;
            hash *= 16777619u;
        }

        return hash;
    }

    [Fact]
    public void Constructor_InitializesLayoutsAndStateCollections()
    {
        using var context = new TestContext();
        var vm = context.Vm;

        Assert.Equal(AnsiKeyboardLayout.LayoutId, vm.SelectedKeyboardLayout.LayoutId);
        Assert.Equal(AnsiKeyboardLayout.DisplayName, vm.SelectedKeyboardLayout.DisplayName);
        Assert.Equal(XboxControllerLayout.LayoutId, vm.SelectedControllerLayout.LayoutId);
        Assert.Equal(
            new[] { AnsiKeyboardLayout.LayoutId, IsoKeyboardLayout.LayoutId },
            vm.KeyboardLayouts.Select(layout => layout.LayoutId).OrderBy(id => id).ToArray());
        Assert.Equal(
            new[] { DualSenseControllerLayout.LayoutId, XboxControllerLayout.LayoutId },
            vm.ControllerLayouts.Select(layout => layout.LayoutId).OrderBy(id => id).ToArray());

        Assert.Equal(vm.SelectedKeyboardLayout.Keys.Count, vm.KeyStates.Count);
        Assert.Equal(vm.SelectedControllerLayout.Controls.Count, vm.ControlStates.Count);
        Assert.Equal(vm.KeyStates.Count, vm.KeyStates.Select(state => state.InputKey).Distinct().Count());
        Assert.Equal(vm.ControlStates.Count, vm.ControlStates.Select(state => state.ControlId).Distinct().Count());

        Assert.Null(vm.SelectedKey);
        Assert.Null(vm.SelectedControl);
        Assert.Equal("Ready.", vm.StatusMessage);
        Assert.StartsWith("Nothing selected", vm.SelectionSummary);
        Assert.Equal(MappingEditorMode.Idle, vm.EditorMode);
        Assert.Empty(vm.Mappings);
        Assert.All(vm.KeyStates, state =>
        {
            Assert.False(state.IsSelected);
            Assert.False(state.IsMapped);
            Assert.False(state.IsPressed);
            Assert.False(state.IsHovered);
        });
        Assert.All(vm.ControlStates, state =>
        {
            Assert.False(state.IsSelected);
            Assert.False(state.IsMapped);
            Assert.False(state.IsPressed);
            Assert.False(state.IsHovered);
        });
    }

    [Fact]
    public void SelectKeyAndControl_UpdateSelectionHighlightsAndSummary()
    {
        using var context = new TestContext();
        var vm = context.Vm;
        var keyState = vm.KeyStates.Single(state => state.InputKey == InputKey.S);
        var controlState = vm.ControlStates.Single(state => state.ControlId == "face_a");

        vm.SelectKey(InputKey.S);

        Assert.Same(keyState, vm.SelectedKey);
        Assert.Null(vm.SelectedControl);
        Assert.True(keyState.IsSelected);
        Assert.Equal("Selected: S", vm.StatusMessage);
        Assert.Equal("Keyboard key: S", vm.SelectionSummary);

        vm.SelectControl("face_a");

        Assert.Null(vm.SelectedKey);
        Assert.False(keyState.IsSelected);
        Assert.Same(controlState, vm.SelectedControl);
        Assert.True(controlState.IsSelected);
        Assert.Equal("Selected: A", vm.StatusMessage);
        Assert.Equal("Controller control: A", vm.SelectionSummary);

        vm.SelectControl("missing-control");
        Assert.Same(controlState, vm.SelectedControl);

        vm.SelectKey(unchecked((InputKey)999999));
        Assert.Same(controlState, vm.SelectedControl);
    }

    [Fact]
    public void KeyboardToGamepadFlow_EnforcesSidesAndCreatesMapping()
    {
        using var context = new TestContext();
        var vm = context.Vm;
        var sKey = vm.KeyStates.Single(state => state.InputKey == InputKey.S);
        var aControl = vm.ControlStates.Single(state => state.ControlId == "face_a");

        vm.StartMapping(MappingDirection.KeyboardToGamepad);

        Assert.Equal(MappingEditorMode.SelectingSource, vm.EditorMode);
        Assert.Equal("Select a keyboard key as source.", vm.StatusMessage);

        // A controller control cannot be the source of a keyboard-to-gamepad mapping.
        vm.SelectControl("face_a");
        Assert.Null(vm.SelectedControl);
        Assert.Null(vm.SelectedKey);
        Assert.False(aControl.IsSelected);
        Assert.Equal("Select a keyboard key as the source.", vm.StatusMessage);
        Assert.Equal(MappingEditorMode.SelectingSource, vm.EditorMode);

        vm.SelectKey(InputKey.S);

        Assert.Same(sKey, vm.SelectedKey);
        Assert.True(sKey.IsSelected);
        Assert.Equal(MappingEditorMode.SelectingTarget, vm.EditorMode);
        Assert.Equal("Source: S. Choose a controller control as target.", vm.StatusMessage);

        // Another keyboard key cannot be the target of a keyboard-to-gamepad mapping.
        vm.SelectKey(InputKey.A);
        Assert.Same(sKey, vm.SelectedKey);
        Assert.Equal("Choose a controller control as the target.", vm.StatusMessage);
        Assert.Empty(context.Profile.Mappings);

        vm.SelectControl("face_a");

        var mapping = Assert.Single(context.Profile.Mappings);
        Assert.Equal(MappingDirection.KeyboardToGamepad, mapping.Direction);
        Assert.Equal("Key.S", mapping.SourceInputId.SemanticId);
        Assert.Equal(InputKind.Key, mapping.SourceInputId.InputKind);
        Assert.Equal(TargetActionType.VirtualGamepadButton, mapping.TargetAction.Type);
        Assert.Equal(Fnv1a("face_a"), mapping.TargetAction.ControlId);
        Assert.Equal("A", mapping.TargetAction.Label);
        Assert.True(mapping.Enabled);
        Assert.Equal("Mapped: S → A", vm.StatusMessage);

        Assert.Equal(MappingEditorMode.Idle, vm.EditorMode);
        Assert.Null(vm.SelectedKey);
        Assert.Null(vm.SelectedControl);
        Assert.StartsWith("Nothing selected", vm.SelectionSummary);
        Assert.True(sKey.IsMapped);
        Assert.False(sKey.IsSelected);
        Assert.True(aControl.IsMapped);
        Assert.False(aControl.IsSelected);
    }

    [Fact]
    public void GamepadToKeyboardFlow_EnforcesSidesAndCreatesMapping()
    {
        using var context = new TestContext();
        var vm = context.Vm;
        var bControl = vm.ControlStates.Single(state => state.ControlId == "face_b");
        var kKey = vm.KeyStates.Single(state => state.InputKey == InputKey.K);

        vm.StartMapping(MappingDirection.GamepadToKeyboard);
        Assert.Equal("Select a controller control as source.", vm.StatusMessage);

        vm.SelectKey(InputKey.A);
        Assert.Null(vm.SelectedKey);
        Assert.Equal("Select a controller control as the source.", vm.StatusMessage);
        Assert.Equal(MappingEditorMode.SelectingSource, vm.EditorMode);

        vm.SelectControl("face_b");

        Assert.Same(bControl, vm.SelectedControl);
        Assert.True(bControl.IsSelected);
        Assert.Equal(MappingEditorMode.SelectingTarget, vm.EditorMode);
        Assert.Equal("Source: B. Choose a keyboard key as target.", vm.StatusMessage);

        vm.SelectControl("face_a");
        Assert.Same(bControl, vm.SelectedControl);
        Assert.Equal("Choose a keyboard key as the target.", vm.StatusMessage);
        Assert.Empty(context.Profile.Mappings);

        vm.SelectKey(InputKey.K);

        var mapping = Assert.Single(context.Profile.Mappings);
        Assert.Equal(MappingDirection.GamepadToKeyboard, mapping.Direction);
        Assert.Equal("Pad.FaceEast", mapping.SourceInputId.SemanticId);
        Assert.Equal(InputKind.Button, mapping.SourceInputId.InputKind);
        Assert.Equal(unchecked((int)Fnv1a("face_b")), mapping.SourceInputId.NativeCode);
        Assert.Equal(TargetActionType.KeyboardKey, mapping.TargetAction.Type);
        Assert.Equal((uint)InputKey.K, mapping.TargetAction.ControlId);
        Assert.Equal("K", mapping.TargetAction.Label);
        Assert.Equal("Mapped: B → K", vm.StatusMessage);

        Assert.Equal(MappingEditorMode.Idle, vm.EditorMode);
        Assert.Null(vm.SelectedKey);
        Assert.Null(vm.SelectedControl);
        Assert.True(bControl.IsMapped);
        Assert.True(kKey.IsMapped);
    }

    [Fact]
    public void MappedHighlights_SurviveLayoutSwitchesAndFollowSemanticIds()
    {
        using var context = new TestContext();
        var vm = context.Vm;
        CreateKeyboardToGamepadMapping(vm, InputKey.S, "face_a");
        Assert.Single(context.Profile.Mappings);

        var dualSenseLayout = vm.ControllerLayouts.Single(layout => layout.LayoutId == DualSenseControllerLayout.LayoutId);
        vm.SelectedControllerLayout = dualSenseLayout;

        Assert.Equal(DualSenseControllerLayout.LayoutId, vm.SelectedControllerLayout.LayoutId);
        Assert.Equal("Controller layout: DualSense Controller", vm.StatusMessage);
        Assert.Equal(dualSenseLayout.Controls.Count, vm.ControlStates.Count);

        var mappedControl = Assert.Single(vm.ControlStates, state => state.IsMapped);
        Assert.Equal("face_cross", mappedControl.ControlId);
        Assert.Equal("Pad.FaceSouth", mappedControl.SemanticId);

        var isoLayout = vm.KeyboardLayouts.Single(layout => layout.LayoutId == IsoKeyboardLayout.LayoutId);
        vm.SelectedKeyboardLayout = isoLayout;

        Assert.Equal(IsoKeyboardLayout.LayoutId, vm.SelectedKeyboardLayout.LayoutId);
        Assert.Equal("Keyboard layout: ISO / EU 105-key", vm.StatusMessage);
        var mappedKey = Assert.Single(vm.KeyStates, state => state.IsMapped);
        Assert.Equal(InputKey.S, mappedKey.InputKey);

        vm.SelectControl("face_cross");
        Assert.True(mappedControl.IsSelected);
        Assert.True(mappedControl.IsMapped);
        Assert.Equal("Controller control: ×", vm.SelectionSummary);

        vm.SelectKey(InputKey.S);
        Assert.True(mappedKey.IsSelected);
        Assert.True(mappedKey.IsMapped);
        Assert.Equal("Keyboard key: S", vm.SelectionSummary);
    }

    [Fact]
    public void ClearSelection_OnlyWorksInIdleMode()
    {
        using var context = new TestContext();
        var vm = context.Vm;

        vm.SelectKey(InputKey.A);
        vm.ClearSelection();

        Assert.Null(vm.SelectedKey);
        Assert.Null(vm.SelectedControl);
        Assert.StartsWith("Nothing selected", vm.SelectionSummary);
        Assert.Equal("Selection cleared.", vm.StatusMessage);
        Assert.DoesNotContain(vm.KeyStates, state => state.IsSelected);

        // Clearing again is a no-op and keeps the status message.
        vm.ClearSelection();
        Assert.Equal("Selection cleared.", vm.StatusMessage);

        vm.StartMapping(MappingDirection.KeyboardToGamepad);
        vm.SelectKey(InputKey.A);
        Assert.Equal(MappingEditorMode.SelectingTarget, vm.EditorMode);

        vm.ClearSelection();

        Assert.NotNull(vm.SelectedKey);
        Assert.Equal(InputKey.A, vm.SelectedKey!.InputKey);
        Assert.Equal(MappingEditorMode.SelectingTarget, vm.EditorMode);

        vm.CancelCommand.Execute(null);

        Assert.Null(vm.SelectedKey);
        Assert.Null(vm.SelectedControl);
        Assert.Equal(MappingEditorMode.Idle, vm.EditorMode);
        Assert.Equal("Mapping cancelled.", vm.StatusMessage);
    }

    [Fact]
    public void MappingReplacementAndCancel_KeepStateConsistent()
    {
        using var context = new TestContext();
        var vm = context.Vm;

        CreateKeyboardToGamepadMapping(vm, InputKey.S, "face_a");
        var first = Assert.Single(context.Profile.Mappings);

        // Mapping the same source again replaces the existing mapping instead of duplicating it.
        CreateKeyboardToGamepadMapping(vm, InputKey.S, "face_b");
        var second = Assert.Single(context.Profile.Mappings);
        Assert.Equal(first.MappingId, second.MappingId);
        Assert.Equal(Fnv1a("face_b"), second.TargetAction.ControlId);
        Assert.Equal("B", second.TargetAction.Label);

        var sKey = vm.KeyStates.Single(state => state.InputKey == InputKey.S);
        Assert.True(sKey.IsMapped);
        Assert.Equal("face_b", Assert.Single(vm.ControlStates, state => state.IsMapped).ControlId);

        vm.StartMapping(MappingDirection.GamepadToKeyboard);
        vm.SelectControl("face_b");
        vm.CancelCommand.Execute(null);

        Assert.Equal(MappingEditorMode.Idle, vm.EditorMode);
        Assert.All(vm.KeyStates, state => Assert.False(state.IsSelected));
        Assert.All(vm.ControlStates, state => Assert.False(state.IsSelected));
        Assert.True(sKey.IsMapped);
        Assert.True(vm.ControlStates.Single(state => state.ControlId == "face_b").IsMapped);
    }

    [Fact]
    public void LiveSnapshots_HighlightKeyboardAndControllerControlsBySemanticId()
    {
        using var context = new TestContext();
        var vm = context.Vm;
        var store = context.Store;
        var sKey = vm.KeyStates.Single(state => state.InputKey == InputKey.S);
        var scrollKey = vm.KeyStates.Single(state => state.InputKey == InputKey.ScrollLock);
        var faceSouth = vm.ControlStates.Single(state => state.ControlId == "face_a");
        var leftTrigger = vm.ControlStates.Single(state => state.ControlId == "left_trigger");
        var leftStick = vm.ControlStates.Single(state => state.ControlId == "left_stick");

        store.UpdateKeyboard(new PhysicalInputId("keyboard", InputKind.Key, (int)InputKey.S, "Key.S"), true);
        Assert.True(sKey.IsPressed);

        // ScrollLock's visual scan code differs from its InputKey value; the semantic id
        // still links hardware (which stores the logical key) to the visual key.
        store.UpdateKeyboard(
            new PhysicalInputId("keyboard", InputKind.Key, (int)InputKey.ScrollLock, "Key.ScrollLock"),
            true);
        Assert.True(scrollKey.IsPressed);

        store.ApplyGamepadSnapshot(
            "controller",
            new[]
            {
                new GamepadInputReading(
                    new PhysicalInputId("controller", InputKind.Button, 101, "Pad.FaceSouth"),
                    true,
                    0),
                new GamepadInputReading(
                    new PhysicalInputId("controller", InputKind.Trigger, 102, "Pad.LeftTrigger"),
                    true,
                    0.4),
                new GamepadInputReading(
                    new PhysicalInputId("controller", InputKind.Axis, 103, "Pad.LeftStick"),
                    true,
                    0.8),
            });

        Assert.True(faceSouth.IsPressed);
        Assert.Equal(0, faceSouth.AnalogValue);
        Assert.True(leftTrigger.IsPressed);
        Assert.Equal(0.4, leftTrigger.AnalogValue, 3);
        Assert.True(leftStick.IsPressed);
        Assert.Equal(0.8, leftStick.AnalogValue, 3);

        // The same semantic readings light up the matching DualSense controls.
        var dualSenseLayout = vm.ControllerLayouts.Single(layout => layout.LayoutId == DualSenseControllerLayout.LayoutId);
        vm.SelectedControllerLayout = dualSenseLayout;
        store.ApplyGamepadSnapshot(
            "controller",
            new[]
            {
                new GamepadInputReading(
                    new PhysicalInputId("controller", InputKind.Button, 101, "Pad.FaceSouth"),
                    true,
                    0),
                new GamepadInputReading(
                    new PhysicalInputId("controller", InputKind.Trigger, 102, "Pad.LeftTrigger"),
                    true,
                    0.4),
                new GamepadInputReading(
                    new PhysicalInputId("controller", InputKind.Axis, 103, "Pad.LeftStick"),
                    true,
                    0.8),
            });

        var cross = vm.ControlStates.Single(state => state.ControlId == "face_cross");
        Assert.True(cross.IsPressed);
        Assert.Equal("Pad.FaceSouth", cross.SemanticId);
        Assert.True(vm.ControlStates.Single(state => state.ControlId == "left_trigger").IsPressed);
        Assert.True(vm.ControlStates.Single(state => state.ControlId == "left_stick").IsPressed);
        Assert.Equal(0.4, vm.ControlStates.Single(state => state.ControlId == "left_trigger").AnalogValue, 3);
        Assert.False(vm.ControlStates.Single(state => state.ControlId == "face_circle").IsPressed);

        // Releasing inputs clears the highlight in both directions.
        store.ClearDevice("keyboard");
        store.ClearDevice("controller");
        Assert.False(sKey.IsPressed);
        Assert.False(scrollKey.IsPressed);
        Assert.All(vm.ControlStates, state => Assert.False(state.IsPressed));
        Assert.All(vm.KeyStates, state => Assert.False(state.IsPressed));
    }

    [Fact]
    public void LiveSnapshots_StickVectorUsesAxisReadingsAndClearsOnFallback()
    {
        using var context = new TestContext();
        var vm = context.Vm;
        var store = context.Store;
        var leftStick = vm.ControlStates.Single(state => state.ControlId == "left_stick");
        var rightStick = vm.ControlStates.Single(state => state.ControlId == "right_stick");

        store.ApplyGamepadSnapshot(
            "controller",
            new[]
            {
                new GamepadInputReading(
                    new PhysicalInputId("controller", InputKind.Axis, 103, "Pad.LeftStick"),
                    true,
                    0.5),
                new GamepadInputReading(
                    new PhysicalInputId("controller", InputKind.Axis, 104, "Pad.LeftStickX"),
                    false,
                    0.6),
                new GamepadInputReading(
                    new PhysicalInputId("controller", InputKind.Axis, 105, "Pad.LeftStickY"),
                    false,
                    -0.8),
            });

        Assert.Equal(0.5, leftStick.AnalogValue, 3);
        Assert.Equal(0.6, leftStick.AnalogX, 3);
        Assert.Equal(-0.8, leftStick.AnalogY, 3);
        Assert.Equal(0.0, rightStick.AnalogX, 3);
        Assert.Equal(0.0, rightStick.AnalogY, 3);

        // Clearing the snapshot resets the stick vector.
        store.ClearDevice("controller");
        Assert.Equal(0.0, leftStick.AnalogX, 3);
        Assert.Equal(0.0, leftStick.AnalogY, 3);
    }

    [Fact]
    public void SaveProfile_PersistsMappingsAndLayoutsThroughHost()
    {
        using var context = new TestContext();
        var vm = context.Vm;
        var dualSense = vm.ControllerLayouts.Single(layout => layout.LayoutId == DualSenseControllerLayout.LayoutId);
        var iso = vm.KeyboardLayouts.Single(layout => layout.LayoutId == IsoKeyboardLayout.LayoutId);
        vm.SelectedControllerLayout = dualSense;
        vm.SelectedKeyboardLayout = iso;

        vm.StartMapping(MappingDirection.KeyboardToGamepad);
        vm.SelectKey(InputKey.S);
        vm.SelectControl("face_cross");
        Assert.Single(context.Profile.Mappings);
        Assert.Equal("1 mapping", vm.MappingSummary);

        vm.SaveProfileCommand.Execute(null);

        Assert.Equal("Profile 'Test profile' saved.", vm.StatusMessage);
        Assert.Equal(("Mapping profile 'Test profile' saved.", false), context.Status.Last);
        Assert.True(File.Exists(context.Fixture.Options.MappingProfilesFilePath));
        Assert.Contains(context.Host.MappingProfiles, profile => profile.ProfileId == "test-profile");

        var loaded = Assert.Single(
            new MappingProfileStore(context.Fixture.Options.MappingProfilesFilePath).Load(),
            profile => profile.ProfileId == "test-profile");
        Assert.Equal(IsoKeyboardLayout.LayoutId, loaded.KeyboardLayoutId);
        Assert.Equal(DualSenseControllerLayout.LayoutId, loaded.ControllerVisualLayoutId);
        var mapping = Assert.Single(loaded.Mappings);
        Assert.Equal("Key.S", mapping.SourceInputId.SemanticId);
        Assert.Equal(DualSenseControllerLayout.LayoutId, context.Profile.ControllerVisualLayoutId);
        Assert.Equal("Pad.FaceSouth", mapping.TargetAction.SemanticId);
        Assert.Equal("×", mapping.TargetAction.Label);
    }

    [Fact]
    public void ClearMappingCommands_RemoveSelectedOrAllMappings()
    {
        using var context = new TestContext();
        var vm = context.Vm;
        CreateKeyboardToGamepadMapping(vm, InputKey.S, "face_a");
        CreateKeyboardToGamepadMapping(vm, InputKey.D, "face_b");
        Assert.Equal(2, context.Profile.Mappings.Count);
        Assert.Equal("2 mappings", vm.MappingSummary);
        Assert.True(vm.ClearAllMappingsCommand.CanExecute(null));

        // Select the controller target of the S→A mapping and clear just that mapping.
        vm.SelectControl("face_a");
        Assert.True(vm.ClearSelectedMappingCommand.CanExecute(null));
        vm.ClearSelectedMappingCommand.Execute(null);

        var remaining = Assert.Single(context.Profile.Mappings);
        Assert.Equal(InputKey.D, (InputKey)(int)remaining.SourceInputId.NativeCode == InputKey.D
            ? InputKey.D
            : (InputKey)remaining.SourceInputId.NativeCode);
        Assert.Equal("Cleared mapping for A.", vm.StatusMessage);
        Assert.False(vm.ControlStates.Single(state => state.ControlId == "face_a").IsMapped);
        Assert.False(vm.KeyStates.Single(state => state.InputKey == InputKey.S).IsMapped);
        Assert.True(vm.KeyStates.Single(state => state.InputKey == InputKey.D).IsMapped);

        // Selecting the keyboard key source of the remaining mapping clears it as well.
        vm.SelectKey(InputKey.D);
        vm.ClearSelectedMappingCommand.Execute(null);
        Assert.Empty(context.Profile.Mappings);
        Assert.Equal("0 mappings", vm.MappingSummary);
        Assert.False(vm.ClearAllMappingsCommand.CanExecute(null));

        CreateKeyboardToGamepadMapping(vm, InputKey.S, "face_a");
        Assert.Equal("1 mapping", vm.MappingSummary);
        vm.ClearAllMappingsCommand.Execute(null);
        Assert.Empty(context.Profile.Mappings);
        Assert.Equal("All mappings cleared.", vm.StatusMessage);
        Assert.All(vm.ControlStates, state => Assert.False(state.IsMapped));
        Assert.All(vm.KeyStates, state => Assert.False(state.IsMapped));
    }

    [Fact]
    public void StickTargets_UseSelectedAxisAndProduceAxisTargetSemantics()
    {
        using var context = new TestContext();
        var vm = context.Vm;
        var leftStick = vm.ControlStates.Single(state => state.ControlId == "left_stick");
        var rightStick = vm.ControlStates.Single(state => state.ControlId == "right_stick");

        Assert.Equal(StickAxisTarget.X, vm.SelectedStickAxis);
        Assert.Equal(0, vm.SelectedStickAxisIndex);

        vm.SelectControl("left_stick");
        Assert.Equal("Controller control: Left Stick (X axis)", vm.SelectionSummary);

        CreateKeyboardToGamepadMapping(vm, InputKey.S, "left_stick");
        var xMapping = Assert.Single(context.Profile.Mappings);
        Assert.Equal(TargetActionType.VirtualGamepadAxis, xMapping.TargetAction.Type);
        Assert.Equal("Pad.LeftStickX", xMapping.TargetAction.SemanticId);
        Assert.Equal("Left Stick X", xMapping.TargetAction.Label);
        Assert.Equal(Fnv1a("left_stick_x"), xMapping.TargetAction.ControlId);
        Assert.True(leftStick.IsMapped);

        vm.SelectedStickAxisIndex = 1;
        Assert.Equal(StickAxisTarget.Y, vm.SelectedStickAxis);
        Assert.Equal("Stick target axis: Y", vm.StatusMessage);
        vm.SelectControl("right_stick");
        Assert.Equal("Controller control: Right Stick (Y axis)", vm.SelectionSummary);

        CreateKeyboardToGamepadMapping(vm, InputKey.D, "right_stick");
        var yMapping = context.Profile.Mappings.Single(mapping => mapping.SourceInputId.SemanticId == "Key.D");
        Assert.Equal(TargetActionType.VirtualGamepadAxis, yMapping.TargetAction.Type);
        Assert.Equal("Pad.RightStickY", yMapping.TargetAction.SemanticId);
        Assert.Equal("Right Stick Y", yMapping.TargetAction.Label);
        Assert.Equal(Fnv1a("right_stick_y"), yMapping.TargetAction.ControlId);
        Assert.True(rightStick.IsMapped);
    }

    [Fact]
    public void StickMappingHighlights_SharedByAxesAndClearUsesSelectedAxis()
    {
        using var context = new TestContext();
        var vm = context.Vm;
        var leftStick = vm.ControlStates.Single(state => state.ControlId == "left_stick");

        vm.SelectedStickAxis = StickAxisTarget.X;
        CreateKeyboardToGamepadMapping(vm, InputKey.W, "left_stick");
        vm.SelectedStickAxis = StickAxisTarget.Y;
        CreateKeyboardToGamepadMapping(vm, InputKey.S, "left_stick");

        Assert.Equal(2, context.Profile.Mappings.Count);
        Assert.True(leftStick.IsMapped);
        Assert.False(leftStick.IsSelected);

        // Selecting the stick highlights it regardless of the active axis.
        vm.SelectControl("left_stick");
        Assert.True(leftStick.IsSelected);
        Assert.Equal("Controller control: Left Stick (Y axis)", vm.SelectionSummary);

        // Clearing while Y is selected removes the Y mapping and keeps the X mapping.
        vm.ClearSelectedMappingCommand.Execute(null);
        var remaining = Assert.Single(context.Profile.Mappings);
        Assert.Equal("Pad.LeftStickX", remaining.TargetAction.SemanticId);
        Assert.True(leftStick.IsMapped);

        vm.SelectedStickAxis = StickAxisTarget.X;
        vm.SelectControl("left_stick");
        vm.ClearSelectedMappingCommand.Execute(null);
        Assert.Empty(context.Profile.Mappings);
        Assert.False(leftStick.IsMapped);
    }
}
