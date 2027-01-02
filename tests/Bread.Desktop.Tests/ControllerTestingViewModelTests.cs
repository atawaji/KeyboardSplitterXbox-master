namespace Bread.Desktop.Tests;

using Bread.Application;
using Bread.Application.Logging;
using Bread.Application.Tests;
using Bread.Core.Domain;
using Bread.Core.Emulation;
using Bread.Core.Input;
using Bread.Core.Testing;
using Bread.Desktop.ViewModels;

public class ControllerTestingViewModelTests
{
    private static BreadHostOptions TwoSlotOptions(HostFixture fixture) => new()
    {
        PresetsFilePath = fixture.Options.PresetsFilePath,
        GameProfilesFilePath = fixture.Options.GameProfilesFilePath,
        MappingProfilesFilePath = fixture.Options.MappingProfilesFilePath,
        TrajectoriesFilePath = fixture.Options.TrajectoriesFilePath,
        MacrosFilePath = fixture.Options.MacrosFilePath,
        GameProfilePollInterval = fixture.Options.GameProfilePollInterval,
        InitialSlotCount = 2,
        EmulationManagerOptions = new EmulationManagerOptions
        {
            SuggestInputDevicesForNewSlots = true,
            MinimumStartStopInterval = TimeSpan.Zero,
        },
    };

    private static ControllerTestFrame Frame(
        uint slot,
        long sequence,
        long timestamp,
        string name = "Test Pad",
        string identity = "Test Profile (test)",
        string layoutId = XboxControllerLayout.LayoutId,
        string layoutName = XboxControllerLayout.DisplayName,
        bool started = true,
        bool connected = true,
        bool simulated = false,
        ControllerPhysicalState? physical = null,
        ControllerVirtualState? virtualState = null,
        IReadOnlyList<ControllerInputAttribution>? attribution = null) =>
        new(
            slot,
            sequence,
            timestamp,
            name,
            identity,
            layoutId,
            layoutName,
            started,
            connected,
            simulated,
            physical ?? ControllerPhysicalState.Empty,
            virtualState ?? ControllerVirtualState.Neutral,
            attribution ?? Array.Empty<ControllerInputAttribution>());

    private static ControllerVirtualState SchemaState() => new(
        (uint)(XboxButton.A | XboxButton.LeftBumper),
        (int)XboxDpadDirection.Up,
        LeftTrigger: 204,
        RightTrigger: 0,
        LeftStickX: 16384,
        LeftStickY: -8192,
        RightStickX: 0,
        RightStickY: 0);

    private static VisualControlState Control(ControllerTestingViewModel vm, string controlId) =>
        vm.ControlStates.Single(state => state.ControlId == controlId);

    [Fact]
    public void RefreshNow_PublishedFrame_PopulatesReadoutsRowsAttributionAndHighlights()
    {
        using var fixture = new HostFixture();
        using var host = fixture.CreateHost();
        var status = new StatusRecorder();
        using var vm = new ControllerTestingViewModel(host, status.Report, nowTicks: () => fixture.Time.Timestamp);

        Assert.Equal(new uint[] { 1 }, vm.SlotNumbers.ToArray());
        Assert.Equal(1u, vm.SelectedSlotNumber);
        Assert.False(vm.IsSimulated);
        Assert.Equal("LIVE", vm.ModeBadgeText);
        Assert.Equal(XboxControllerLayout.LayoutId, vm.SelectedControllerLayout?.LayoutId);

        fixture.Time.Advance(TimeSpan.FromSeconds(2));
        vm.RefreshNow();
        Assert.Equal("0.0 Hz", vm.UpdateRateText);
        Assert.Equal("Emulation stopped — virtual controller disconnected.", vm.ConnectionStatusText);

        var physical = new ControllerPhysicalState(
            "phys-1",
            new[]
            {
                new PhysicalInputReading("Key.A @ kbd:test", "kbd:test", "Key.A", true, 0, false),
                new PhysicalInputReading("Pad.LeftStick @ pad:0", "pad:0", "Pad.LeftStick", true, 0.5, true),
            });
        var virtualState = SchemaState();
        var attribution = new[]
        {
            new ControllerInputAttribution(
                "Pad.FaceSouth",
                "A",
                "Visual mapping",
                "test",
                "kbd:test",
                "Key.A @ kbd:test",
                "A"),
        };
        host.ControllerTesting.Publish(Frame(
            1,
            1,
            fixture.Time.Timestamp,
            name: "Test Pad",
            identity: "Test Profile (test)",
            physical: physical,
            virtualState: virtualState,
            attribution: attribution));

        vm.RefreshNow();

        Assert.Equal("Test Pad", vm.ControllerName);
        Assert.Equal("Test Profile (test)", vm.ControllerIdentity);
        Assert.Equal(XboxControllerLayout.DisplayName, vm.LayoutName);
        Assert.Equal("Emulation running — virtual controller connected.", vm.ConnectionStatusText);
        Assert.Equal("1.0 Hz", vm.UpdateRateText);
        Assert.Equal(
            $"Buttons 0x{(uint)(XboxButton.A | XboxButton.LeftBumper):X8} · D-pad 0x{(int)XboxDpadDirection.Up:X8}",
            vm.VirtualMaskSummary);
        Assert.True(vm.HasPhysicalInputs);
        Assert.True(vm.HasComparisonRows);
        Assert.True(vm.HasAttributionRows);

        Assert.Equal(6, vm.AxisRows.Count);
        Assert.Contains(vm.AxisRows, row => row == new ControllerTestAxisRow("Left Stick X", "16384", "0.500"));
        Assert.Contains(vm.AxisRows, row => row == new ControllerTestAxisRow("Left Stick Y", "-8192", "-0.250"));
        Assert.Contains(vm.AxisRows, row => row == new ControllerTestAxisRow("Left Trigger", "204/255", "0.800"));
        Assert.Contains(vm.AxisRows, row => row == new ControllerTestAxisRow("Right Trigger", "0/255", "0.000"));

        Assert.Contains(vm.VirtualOutputRows, row => row == new ControllerTestVirtualOutputRow("Buttons", "A, LB"));
        Assert.Contains(vm.VirtualOutputRows, row => row == new ControllerTestVirtualOutputRow("D-pad", "Up"));
        Assert.Contains(vm.VirtualOutputRows, row => row == new ControllerTestVirtualOutputRow("Left trigger", "204/255 (0.800)"));
        Assert.Contains(vm.VirtualOutputRows, row => row == new ControllerTestVirtualOutputRow("Right trigger", "0/255 (0.000)"));
        Assert.Contains(vm.VirtualOutputRows, row => row == new ControllerTestVirtualOutputRow("Left stick", "X=16384 (0.500), Y=-8192 (-0.250)"));

        Assert.Equal(2, vm.PhysicalInputRows.Count);
        var keyRow = vm.PhysicalInputRows.Single(row => row.InputId == "Key.A @ kbd:test");
        Assert.Equal("A", keyRow.Label);
        Assert.Equal("kbd:test", keyRow.Device);
        Assert.Equal("Pressed", keyRow.Value);
        var analogRow = vm.PhysicalInputRows.Single(row => row.InputId == "Pad.LeftStick @ pad:0");
        Assert.Equal("Left Stick", analogRow.Label);
        Assert.Equal("0.500", analogRow.Value);

        var attributionRow = Assert.Single(vm.AttributionRows);
        Assert.Equal("A", attributionRow.VirtualControl);
        Assert.Equal("A", attributionRow.PhysicalInput);
        Assert.Equal("Key.A @ kbd:test", attributionRow.PhysicalInputId);
        Assert.Equal("Visual mapping", attributionRow.Source);
        Assert.Equal("test", attributionRow.SourceId);
        Assert.Equal("kbd:test", attributionRow.DeviceKey);

        Assert.Equal(6, vm.ComparisonRows.Count);
        var southRow = vm.ComparisonRows.Single(row => row.ControlId == "Pad.FaceSouth");
        Assert.Equal("A", southRow.Label);
        Assert.Equal("Pressed", southRow.VirtualValue);
        Assert.Equal("A [Visual mapping: test]", southRow.PhysicalInputs);
        Assert.True(southRow.HasPhysicalAttribution);
        var triggerRow = vm.ComparisonRows.Single(row => row.ControlId == "Pad.LeftTrigger");
        Assert.Equal("204/255 (80%)", triggerRow.VirtualValue);
        Assert.Equal("(unattributed)", triggerRow.PhysicalInputs);
        Assert.False(triggerRow.HasPhysicalAttribution);

        Assert.True(Control(vm, "face_a").IsPressed);
        Assert.Equal(0, Control(vm, "face_a").AnalogValue);
        Assert.True(Control(vm, "left_bumper").IsPressed);
        Assert.False(Control(vm, "right_bumper").IsPressed);
        Assert.True(Control(vm, "dpad_up").IsPressed);
        Assert.False(Control(vm, "face_b").IsPressed);
        Assert.False(Control(vm, "view").IsPressed);
        Assert.True(Control(vm, "left_trigger").IsPressed);
        Assert.Equal(204 / 255.0, Control(vm, "left_trigger").AnalogValue, 6);
        Assert.False(Control(vm, "right_trigger").IsPressed);
        Assert.Equal(0, Control(vm, "right_trigger").AnalogValue);
        Assert.True(Control(vm, "left_stick").IsPressed);
        var normalizedX = ControllerVirtualState.NormalizeAxis(16384);
        var normalizedY = ControllerVirtualState.NormalizeAxis(-8192);
        var expectedMagnitude = Math.Sqrt((normalizedX * normalizedX) + (normalizedY * normalizedY));
        Assert.Equal(expectedMagnitude, Control(vm, "left_stick").AnalogValue, 6);
        Assert.False(Control(vm, "right_stick").IsPressed);
        Assert.Equal(0, Control(vm, "right_stick").AnalogValue);

        vm.SelectControl("left_trigger");
        Assert.True(vm.HasSelectedControl);
        Assert.Equal("LT (Pad.LeftTrigger)", vm.SelectedControlTitle);
        Assert.Equal("204/255 (0.800)", vm.SelectedControlStateText);
        Assert.Equal("(no active physical input attributed)", vm.SelectedControlAttributionText);
        Assert.True(Control(vm, "left_trigger").IsSelected);

        vm.SelectControl("face_a");
        Assert.True(Control(vm, "face_a").IsSelected);
        Assert.False(Control(vm, "left_trigger").IsSelected);
        Assert.Equal("A (Pad.FaceSouth)", vm.SelectedControlTitle);
        Assert.Equal("Pressed", vm.SelectedControlStateText);
        Assert.Equal("A [Visual mapping: test]", vm.SelectedControlAttributionText);

        vm.SelectControl("missing_control");
        Assert.Equal("face_a", vm.SelectedControl?.ControlId);

        vm.ClearSelection();
        Assert.False(vm.HasSelectedControl);
        Assert.Null(vm.SelectedControl);
        Assert.Equal("No control selected", vm.SelectedControlTitle);
        Assert.False(Control(vm, "face_a").IsSelected);

        host.ControllerTesting.Publish(Frame(1, 2, fixture.Time.Timestamp, started: true, connected: false));
        vm.RefreshNow();
        Assert.Equal("Emulation running — virtual controller not connected.", vm.ConnectionStatusText);
        Assert.False(Control(vm, "face_a").IsPressed);
        Assert.Equal("No control selected", vm.SelectedControlTitle);

        host.ControllerTesting.Publish(Frame(1, 3, fixture.Time.Timestamp, started: false, connected: false));
        vm.RefreshNow();
        Assert.Equal("Emulation stopped — virtual controller disconnected.", vm.ConnectionStatusText);
        Assert.False(Control(vm, "face_a").IsPressed);
    }

    [Fact]
    public void LayoutFollowsSelectedSlot_DualSenseSemanticsAndSelectionSurviveSwitch()
    {
        using var fixture = new HostFixture();
        using var host = fixture.CreateHost(TwoSlotOptions(fixture));
        var status = new StatusRecorder();
        using var vm = new ControllerTestingViewModel(host, status.Report, nowTicks: () => fixture.Time.Timestamp);

        Assert.Equal(new uint[] { 1, 2 }, vm.SlotNumbers.ToArray());
        Assert.Equal(1u, vm.SelectedSlotNumber);

        host.ControllerTesting.Publish(Frame(
            1,
            1,
            fixture.Time.Timestamp,
            name: "Player One Pad",
            identity: "One (one)",
            virtualState: new ControllerVirtualState(
                (uint)XboxButton.B, 0, 0, 0, 0, 0, 0, 0)));
        host.ControllerTesting.Publish(Frame(
            2,
            1,
            fixture.Time.Timestamp,
            name: "Player Two Pad",
            identity: "Two (two)",
            layoutId: DualSenseControllerLayout.LayoutId,
            layoutName: DualSenseControllerLayout.DisplayName,
            virtualState: new ControllerVirtualState(
                (uint)XboxButton.A, 0, 0, 0, 0, 0, 0, 0)));
        vm.RefreshNow();

        Assert.Equal("Player One Pad", vm.ControllerName);
        Assert.Equal("One (one)", vm.ControllerIdentity);
        Assert.Equal(XboxControllerLayout.LayoutId, vm.SelectedControllerLayout?.LayoutId);
        Assert.Equal(XboxControllerLayout.DisplayName, vm.LayoutName);
        Assert.True(Control(vm, "face_b").IsPressed);
        Assert.False(Control(vm, "face_a").IsPressed);
        Assert.Contains(vm.ControlStates, state => state.ControlId == "face_b");

        vm.SelectControl("face_b");
        Assert.Equal("Pad.FaceEast", vm.SelectedControl?.SemanticId);

        vm.SelectedSlotNumber = 2;
        Assert.Equal("Player Two Pad", vm.ControllerName);
        Assert.Equal("Two (two)", vm.ControllerIdentity);
        Assert.Equal(DualSenseControllerLayout.LayoutId, vm.SelectedControllerLayout?.LayoutId);
        Assert.Equal(DualSenseControllerLayout.DisplayName, vm.LayoutName);
        Assert.DoesNotContain(vm.ControlStates, state => state.ControlId == "face_b");
        Assert.True(Control(vm, "face_cross").IsPressed);
        Assert.False(Control(vm, "face_circle").IsPressed);
        Assert.False(Control(vm, "touchpad").IsPressed);
        Assert.Equal(0, Control(vm, "touchpad").AnalogValue);
        Assert.Equal("face_circle", vm.SelectedControl?.ControlId);
        Assert.Equal("Pad.FaceEast", vm.SelectedControl?.SemanticId);
        Assert.True(Control(vm, "face_circle").IsSelected);
        Assert.Equal("Released", vm.SelectedControlStateText);

        vm.SelectControl("face_circle");
        Assert.Equal("face_circle", vm.SelectedControl?.ControlId);

        vm.SelectedSlotNumber = 1;
        Assert.Equal(XboxControllerLayout.LayoutId, vm.SelectedControllerLayout?.LayoutId);
        Assert.Equal("Player One Pad", vm.ControllerName);
        Assert.Equal("face_b", vm.SelectedControl?.ControlId);
        Assert.Equal("Pad.FaceEast", vm.SelectedControl?.SemanticId);
        Assert.True(Control(vm, "face_b").IsSelected);
        Assert.True(Control(vm, "face_b").IsPressed);
        Assert.Equal("Pressed", vm.SelectedControlStateText);

        vm.SelectControl("face_circle");
        Assert.Equal("face_b", vm.SelectedControl?.ControlId);
    }

    [Fact]
    public void RecordingReplayExportAndClear_FlowThroughHostStudio()
    {
        using var fixture = new HostFixture();
        using var host = fixture.CreateHost();
        var status = new StatusRecorder();
        using var vm = new ControllerTestingViewModel(host, status.Report, nowTicks: () => fixture.Time.Timestamp);

        Assert.True(vm.StartRecordingCommand.CanExecute(null));
        Assert.False(vm.StopRecordingCommand.CanExecute(null));
        Assert.False(vm.CancelRecordingCommand.CanExecute(null));
        Assert.False(vm.ClearRecordingCommand.CanExecute(null));
        Assert.False(vm.StartReplayCommand.CanExecute(null));
        Assert.False(vm.StopReplayCommand.CanExecute(null));

        vm.StartRecordingCommand.Execute(null);
        Assert.True(vm.IsRecording);
        Assert.True(host.ControllerTesting.IsRecording);
        Assert.Equal("Recording slot 1: 0 events", vm.RecordingStatusText);
        Assert.False(vm.StartRecordingCommand.CanExecute(null));
        Assert.True(vm.StopRecordingCommand.CanExecute(null));
        Assert.True(vm.CancelRecordingCommand.CanExecute(null));
        Assert.False(vm.ClearRecordingCommand.CanExecute(null));
        Assert.False(vm.StartReplayCommand.CanExecute(null));
        Assert.False(string.IsNullOrWhiteSpace(status.Last.Message));

        var pressed = new ControllerVirtualState((uint)XboxButton.A, 0, 0, 0, 0, 0, 0, 0);
        var pressedAttribution = new[]
        {
            new ControllerInputAttribution(
                "Pad.FaceSouth",
                "A",
                "Visual mapping",
                "test",
                "keyboard",
                "Key.A @ keyboard",
                "A"),
        };
        host.ControllerTesting.Publish(Frame(
            1,
            1,
            fixture.Time.Timestamp,
            physical: new ControllerPhysicalState(
                "keyboard",
                new[] { new PhysicalInputReading("Key.A @ keyboard", "keyboard", "Key.A", true, 0, false) }),
            virtualState: pressed,
            attribution: pressedAttribution));
        vm.RefreshNow();
        Assert.Equal("Recording slot 1: 1 events", vm.RecordingStatusText);
        Assert.True(Control(vm, "face_a").IsPressed);

        fixture.Time.Advance(TimeSpan.FromMilliseconds(50));
        host.ControllerTesting.Publish(Frame(1, 2, fixture.Time.Timestamp));
        vm.RefreshNow();
        Assert.Equal("Recording slot 1: 2 events", vm.RecordingStatusText);
        Assert.False(Control(vm, "face_a").IsPressed);

        vm.StopRecordingCommand.Execute(null);
        Assert.False(vm.IsRecording);
        Assert.False(host.ControllerTesting.IsRecording);
        Assert.True(vm.HasRecording);
        Assert.Equal("Last recording: slot 1, 2 events, 50.0 ms", vm.RecordingStatusText);
        Assert.False(status.Last.IsError);
        Assert.Contains("Recorded 2 frame(s)", status.Last.Message);
        Assert.False(vm.StopRecordingCommand.CanExecute(null));
        Assert.False(vm.CancelRecordingCommand.CanExecute(null));
        Assert.True(vm.ClearRecordingCommand.CanExecute(null));
        Assert.True(vm.StartReplayCommand.CanExecute(null));
        Assert.False(vm.StopReplayCommand.CanExecute(null));

        vm.StartReplayCommand.Execute(null);
        Assert.True(vm.IsSimulated);
        Assert.Equal("SIMULATED REPLAY", vm.ModeBadgeText);
        Assert.Contains("no virtual controller output", vm.FrameSourceText);
        Assert.False(vm.StartRecordingCommand.CanExecute(null));
        Assert.False(vm.StartReplayCommand.CanExecute(null));
        Assert.True(vm.StopReplayCommand.CanExecute(null));
        Assert.False(vm.ClearRecordingCommand.CanExecute(null));
        Assert.True(Control(vm, "face_a").IsPressed);
        Assert.True(vm.HasPhysicalInputs);
        Assert.Single(vm.AttributionRows);
        Assert.False(host.ControllerTesting.GetLatest(1)!.Virtual.IsButtonPressed(XboxButton.A));
        Assert.Contains("0 / 50 ms", vm.ReplayStatusText);

        vm.AdvanceReplay(100);
        Assert.True(vm.IsSimulated);
        Assert.False(Control(vm, "face_a").IsPressed);
        Assert.Contains("(complete)", vm.ReplayStatusText);
        Assert.False(host.ControllerTesting.GetLatest(1)!.Virtual.IsButtonPressed(XboxButton.A));

        vm.AdvanceReplay(100);
        Assert.Contains("(complete)", vm.ReplayStatusText);

        vm.StopReplayCommand.Execute(null);
        Assert.False(vm.IsSimulated);
        Assert.Equal("LIVE", vm.ModeBadgeText);
        Assert.Equal("Showing live virtual controller output.", vm.FrameSourceText);
        Assert.False(Control(vm, "face_a").IsPressed);
        Assert.Contains("simulation only", vm.ReplayStatusText);
        Assert.True(vm.StartReplayCommand.CanExecute(null));
        Assert.False(vm.StopReplayCommand.CanExecute(null));
        Assert.True(vm.ClearRecordingCommand.CanExecute(null));

        var jsonPath = fixture.Temp.File("reports/controller-test.json");
        var markdownPath = fixture.Temp.File("reports/controller-test.md");
        vm.JsonExportPath = jsonPath;
        vm.MarkdownExportPath = markdownPath;

        Assert.True(vm.ExportJsonCommand.CanExecute(null));
        vm.ExportJsonCommand.Execute(null);
        Assert.False(status.Last.IsError);
        Assert.Contains("exported to", status.Last.Message);
        Assert.True(File.Exists(jsonPath));
        var json = File.ReadAllText(jsonPath);
        Assert.Contains("\"controllerIdentity\": \"Test Profile (test)\"", json);
        Assert.Contains("\"controllerName\": \"Test Pad\"", json);
        Assert.Contains("\"slotNumber\": 1", json);
        Assert.Contains("\"recording\"", json);
        Assert.Contains("\"eventCount\": 2", json);

        vm.ExportMarkdownCommand.Execute(null);
        Assert.False(status.Last.IsError);
        Assert.Contains("exported to", status.Last.Message);
        Assert.True(File.Exists(markdownPath));
        var markdown = File.ReadAllText(markdownPath);
        Assert.Contains("# Controller Test Report", markdown);
        Assert.Contains("## Slot 1: Test Pad", markdown);
        Assert.Contains("- Identity: Test Profile (test)", markdown);
        Assert.Contains("## Recording", markdown);
        Assert.Contains("- Events: 2", markdown);
        Assert.Contains("simulated test environment only", markdown);

        vm.ClearRecordingCommand.Execute(null);
        Assert.False(vm.HasRecording);
        Assert.False(host.ControllerTesting.HasRecording);
        Assert.False(vm.StartReplayCommand.CanExecute(null));
        Assert.Equal("No recording captured.", vm.RecordingStatusText);
        Assert.False(status.Last.IsError);
        Assert.Equal("Last controller test recording cleared.", status.Last.Message);

        vm.StartRecordingCommand.Execute(null);
        Assert.True(vm.IsRecording);
        vm.CancelRecordingCommand.Execute(null);
        Assert.False(vm.IsRecording);
        Assert.False(vm.HasRecording);
        Assert.False(host.ControllerTesting.IsRecording);
        Assert.False(vm.StartReplayCommand.CanExecute(null));
        Assert.Equal("No recording captured.", vm.RecordingStatusText);
        Assert.Contains("cancelled", status.Last.Message);
    }

    [Fact]
    public void ExportAndReplay_ErrorsAreReportedAndCommandsGateOnAvailability()
    {
        using var fixture = new HostFixture();
        using var host = fixture.CreateHost();
        var status = new StatusRecorder();
        using var vm = new ControllerTestingViewModel(host, status.Report, nowTicks: () => fixture.Time.Timestamp);

        Assert.False(vm.StartReplayCommand.CanExecute(null));
        vm.JsonExportPath = "   ";
        vm.ExportJsonCommand.Execute(null);
        Assert.True(status.Last.IsError);
        Assert.Contains("Choose an export path", status.Last.Message);

        vm.JsonExportPath = fixture.Temp.Path;
        vm.ExportJsonCommand.Execute(null);
        Assert.True(status.Last.IsError);
        Assert.Contains("Exporting controller test report failed", status.Last.Message);

        vm.MarkdownExportPath = fixture.Temp.Path;
        vm.ExportMarkdownCommand.Execute(null);
        Assert.True(status.Last.IsError);
        Assert.Contains("Exporting controller test report failed", status.Last.Message);

        host.ControllerTesting.RemoveSlot(1);
        vm.RefreshNow();
        Assert.Equal(new uint[] { 1 }, vm.SlotNumbers.ToArray());
        Assert.Equal("—", vm.ControllerName);
        Assert.Equal("—", vm.ControllerIdentity);
        Assert.Equal("No frame published for this slot yet.", vm.ConnectionStatusText);
        Assert.False(vm.HasPhysicalInputs);
        Assert.False(vm.HasComparisonRows);
        Assert.False(vm.HasAttributionRows);
        Assert.Equal("—", vm.AxisRows.Single(row => row.Axis == "Left Stick X").Raw);
        Assert.Equal("—", vm.VirtualOutputRows.Single(row => row.Control == "Buttons").Value);

        vm.JsonExportPath = fixture.Temp.File("no-frames.json");
        vm.ExportJsonCommand.Execute(null);
        Assert.True(status.Last.IsError);
        Assert.Contains("No controller test frames are available to export", status.Last.Message);
        Assert.False(File.Exists(vm.JsonExportPath));

        vm.MarkdownExportPath = fixture.Temp.File("no-frames.md");
        vm.ExportMarkdownCommand.Execute(null);
        Assert.True(status.Last.IsError);
        Assert.Contains("No controller test frames are available to export", status.Last.Message);
        Assert.False(File.Exists(vm.MarkdownExportPath));
    }

    [Fact]
    public void SlotRemovalAndReset_AreReflectedOnRefresh()
    {
        using var fixture = new HostFixture();
        using var host = fixture.CreateHost(TwoSlotOptions(fixture));
        host.SelectPresetForSlot(1, new Bread.Core.Preset.Preset { Name = "Empty" });
        host.SelectPresetForSlot(2, new Bread.Core.Preset.Preset { Name = "Empty" });
        var status = new StatusRecorder();
        using var vm = new ControllerTestingViewModel(host, status.Report, nowTicks: () => fixture.Time.Timestamp);

        Assert.Equal(new uint[] { 1, 2 }, vm.SlotNumbers.ToArray());

        vm.SelectedSlotNumber = 2;
        host.ControllerTesting.Publish(Frame(
            2,
            10,
            fixture.Time.Timestamp,
            name: "Slot Two Pad",
            identity: "Two (two)",
            virtualState: new ControllerVirtualState((uint)XboxButton.A, 0, 0, 0, 0, 0, 0, 0)));
        vm.RefreshNow();
        Assert.Equal("Slot Two Pad", vm.ControllerName);
        Assert.True(Control(vm, "face_a").IsPressed);

        Assert.True(host.RemoveSlot());
        vm.RefreshNow();
        Assert.Equal(new uint[] { 1 }, vm.SlotNumbers.ToArray());
        Assert.Equal(1u, vm.SelectedSlotNumber);
        Assert.NotEqual("Slot Two Pad", vm.ControllerName);
        Assert.False(Control(vm, "face_a").IsPressed);
        Assert.Equal("Emulation stopped — virtual controller disconnected.", vm.ConnectionStatusText);
        Assert.Contains(vm.VirtualOutputRows, row => row.Control == "Buttons" && row.Value == "None");
        Assert.Contains(vm.VirtualOutputRows, row => row.Control == "D-pad" && row.Value == "Neutral");

        host.ControllerTesting.Publish(Frame(
            1,
            11,
            fixture.Time.Timestamp,
            name: "Busy Pad",
            identity: "One (one)",
            physical: new ControllerPhysicalState(
                "keyboard",
                new[] { new PhysicalInputReading("Key.A @ keyboard", "keyboard", "Key.A", true, 0, false) }),
            virtualState: SchemaState(),
            attribution: new[]
            {
                new ControllerInputAttribution(
                    "Pad.FaceSouth", "A", "Visual mapping", "one", "keyboard", "Key.A @ keyboard", "A"),
            }));
        vm.RefreshNow();
        Assert.Equal("Busy Pad", vm.ControllerName);
        Assert.True(Control(vm, "face_a").IsPressed);
        Assert.True(vm.HasPhysicalInputs);
        Assert.Equal(6, vm.ComparisonRows.Count);

        Assert.True(host.ResetSlot(1));
        vm.RefreshNow();
        Assert.Equal(new uint[] { 1 }, vm.SlotNumbers.ToArray());
        Assert.Equal(1u, vm.SelectedSlotNumber);
        Assert.True(vm.IsSimulated == false);
        Assert.Equal("Emulation stopped — virtual controller disconnected.", vm.ConnectionStatusText);
        Assert.All(vm.ControlStates, state => Assert.False(state.IsPressed));
        Assert.All(vm.ControlStates, state => Assert.Equal(0, state.AnalogValue));
        Assert.Empty(vm.PhysicalInputRows);
        Assert.Empty(vm.ComparisonRows);
        Assert.Empty(vm.AttributionRows);
        Assert.Contains(vm.VirtualOutputRows, row => row.Control == "Buttons" && row.Value == "None");
        Assert.Equal("Neutral", vm.VirtualOutputRows.Single(row => row.Control == "D-pad").Value);
    }

    [Fact]
    public void RefreshNow_VirtualSticksExposeSignedVectorAndMagnitude()
    {
        using var fixture = new HostFixture();
        using var host = fixture.CreateHost();
        var status = new StatusRecorder();
        using var vm = new ControllerTestingViewModel(host, status.Report, nowTicks: () => fixture.Time.Timestamp);
        fixture.Time.Advance(TimeSpan.FromSeconds(1));
        host.ControllerTesting.Publish(Frame(
            1,
            1,
            fixture.Time.Timestamp,
            virtualState: SchemaState()));

        vm.RefreshNow();

        var leftStick = Control(vm, "left_stick");
        Assert.Equal(0.5, leftStick.AnalogX, 3);
        Assert.Equal(-0.25, leftStick.AnalogY, 3);
        Assert.Equal(Math.Sqrt((0.5 * 0.5) + (0.25 * 0.25)), leftStick.AnalogValue, 3);
        Assert.True(leftStick.IsPressed);

        var rightStick = Control(vm, "right_stick");
        Assert.Equal(0.0, rightStick.AnalogX, 3);
        Assert.Equal(0.0, rightStick.AnalogY, 3);
        Assert.False(rightStick.IsPressed);

        // A button press clears stale stick vectors on non-stick controls.
        var faceA = Control(vm, "face_a");
        Assert.Equal(0.0, faceA.AnalogX, 3);
        Assert.Equal(0.0, faceA.AnalogY, 3);
    }

    [Fact]
    public void Dispose_StopsRefreshAndDisablesCommands_AndMainViewModelOwnsIt()
    {
        using var fixture = new HostFixture();
        using var host = fixture.CreateHost();
        var status = new StatusRecorder();
        var vm = new ControllerTestingViewModel(host, status.Report, nowTicks: () => fixture.Time.Timestamp);
        Assert.True(vm.ExportJsonCommand.CanExecute(null));
        Assert.True(vm.StartRecordingCommand.CanExecute(null));

        host.ControllerTesting.Publish(Frame(
            1,
            20,
            fixture.Time.Timestamp,
            name: "After Dispose",
            identity: "Disposed (disposed)"));
        vm.Dispose();
        vm.Dispose();

        Assert.False(vm.StartRecordingCommand.CanExecute(null));
        Assert.False(vm.StopRecordingCommand.CanExecute(null));
        Assert.False(vm.CancelRecordingCommand.CanExecute(null));
        Assert.False(vm.ClearRecordingCommand.CanExecute(null));
        Assert.False(vm.StartReplayCommand.CanExecute(null));
        Assert.False(vm.StopReplayCommand.CanExecute(null));
        Assert.False(vm.ExportJsonCommand.CanExecute(null));
        Assert.False(vm.ExportMarkdownCommand.CanExecute(null));

        vm.RefreshNow();
        Assert.NotEqual("After Dispose", vm.ControllerName);
        vm.SelectedSlotNumber = 3;
        Assert.Equal(1u, vm.SelectedSlotNumber);
        vm.AdvanceReplay(50);

        using var host2 = fixture.CreateHost();
        var logHub = new LogHub(capacity: 20);
        var main = new MainViewModel(host2, logHub);
        Assert.NotNull(main.ControllerTesting);
        Assert.Equal(new uint[] { 1 }, main.ControllerTesting.SlotNumbers.ToArray());
        Assert.True(main.ControllerTesting.ExportJsonCommand.CanExecute(null));
        Assert.True(main.ControllerTesting.StartRecordingCommand.CanExecute(null));
        main.Dispose();
        Assert.False(main.ControllerTesting.ExportJsonCommand.CanExecute(null));
        Assert.False(main.ControllerTesting.StartRecordingCommand.CanExecute(null));
        main.Dispose();
    }
}
