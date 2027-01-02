namespace Bread.Desktop.Tests;

using Bread.Application;
using Bread.Application.Tests;
using Bread.Core.Domain;
using Bread.Core.Emulation;
using Bread.Core.Input;
using Bread.Core.Preset;
using Bread.Desktop.ViewModels;

public class PresetsPhase4Tests
{
    private sealed class Phase4Context : IDisposable
    {
        public Phase4Context(bool twoSlots = false)
        {
            Fixture = new HostFixture();
            Fixture.Monitor.KeyboardsList.Add(TestDevices.CreateKeyboard(1));
            Fixture.Monitor.MiceList.Add(TestDevices.CreateMouse(11));
            Options = twoSlots ? TwoSlotOptions(Fixture) : Fixture.Options;
            Host = Fixture.CreateHost(Options);
            Status = new StatusRecorder();
            Vm = new PresetsViewModel(Host, Status.Report, null, OnConfirm);
        }

        public HostFixture Fixture { get; }

        public BreadHostOptions Options { get; }

        public BreadHost Host { get; }

        public StatusRecorder Status { get; }

        public PresetsViewModel Vm { get; }

        public List<string> Prompts { get; } = new();

        public bool ConfirmResult { get; set; } = true;

        private bool OnConfirm(string message)
        {
            Prompts.Add(message);
            return ConfirmResult;
        }

        public static BreadHostOptions TwoSlotOptions(HostFixture fixture) => new()
        {
            PresetsFilePath = fixture.Options.PresetsFilePath,
            GameProfilesFilePath = fixture.Options.GameProfilesFilePath,
            MappingProfilesFilePath = fixture.Options.MappingProfilesFilePath,
            GameProfilePollInterval = fixture.Options.GameProfilePollInterval,
            InitialSlotCount = 2,
            EmulationManagerOptions = new EmulationManagerOptions
            {
                SuggestInputDevicesForNewSlots = true,
                MinimumStartStopInterval = TimeSpan.Zero,
            },
        };

        public MappingProfile CreateProfile(string id, string name)
        {
            var profile = new MappingProfile(
                id,
                name,
                AnsiKeyboardLayout.LayoutId,
                XboxControllerLayout.LayoutId);
            profile.AddOrUpdate(KeyboardMapping($"k-{id}-s", InputKey.S, XboxButton.A, "Pad.FaceSouth", "A"));
            profile.AddOrUpdate(MouseMapping($"m-{id}-left", MouseControls.Left, XboxButton.X, "Pad.FaceWest", "X"));
            return profile;
        }

        public void Dispose()
        {
            Host.Dispose();
            Fixture.Dispose();
        }
    }

    private static InputMapping KeyboardMapping(
        string id,
        InputKey key,
        XboxButton button,
        string semanticId,
        string label) => new(
        id,
        new PhysicalInputId("keyboard", InputKind.Key, (int)key, $"Key.{key}"),
        new TargetAction(TargetActionType.VirtualGamepadButton, (uint)button, label)
        {
            SemanticId = semanticId,
        },
        MappingDirection.KeyboardToGamepad);

    private static InputMapping MouseMapping(
        string id,
        string mouseControl,
        XboxButton button,
        string semanticId,
        string label) => new(
        id,
        new PhysicalInputId(MouseControls.DeviceId, InputKind.Button, 0, mouseControl),
        new TargetAction(TargetActionType.VirtualGamepadButton, (uint)button, label)
        {
            SemanticId = semanticId,
        },
        MappingDirection.MouseToGamepad);

    [Fact]
    public void Targets_ExposeSlotProfileAndPreset_AndDirtySlotSwitchPrompts()
    {
        using var context = new Phase4Context(twoSlots: true);
        var vm = context.Vm;
        var alternate = context.CreateProfile("alt", "Alternate");
        context.Host.SaveMappingProfile(alternate);
        context.Host.AssignMappingProfileToSlot(2, alternate.ProfileId);
        context.Host.SetSelectedSlot(1);
        vm.RefreshTargetOptions();

        Assert.Equal(2, vm.SlotOptions.Count);
        Assert.Equal(1u, vm.SelectedSlotOption?.SlotNumber);
        Assert.Equal(1u, vm.SelectedSlotNumber);
        Assert.Equal("Controller 1", vm.SelectedSlotDisplay);
        Assert.Equal("default", vm.SelectedPreset?.Name);
        Assert.Equal("default", vm.SelectedMappingProfileOption?.ProfileId);
        Assert.Contains("default", vm.MappingProfileOptions.Select(option => option.ProfileId));
        Assert.Contains("alt", vm.MappingProfileOptions.Select(option => option.ProfileId));
        Assert.Contains("Controller 1", vm.TargetSummary);
        Assert.Contains("default", vm.TargetSummary);
        Assert.Contains("Default Profile", vm.TargetSummary);

        vm.NewPresetName = "alpha";
        vm.AddPresetCommand.Execute(null);
        vm.NewButton = XboxButton.B;
        vm.NewKey = InputKey.K;
        vm.AddButtonBindingCommand.Execute(null);
        vm.AssignPresetToSlotCommand.Execute(null);
        vm.SavePresetsCommand.Execute(null);
        Assert.False(vm.HasUnsavedChanges);
        Assert.Contains("Controller 1", vm.TargetSummary);
        Assert.Contains("alpha", vm.TargetSummary);
        Assert.Contains("Default Profile", vm.TargetSummary);

        // Clean slot switch adopts the other slot's preset and mapping profile.
        vm.SelectedSlotOption = vm.SlotOptions.Single(option => option.SlotNumber == 2);
        Assert.Equal(2u, context.Host.SelectedSlot);
        Assert.Equal(2u, vm.SelectedSlotOption?.SlotNumber);
        Assert.Equal("alt", vm.SelectedMappingProfileOption?.ProfileId);
        Assert.Equal("default", vm.SelectedPreset?.Name);
        Assert.Contains("Controller 2", vm.TargetSummary);
        Assert.Contains("Alternate", vm.TargetSummary);
        Assert.Empty(context.Prompts);

        // Dirty the slot preset and refuse the switch: nothing moves.
        vm.SelectedPresetItem = vm.PresetItems.Single(item => item.Model.Name == "alpha");
        vm.SelectedPresetSocd = SocdMode.LastInputWins;
        Assert.True(vm.HasUnsavedChanges);
        context.ConfirmResult = false;
        vm.SelectedSlotOption = vm.SlotOptions.Single(option => option.SlotNumber == 1);
        Assert.Equal(
            "Discard unsaved changes to preset 'alpha' before switching controllers?",
            context.Prompts[^1]);
        Assert.Equal(2u, context.Host.SelectedSlot);
        Assert.Equal(2u, vm.SelectedSlotOption?.SlotNumber);
        Assert.Equal("alpha", vm.SelectedPreset?.Name);
        Assert.True(vm.HasUnsavedChanges);

        // Accepting the discard switches and clears the dirty flag.
        context.ConfirmResult = true;
        vm.SelectedSlotOption = vm.SlotOptions.Single(option => option.SlotNumber == 1);
        Assert.Equal(1u, context.Host.SelectedSlot);
        Assert.Equal(1u, vm.SelectedSlotOption?.SlotNumber);
        Assert.Equal("default", vm.SelectedMappingProfileOption?.ProfileId);
        Assert.Equal("alpha", vm.SelectedPreset?.Name);
        Assert.False(vm.HasUnsavedChanges);
        Assert.Equal("No unsaved changes", vm.SaveStateText);
        Assert.Equal("default", context.Host.ActiveMappingProfile.ProfileId);
        var document = context.Host.MappingProfileStore.LoadDocument();
        Assert.Equal(1u, document.SelectedSlot);
        Assert.Equal("alt", context.Host.GetAssignedMappingProfileId(2));
        Assert.Equal("alt", document.SlotProfiles[2]);
    }

    [Fact]
    public void CopyPastePresetBindings_InPlaceWhenSelectedAndUniqueCopyWhenCleared()
    {
        using var fixture = new HostFixture();
        using var host = fixture.CreateHost();
        var status = new StatusRecorder();
        var vm = new PresetsViewModel(host, status.Report);
        var changed = 0;
        vm.PresetsChanged += (_, _) => changed++;

        vm.NewPresetName = "source";
        vm.AddPresetCommand.Execute(null);
        vm.NewButton = XboxButton.B;
        vm.NewKey = InputKey.K;
        vm.AddButtonBindingCommand.Execute(null);
        vm.SavePresetsCommand.Execute(null);
        Assert.False(vm.HasUnsavedChanges);
        changed = 0;

        Assert.False(vm.HasClipboard);
        Assert.False(vm.PastePresetBindingsCommand.CanExecute(null));
        vm.CopyPresetBindingsCommand.Execute(null);
        Assert.Equal(0, changed);
        Assert.True(vm.HasClipboard);
        Assert.True(vm.PastePresetBindingsCommand.CanExecute(null));
        Assert.Equal("Copied preset 'source'.", status.Last.Message);

        vm.NewPresetName = "target";
        vm.AddPresetCommand.Execute(null);
        changed = 0;
        vm.NewButton = XboxButton.X;
        vm.NewKey = InputKey.J;
        vm.AddButtonBindingCommand.Execute(null);
        vm.SavePresetsCommand.Execute(null);
        Assert.False(vm.HasUnsavedChanges);
        changed = 0;
        var targetModel = vm.SelectedPreset!;

        vm.PastePresetBindingsCommand.Execute(null);
        Assert.Same(targetModel, vm.SelectedPreset);
        Assert.Equal("target", targetModel.Name);
        var pastedButton = Assert.Single(targetModel.Buttons);
        Assert.Equal((uint)XboxButton.B, pastedButton.Button);
        Assert.Equal(InputKey.K, pastedButton.Key);
        Assert.True(vm.HasUnsavedChanges);
        Assert.Equal("Pasted bindings from 'source' into preset 'target'.", status.Last.Message);
        Assert.False(status.Last.IsError);
        Assert.Equal(0, changed);

        // The default preset is editable: pasting with it selected replaces its bindings in place.
        vm.SelectedPresetItem = vm.PresetItems.Single(item => item.Model.Name == "source");
        vm.CopyPresetBindingsCommand.Execute(null);
        var defaultItem = vm.PresetItems.Single(item => item.Model.Name == "default");
        vm.SelectedPresetItem = defaultItem;
        var countBefore = vm.PresetItems.Count;
        vm.PastePresetBindingsCommand.Execute(null);
        Assert.Equal(countBefore, vm.PresetItems.Count);
        Assert.Equal(0, changed);
        Assert.Same(defaultItem, vm.SelectedPresetItem);
        Assert.Equal("default", vm.SelectedPreset?.Name);
        var defaultButton = Assert.Single(defaultItem.Model.Buttons);
        Assert.Equal((uint)XboxButton.B, defaultButton.Button);
        Assert.Equal(InputKey.K, defaultButton.Key);
        Assert.Equal("Pasted bindings from 'source' into preset 'default'.", status.Last.Message);
        Assert.False(status.Last.IsError);

        // With no selection, pasting creates a uniquely named preset copy.
        vm.SelectedPresetItem = null;
        vm.PastePresetBindingsCommand.Execute(null);
        Assert.Equal(countBefore + 1, vm.PresetItems.Count);
        Assert.Equal(1, changed);
        Assert.Equal("source copy", vm.SelectedPreset?.Name);
        Assert.Equal("Pasted preset 'source copy' as a new preset.", status.Last.Message);
    }

    [Fact]
    public void DirectionalBindings_AddDpadAndAxisAndRemoveThroughOtherBindings()
    {
        using var fixture = new HostFixture();
        using var host = fixture.CreateHost();
        var status = new StatusRecorder();
        var vm = new PresetsViewModel(host, status.Report);
        vm.NewPresetName = "directional";
        vm.AddPresetCommand.Execute(null);

        Assert.True(vm.CanAddDpadBinding);
        Assert.True(vm.CanAddAxisBinding);

        vm.NewDpadDirection = XboxDpadDirection.Left;
        vm.NewKey = InputKey.J;
        vm.AddDpadBindingCommand.Execute(null);
        Assert.Contains(vm.SelectedPreset!.Dpads, binding =>
            binding.Direction == (int)XboxDpadDirection.Left && binding.Key == InputKey.J);
        Assert.Contains(vm.OtherBindings, row => row.Description.Contains("Left", StringComparison.Ordinal)
            && row.Description.Contains("J", StringComparison.Ordinal));

        vm.NewStickAxis = XboxAxis.Ry;
        vm.NewAxisDirection = XboxAxisPosition.Min;
        vm.NewKey = InputKey.L;
        vm.AddAxisBindingCommand.Execute(null);
        Assert.Contains(vm.SelectedPreset.Axes, binding =>
            binding.Axis == (uint)XboxAxis.Ry
            && binding.Value == (short)XboxAxisPosition.Min
            && binding.Key == InputKey.L);
        Assert.True(vm.HasUnsavedChanges);

        var dpadRow = vm.OtherBindings.Single(row => row.Category == "D-pad" && row.Description.Contains("J", StringComparison.Ordinal));
        Assert.True(dpadRow.CanRemove);
        dpadRow.RemoveCommand!.Execute(null);
        Assert.DoesNotContain(vm.SelectedPreset.Dpads, binding => binding.Key == InputKey.J);
        var axisRow = vm.OtherBindings.Single(row => row.Category == "Axis" && row.Description.Contains("Ry", StringComparison.Ordinal));
        axisRow.RemoveCommand!.Execute(null);
        Assert.Empty(vm.SelectedPreset.Axes);

        vm.NewKey = InputKey.None;
        Assert.False(vm.CanAddDpadBinding);
        Assert.False(vm.CanAddAxisBinding);
    }

    [Fact]
    public void CopyPresetToProfile_ReplacesKeyboardMappings_PreservesMouse_PersistsAndRaisesEvent()
    {
        using var context = new Phase4Context();
        var host = context.Host;
        var profile = context.CreateProfile("custom", "Custom Profile");
        // Add a keyboard mapping that is not in the default/source preset.
        profile.AddOrUpdate(KeyboardMapping("k-custom-q", InputKey.Q, XboxButton.B, "Pad.FaceEast", "B"));
        host.SaveMappingProfile(profile);
        var vm = context.Vm;
        vm.RefreshTargetOptions();
        vm.SelectedMappingProfileOption = vm.MappingProfileOptions.Single(option => option.ProfileId == "custom");
        Assert.Equal("custom", context.Host.ActiveMappingProfile.ProfileId);

        Assert.Equal("default", vm.SelectedPreset?.Name);
        var builtInBindings = vm.SelectedPreset!.Buttons.Count;
        Assert.True(builtInBindings > 0);
        var copied = 0;
        vm.MappingProfileCopied += (_, _) => copied++;
        var statusCount = context.Status.Entries.Count;

        Assert.True(vm.CopyPresetToProfileCommand.CanExecute(null));
        vm.CopyPresetToProfileCommand.Execute(null);

        Assert.Equal(1, copied);
        Assert.Equal(statusCount + 1, context.Status.Entries.Count);
        Assert.False(context.Status.Last.IsError);
        Assert.Contains("to mapping profile 'Custom Profile'", context.Status.Last.Message);

        var savedProfile = host.MappingProfiles.Single(candidate => candidate.ProfileId == "custom");
        Assert.DoesNotContain(savedProfile.Mappings, mapping => mapping.MappingId == "k-custom-q");
        Assert.DoesNotContain(savedProfile.Mappings, mapping => mapping.MappingId == "k-custom-s");
        var mouse = savedProfile.Mappings.Single(mapping =>
            MouseControls.IsMouseDevice(mapping.SourceInputId.DeviceId));
        Assert.Equal(MouseControls.Left, mouse.SourceInputId.SemanticId);
        Assert.Equal("Pad.FaceWest", mouse.TargetAction.SemanticId);
        var keyboard = savedProfile.Mappings
            .Where(mapping => mapping.Direction == MappingDirection.KeyboardToGamepad)
            .ToList();
        var expectedCount = PresetMappingAdapter.ToMappings(vm.SelectedPreset!).Count;
        Assert.Equal(expectedCount, keyboard.Count);
        Assert.All(keyboard, mapping => Assert.Contains("Key.", mapping.SourceInputId.SemanticId));

        var loaded = new MappingProfileStore(context.Options.MappingProfilesFilePath).Load()
            .Single(candidate => candidate.ProfileId == "custom");
        Assert.Equal(
            keyboard.Count,
            loaded.Mappings.Count(mapping => mapping.Direction == MappingDirection.KeyboardToGamepad));
        Assert.Contains(loaded.Mappings, mapping =>
            MouseControls.IsMouseDevice(mapping.SourceInputId.DeviceId)
            && mapping.SourceInputId.SemanticId == MouseControls.Left);
    }

    [Fact]
    public void CopyProfileToPreset_EditsCustomInPlace_PreservesChord_IgnoresMouse_AndPromptsWhenDirty()
    {
        using var context = new Phase4Context();
        var host = context.Host;
        var profile = context.CreateProfile("custom", "Custom Profile");
        host.SaveMappingProfile(profile);
        var vm = context.Vm;
        vm.RefreshTargetOptions();
        vm.SelectedMappingProfileOption = vm.MappingProfileOptions.Single(option => option.ProfileId == "custom");
        Assert.Equal("custom", context.Host.ActiveMappingProfile.ProfileId);

        // The seeded default preset is editable, so copying profile bindings is available for it.
        Assert.Equal("default", vm.SelectedPreset?.Name);
        Assert.True(vm.CopyProfileToPresetCommand.CanExecute(null));

        vm.NewPresetName = "beta";
        vm.AddPresetCommand.Execute(null);
        var beta = vm.SelectedPreset!;
        beta.Chords.Add(new PresetChord((uint)XboxButton.X, InputKey.LeftControl, InputKey.Q));
        vm.SavePresetsCommand.Execute(null);
        Assert.False(vm.HasUnsavedChanges);
        var changed = 0;
        vm.PresetsChanged += (_, _) => changed++;

        Assert.True(vm.CopyProfileToPresetCommand.CanExecute(null));
        vm.CopyProfileToPresetCommand.Execute(null);

        Assert.Equal(1, changed);
        Assert.True(vm.HasUnsavedChanges);
        Assert.False(context.Status.Last.IsError);
        Assert.Equal("Copied 1 binding(s) from mapping profile 'Custom Profile' into preset 'beta'.", context.Status.Last.Message);
        var button = Assert.Single(beta.Buttons);
        Assert.Equal((uint)XboxButton.A, button.Button);
        Assert.Equal(InputKey.S, button.Key);
        Assert.Single(vm.SelectedPreset!.Chords);
        Assert.Empty(beta.Triggers);
        Assert.Empty(beta.Axes);
        Assert.Empty(beta.Dpads);
        Assert.DoesNotContain(beta.Buttons, binding => binding.Key == InputKey.None);

        // The editable default preset is also a valid destination.
        vm.SelectedPresetItem = vm.PresetItems.Single(item => item.Model.Name == "default");
        Assert.True(vm.CopyProfileToPresetCommand.CanExecute(null));

        // Dirty custom preset: refused prompt leaves content and dirty state untouched.
        vm.SelectedPresetItem = vm.PresetItems.Single(item => item.Model.Name == "beta");
        vm.SelectedPresetSocd = SocdMode.Neutral;
        Assert.True(vm.HasUnsavedChanges);
        var beforeCount = beta.Buttons.Count;
        context.Prompts.Clear();
        context.ConfirmResult = false;
        vm.CopyProfileToPresetCommand.Execute(null);
        Assert.Equal(
            "Discard unsaved changes to preset 'beta' before copying bindings from mapping profile 'Custom Profile'?",
            context.Prompts[^1]);
        Assert.Equal(beforeCount, beta.Buttons.Count);
        Assert.Equal(1, changed);
        Assert.True(vm.HasUnsavedChanges);

        // Switching the selected mapping profile picks a different source once confirmed.
        var alternate = new MappingProfile("alt", "Alternate", AnsiKeyboardLayout.LayoutId, XboxControllerLayout.LayoutId);
        alternate.AddOrUpdate(KeyboardMapping("k-alt-d", InputKey.D, XboxButton.Y, "Pad.FaceNorth", "Y"));
        alternate.AddOrUpdate(MouseMapping("m-alt-left", MouseControls.Left, XboxButton.A, "Pad.FaceSouth", "A"));
        host.SaveMappingProfile(alternate);
        vm.RefreshTargetOptions();
        vm.SelectedMappingProfileOption = vm.MappingProfileOptions.Single(option => option.ProfileId == "alt");
        Assert.Equal("alt", vm.SelectedMappingProfileOption?.ProfileId);
        Assert.Equal("Mapping profile 'Alternate' assigned to Controller 1.", context.Status.Last.Message);

        context.ConfirmResult = true;
        vm.CopyProfileToPresetCommand.Execute(null);
        var replaced = Assert.Single(beta.Buttons);
        Assert.Equal((uint)XboxButton.Y, replaced.Button);
        Assert.Equal(InputKey.D, replaced.Key);
        Assert.Single(beta.Chords);
    }
}
