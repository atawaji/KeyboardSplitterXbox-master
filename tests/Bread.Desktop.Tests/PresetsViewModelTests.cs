namespace Bread.Desktop.Tests;

using System.Text;
using Bread.Application;
using Bread.Application.Tests;
using Bread.Core.Domain;
using Bread.Core.Input;
using Bread.Core.Preset;
using Bread.Desktop.ViewModels;

public class PresetsViewModelTests
{
    private static PresetsViewModel CreateViewModel(
        BreadHost host,
        StatusRecorder status,
        Func<bool>? pointerOverAppUi = null) =>
        new(host, status.Report, isPointerOverAppUi: pointerOverAppUi);

    [Fact]
    public void Constructor_LoadsEditableDefaultPreset()
    {
        using var fixture = new HostFixture();
        using var host = fixture.CreateHost();
        var status = new StatusRecorder();
        var vm = CreateViewModel(host, status);

        var item = Assert.Single(vm.PresetItems);
        Assert.Equal("default", item.Model.Name);
        Assert.False(item.IsProtected);
        Assert.Equal("Editable", item.BadgeText);
        Assert.Same(item, vm.SelectedPresetItem);
        Assert.True(vm.HasSelectedPreset);
        Assert.True(vm.CanEditSelectedPreset);
        Assert.Same(host.PresetManager.FindPreset("default"), vm.SelectedPreset);
        Assert.Equal(SocdMode.None, vm.SelectedPresetSocd);
        Assert.True(vm.DeletePresetCommand.CanExecute(null));
        Assert.True(vm.DuplicatePresetCommand.CanExecute(null));
        Assert.False(vm.AddPresetCommand.CanExecute(null));
        Assert.True(vm.AddButtonBindingCommand.CanExecute(null));
        Assert.False(vm.RemoveButtonBindingCommand.CanExecute(null));
        Assert.True(vm.SavePresetsCommand.CanExecute(null));
        Assert.True(vm.ReloadPresetsCommand.CanExecute(null));
        Assert.NotEmpty(vm.ButtonBindings);
        Assert.NotEmpty(vm.OtherBindings);
        Assert.True(vm.HasOtherBindings);
        Assert.Contains(vm.OtherBindings, entry => entry.Category == "Trigger");
        Assert.Contains(vm.OtherBindings, entry => entry.Category == "Axis");
        Assert.Contains(vm.OtherBindings, entry => entry.Category == "D-pad");
        Assert.Equal(host.PresetManager.PresetsFilePath, vm.PresetsFilePath);
        Assert.NotEmpty(vm.XboxButtons);
        Assert.NotEmpty(vm.InputKeys);
        Assert.Equal(Enum.GetValues<SocdMode>(), vm.SocdModes);
        Assert.Empty(status.Entries);
    }

    [Fact]
    public void AddPreset_CreatesSelectsAndRejectsDuplicates()
    {
        using var fixture = new HostFixture();
        using var host = fixture.CreateHost();
        var status = new StatusRecorder();
        var vm = CreateViewModel(host, status);
        var changed = 0;
        vm.PresetsChanged += (_, _) => changed++;

        vm.NewPresetName = "   ";
        Assert.False(vm.AddPresetCommand.CanExecute(null));
        vm.NewPresetName = " custom ";
        Assert.True(vm.AddPresetCommand.CanExecute(null));

        vm.AddPresetCommand.Execute(null);

        Assert.Equal(1, changed);
        Assert.Equal(string.Empty, vm.NewPresetName);
        Assert.False(vm.AddPresetCommand.CanExecute(null));
        Assert.Equal(2, vm.PresetItems.Count);
        var item = vm.SelectedPresetItem!;
        Assert.Equal("custom", item.Model.Name);
        Assert.Equal("Editable", item.BadgeText);
        Assert.False(item.IsProtected);
        Assert.True(vm.CanEditSelectedPreset);
        Assert.True(vm.DeletePresetCommand.CanExecute(null));
        Assert.Same(host.PresetManager.FindPreset("custom"), vm.SelectedPreset);
        Assert.Empty(vm.ButtonBindings);
        Assert.False(vm.HasOtherBindings);
        Assert.Equal("Preset 'custom' created. Add button bindings and save the presets file.", status.Last.Message);
        Assert.False(status.Last.IsError);

        vm.NewPresetName = "custom";
        vm.AddPresetCommand.Execute(null);

        Assert.Equal(1, changed);
        Assert.Equal(2, vm.PresetItems.Count);
        Assert.Equal("A preset named 'custom' already exists.", status.Last.Message);
        Assert.True(status.Last.IsError);

        vm.NewPresetName = "DEFAULT";
        vm.AddPresetCommand.Execute(null);

        Assert.Equal(1, changed);
        Assert.Equal(2, vm.PresetItems.Count);
        Assert.Equal("A preset named 'DEFAULT' already exists.", status.Last.Message);
        Assert.True(status.Last.IsError);
    }

    [Fact]
    public void RenamePreset_ValidatesBlankDuplicatesAndProtectedPresets()
    {
        using var fixture = new HostFixture();
        using var host = fixture.CreateHost();
        var status = new StatusRecorder();
        var vm = CreateViewModel(host, status);
        vm.NewPresetName = "alpha";
        vm.AddPresetCommand.Execute(null);
        var item = vm.SelectedPresetItem!;
        var statusCount = status.Entries.Count;
        Assert.Equal(1, statusCount);
        var changed = 0;
        vm.PresetsChanged += (_, _) => changed++;
        var properties = ViewModelTestHelpers.RecordPropertyChanged(item);

        item.Name = "   ";

        Assert.Equal("alpha", item.Model.Name);
        Assert.Equal("A preset name cannot be blank.", status.Last.Message);
        Assert.True(status.Last.IsError);
        Assert.Equal(statusCount + 1, status.Entries.Count);
        Assert.Contains(nameof(PresetItemViewModel.Name), properties);
        Assert.Equal(0, changed);

        statusCount = status.Entries.Count;
        properties.Clear();
        item.Name = "default";

        Assert.Equal("alpha", item.Model.Name);
        Assert.Equal("Another preset is already named 'default'.", status.Last.Message);
        Assert.True(status.Last.IsError);
        Assert.Equal(statusCount + 1, status.Entries.Count);
        Assert.Contains(nameof(PresetItemViewModel.Name), properties);
        Assert.Equal(0, changed);

        statusCount = status.Entries.Count;
        properties.Clear();
        item.Name = " beta ";

        Assert.Equal("beta", item.Model.Name);
        Assert.Equal("beta", item.DisplayName);
        Assert.Equal(1, changed);
        Assert.Equal(statusCount, status.Entries.Count);
        Assert.Equal("Another preset is already named 'default'.", status.Last.Message);
        Assert.Contains(nameof(PresetItemViewModel.Name), properties);
        Assert.Contains(nameof(PresetItemViewModel.DisplayName), properties);
        Assert.Contains(nameof(PresetItemViewModel.Summary), properties);

        var changedAfterRename = changed;
        var defaultItem = vm.PresetItems.Single(entry => entry.Model.Name == "default");
        defaultItem.Name = "default-edited";

        Assert.Equal("default-edited", defaultItem.Model.Name);
        Assert.Equal(changedAfterRename + 1, changed);
    }

    [Fact]
    public void SocdModeAndButtonBindings_EditCustomPresetAndShowOtherMappings()
    {
        using var fixture = new HostFixture();
        using var host = fixture.CreateHost();
        var status = new StatusRecorder();
        var vm = CreateViewModel(host, status);
        vm.NewPresetName = "combo";
        vm.AddPresetCommand.Execute(null);
        var item = vm.SelectedPresetItem!;
        var properties = ViewModelTestHelpers.RecordPropertyChanged(item);

        vm.SelectedPresetSocd = SocdMode.LastInputWins;

        Assert.Equal(SocdMode.LastInputWins, vm.SelectedPresetSocd);
        Assert.Equal(SocdMode.LastInputWins, item.Model.SocdMode);
        Assert.Contains(nameof(PresetItemViewModel.Summary), properties);

        vm.NewButton = XboxButton.B;
        vm.NewKey = InputKey.K;
        Assert.True(vm.AddButtonBindingCommand.CanExecute(null));

        vm.AddButtonBindingCommand.Execute(null);

        var modelButton = Assert.Single(item.Model.Buttons);
        Assert.Equal((uint)XboxButton.B, modelButton.Button);
        Assert.Equal(InputKey.K, modelButton.Key);
        var binding = Assert.Single(vm.ButtonBindings);
        Assert.Same(modelButton, binding.Model);
        Assert.Equal("B", binding.ButtonName);
        Assert.Equal("K", binding.KeyName);
        Assert.Equal("B  \u2190  K  (K)", binding.Description);
        Assert.Equal("Bound B to K in 'combo'.", status.Last.Message);
        Assert.False(status.Last.IsError);
        Assert.True(vm.RemoveButtonBindingCommand.CanExecute(binding));

        vm.RemoveButtonBindingCommand.Execute(binding);

        Assert.Empty(item.Model.Buttons);
        Assert.Empty(vm.ButtonBindings);
        Assert.Equal("Removed B  \u2190  K  (K) from 'combo'.", status.Last.Message);
        Assert.False(status.Last.IsError);

        vm.NewKey = InputKey.None;

        Assert.False(vm.AddButtonBindingCommand.CanExecute(null));
        Assert.False(vm.CanAddButtonBinding);

        vm.NewKey = InputKey.K;
        Assert.True(vm.AddButtonBindingCommand.CanExecute(null));

        item.Model.Triggers.Add(new PresetTrigger((uint)XboxTrigger.Left, InputKey.Q));
        item.Model.Axes.Add(new PresetAxis((uint)XboxAxis.X, (short)XboxAxisPosition.Min, InputKey.A));
        item.Model.Dpads.Add(new PresetDpad((int)XboxDpadDirection.Up, InputKey.W));
        item.Model.CustomFunctions.Add(new PresetCustom((uint)XboxCustomFunction.Button_A, InputKey.E));
        item.Model.Chords.Add(new PresetChord((uint)XboxButton.X, InputKey.LeftControl, InputKey.Q));
        item.Model.Toggles.Add(new PresetToggle((uint)XboxButton.RightThumb, InputKey.M));
        item.Model.Macros.Add(new PresetMacro(
            InputKey.N,
            true,
            new PresetMacroStep(XboxCustomFunction.Button_A, 40),
            new PresetMacroStep(XboxCustomFunction.Left_Trigger, 25)));

        vm.SelectedPresetItem = null;

        Assert.Null(vm.SelectedPreset);
        Assert.False(vm.HasSelectedPreset);
        Assert.False(vm.CanEditSelectedPreset);
        Assert.Empty(vm.ButtonBindings);
        Assert.Empty(vm.OtherBindings);
        Assert.False(vm.HasOtherBindings);
        Assert.False(vm.CanAddButtonBinding);
        Assert.False(vm.RemoveButtonBindingCommand.CanExecute(null));

        vm.SelectedPresetItem = item;

        Assert.True(vm.HasOtherBindings);
        Assert.Contains(vm.OtherBindings, entry => entry.Category == "Trigger" && entry.Description == "Left trigger  \u2190  Q");
        Assert.Contains(vm.OtherBindings, entry => entry.Category == "Axis" && entry.Description == "X -  \u2190  A");
        Assert.Contains(vm.OtherBindings, entry => entry.Category == "D-pad" && entry.Description == "Up  \u2190  W");
        Assert.Contains(vm.OtherBindings, entry => entry.Category == "Custom" && entry.Description == "Button A  \u2190  E");
        Assert.Contains(vm.OtherBindings, entry => entry.Category == "Chord" && entry.Description == "X  \u2190  Left Ctrl + Q");
        Assert.Contains(vm.OtherBindings, entry => entry.Category == "Toggle" && entry.Description == "RightThumb  on  M");
        Assert.Contains(vm.OtherBindings, entry => entry.Category == "Macro" && entry.Description == "N  \u2192  Button A 40ms, Left Trigger 25ms (toggle)");
        Assert.Equal(7, vm.OtherBindings.Count);
    }

    [Fact]
    public void RowRemoveCommands_RemoveButtonAndOtherMappings()
    {
        using var fixture = new HostFixture();
        using var host = fixture.CreateHost();
        var status = new StatusRecorder();
        var vm = CreateViewModel(host, status);

        // The seeded default preset is editable and exposes remove commands.
        Assert.NotEmpty(vm.ButtonBindings);
        Assert.All(vm.ButtonBindings, binding => Assert.NotNull(binding.RemoveCommand));
        Assert.All(vm.OtherBindings, binding => Assert.NotNull(binding.RemoveCommand));
        Assert.True(vm.ToggleKeyCaptureCommand.CanExecute(null));

        vm.NewPresetName = "custom";
        vm.AddPresetCommand.Execute(null);
        Assert.True(vm.ToggleKeyCaptureCommand.CanExecute(null));
        var item = vm.SelectedPresetItem!;
        vm.NewButton = XboxButton.B;
        vm.NewKey = InputKey.K;
        vm.AddButtonBindingCommand.Execute(null);
        item.Model.Triggers.Add(new PresetTrigger((uint)XboxTrigger.Left, InputKey.Q));
        item.Model.Axes.Add(new PresetAxis((uint)XboxAxis.X, 32767, InputKey.D));
        item.Model.Dpads.Add(new PresetDpad((int)XboxDpadDirection.Up, InputKey.W));
        item.Model.CustomFunctions.Add(new PresetCustom((uint)XboxCustomFunction.Button_A, InputKey.M));
        item.Model.Chords.Add(new PresetChord((uint)XboxButton.X, InputKey.A, InputKey.S));
        item.Model.Toggles.Add(new PresetToggle((uint)XboxButton.Y, InputKey.T));
        item.Model.Macros.Add(new PresetMacro(InputKey.N, false, new PresetMacroStep(XboxCustomFunction.Button_A, 40)));
        vm.SelectedPresetItem = null;
        vm.SelectedPresetItem = item;

        var buttonRow = Assert.Single(vm.ButtonBindings);
        Assert.NotNull(buttonRow.RemoveCommand);
        Assert.True(buttonRow.CanRemove);
        buttonRow.RemoveCommand!.Execute(null);
        Assert.Empty(item.Model.Buttons);
        Assert.Empty(vm.ButtonBindings);
        Assert.Contains("Removed B", status.Last.Message, StringComparison.Ordinal);
        Assert.False(status.Last.IsError);

        Assert.Equal(7, vm.OtherBindings.Count);
        Assert.All(vm.OtherBindings, row => Assert.True(row.CanRemove));
        foreach (var category in new[] { "Trigger", "Axis", "D-pad", "Custom", "Chord", "Toggle", "Macro" })
        {
            Assert.Contains(vm.OtherBindings, row => row.Category == category);
        }

        var triggerRow = vm.OtherBindings.Single(row => row.Category == "Trigger");
        triggerRow.RemoveCommand!.Execute(null);
        Assert.Empty(item.Model.Triggers);
        Assert.Equal(6, vm.OtherBindings.Count);
        Assert.DoesNotContain(vm.OtherBindings, row => row.Category == "Trigger");
        Assert.True(vm.HasUnsavedChanges);
        Assert.False(status.Last.IsError);

        vm.OtherBindings.Single(row => row.Category == "Axis").RemoveCommand!.Execute(null);
        Assert.Empty(item.Model.Axes);
        vm.OtherBindings.Single(row => row.Category == "Custom").RemoveCommand!.Execute(null);
        Assert.Empty(item.Model.CustomFunctions);
        vm.OtherBindings.Single(row => row.Category == "Chord").RemoveCommand!.Execute(null);
        Assert.Empty(item.Model.Chords);
        vm.OtherBindings.Single(row => row.Category == "Toggle").RemoveCommand!.Execute(null);
        Assert.Empty(item.Model.Toggles);
        Assert.Equal(2, vm.OtherBindings.Count);

        var dpadRow = vm.OtherBindings.Single(row => row.Category == "D-pad");
        dpadRow.RemoveCommand!.Execute(null);
        var macroRow = vm.OtherBindings.Single(row => row.Category == "Macro");
        macroRow.RemoveCommand!.Execute(null);
        Assert.Empty(item.Model.Dpads);
        Assert.Empty(item.Model.Macros);
        Assert.Empty(vm.OtherBindings);
        Assert.False(vm.HasOtherBindings);
        Assert.False(status.Last.IsError);
    }

    [Fact]
    public void CaptureKey_AcceptsPressedKeyboardAndMouseButtons_AndIgnoresNonBindingEvents()
    {
        using var fixture = new HostFixture();
        fixture.Monitor.KeyboardsList.Add(TestDevices.CreateKeyboard(1));
        fixture.Monitor.MiceList.Add(TestDevices.CreateMouse(11));
        using var host = fixture.CreateHost();
        var keyboard = fixture.Monitor.KeyboardsList[0];
        var mouse = fixture.Monitor.MiceList[0];
        var status = new StatusRecorder();
        // Pointer outside Bread: mouse buttons are captured as binding keys.
        var vm = CreateViewModel(host, status, pointerOverAppUi: () => false);
        vm.NewPresetName = "capture";
        vm.AddPresetCommand.Execute(null);
        Assert.Equal(
            "Select a key from the list, or capture it by pressing a key (click outside Bread for mouse buttons).",
            vm.CaptureHint);

        vm.ToggleKeyCaptureCommand.Execute(null);
        Assert.True(vm.IsCapturingKey);
        Assert.Equal("Press any keyboard key now, or click outside Bread with a mouse button...", vm.CaptureHint);
        Assert.Equal("Cancel key capture", vm.CaptureButtonText);

        // Releases, movement pseudo keys and unset keys are ignored while capture is active.
        fixture.Monitor.RaiseInput(keyboard, InputKey.F, false);
        fixture.Monitor.RaiseInput(keyboard, InputKey.MouseMoveLeft, true);
        fixture.Monitor.RaiseInput(keyboard, InputKey.None, true);
        Assert.True(vm.IsCapturingKey);
        Assert.Equal(InputKey.Space, vm.NewKey);

        fixture.Monitor.RaiseInput(keyboard, InputKey.MediaPlayPause, true);
        Assert.False(vm.IsCapturingKey);
        Assert.Equal(InputKey.MediaPlayPause, vm.NewKey);
        Assert.Equal("Press a key to capture", vm.CaptureButtonText);
        Assert.Contains("Captured MediaPlayPause", status.Last.Message, StringComparison.Ordinal);
        Assert.False(status.Last.IsError);

        // Mouse buttons are captured too, and toggling during capture cancels it.
        vm.ToggleKeyCaptureCommand.Execute(null);
        vm.ToggleKeyCaptureCommand.Execute(null);
        Assert.False(vm.IsCapturingKey);
        Assert.Equal("Key capture cancelled.", status.Last.Message);

        vm.ToggleKeyCaptureCommand.Execute(null);
        fixture.Monitor.RaiseInput(mouse, InputKey.MouseRightButton, true);
        Assert.False(vm.IsCapturingKey);
        Assert.Equal(InputKey.MouseRightButton, vm.NewKey);

        // Switching presets stops an active capture.
        vm.ToggleKeyCaptureCommand.Execute(null);
        Assert.True(vm.IsCapturingKey);
        vm.SelectedPresetItem = vm.PresetItems.Single(entry => entry.Model.Name == "default");
        Assert.False(vm.IsCapturingKey);
        Assert.True(vm.ToggleKeyCaptureCommand.CanExecute(null));
    }

    [Fact]
    public void CaptureKey_IgnoresMouseInputOverAppUi_SoCancelClickDoesNotReCaptureOrOverwriteKey()
    {
        using var fixture = new HostFixture();
        fixture.Monitor.KeyboardsList.Add(TestDevices.CreateKeyboard(1));
        fixture.Monitor.MiceList.Add(TestDevices.CreateMouse(11));
        using var host = fixture.CreateHost();
        var keyboard = fixture.Monitor.KeyboardsList[0];
        var mouse = fixture.Monitor.MiceList[0];
        var status = new StatusRecorder();
        var pointerOverBread = true;
        var vm = CreateViewModel(host, status, pointerOverAppUi: () => pointerOverBread);
        vm.NewPresetName = "capture-ui";
        vm.AddPresetCommand.Execute(null);

        vm.ToggleKeyCaptureCommand.Execute(null);
        Assert.True(vm.IsCapturingKey);

        // The physical mouse press that lands on Bread's own buttons, selectors and lists is
        // UI input, not a binding key: it must neither change NewKey nor end capture.
        fixture.Monitor.RaiseInput(mouse, InputKey.MouseLeftButton, true);
        fixture.Monitor.RaiseInput(mouse, InputKey.MouseLeftButton, false);
        fixture.Monitor.RaiseInput(mouse, InputKey.MouseRightButton, true);
        fixture.Monitor.RaiseInput(mouse, InputKey.MouseWheelDown, true);
        Assert.True(vm.IsCapturingKey);
        Assert.Equal(InputKey.Space, vm.NewKey);

        // The click's button handler then sees capture still armed, so it cancels rather than
        // starting a fresh capture.
        vm.ToggleKeyCaptureCommand.Execute(null);
        Assert.False(vm.IsCapturingKey);
        Assert.Equal("Key capture cancelled.", status.Last.Message);
        Assert.Equal(InputKey.Space, vm.NewKey);

        // Keyboard keys still capture while the pointer sits over Bread.
        vm.ToggleKeyCaptureCommand.Execute(null);
        fixture.Monitor.RaiseInput(keyboard, InputKey.K, true);
        Assert.False(vm.IsCapturingKey);
        Assert.Equal(InputKey.K, vm.NewKey);

        // Once the pointer leaves Bread, a mouse button press is captured as the binding key.
        vm.ToggleKeyCaptureCommand.Execute(null);
        pointerOverBread = false;
        fixture.Monitor.RaiseInput(mouse, InputKey.MouseMiddleButton, true);
        Assert.False(vm.IsCapturingKey);
        Assert.Equal(InputKey.MouseMiddleButton, vm.NewKey);
    }

    [Fact]
    public void CaptureKey_SwitchingSlot_CancelsEvenWhenBothSlotsShareTheSamePreset()
    {
        using var fixture = new HostFixture();
        using var host = fixture.CreateHost(new BreadHostOptions
        {
            PresetsFilePath = fixture.Options.PresetsFilePath,
            GameProfilesFilePath = fixture.Options.GameProfilesFilePath,
            MappingProfilesFilePath = fixture.Options.MappingProfilesFilePath,
            TrajectoriesFilePath = fixture.Options.TrajectoriesFilePath,
            MacrosFilePath = fixture.Options.MacrosFilePath,
            GameProfilePollInterval = fixture.Options.GameProfilePollInterval,
            IntegrationGrantsFilePath = fixture.Options.IntegrationGrantsFilePath,
            IntegrationPipeName = fixture.Options.IntegrationPipeName,
            InitialSlotCount = 2,
            EmulationManagerOptions = fixture.Options.EmulationManagerOptions,
        });
        var status = new StatusRecorder();
        var vm = CreateViewModel(host, status);
        vm.NewPresetName = "slot-capture";
        vm.AddPresetCommand.Execute(null);
        var samePreset = Assert.IsType<PresetItemViewModel>(vm.SelectedPresetItem);
        var presetModel = samePreset.Model;
        Assert.True(host.SelectPresetForSlot(1, presetModel));
        Assert.True(host.SelectPresetForSlot(2, presetModel));
        vm.RefreshTargetsFromHost();
        Assert.Equal(2, vm.SlotOptions.Count);
        Assert.Same(samePreset, vm.SelectedPresetItem);

        // Both slots resolve to the same custom preset item.
        vm.ToggleKeyCaptureCommand.Execute(null);
        Assert.True(vm.IsCapturingKey);

        vm.SelectedSlotOption = vm.SlotOptions.Single(option => option.SlotNumber == 2);

        Assert.Equal(2u, host.SelectedSlot);
        Assert.Same(samePreset, vm.SelectedPresetItem);
        Assert.False(vm.IsCapturingKey);
        Assert.Equal(InputKey.Space, vm.NewKey);

        // A slot change made on the host (not through this view-model's picker) also cancels
        // capture when the view-model reconciles its targets.
        vm.ToggleKeyCaptureCommand.Execute(null);
        Assert.True(vm.IsCapturingKey);
        Assert.True(host.SetSelectedSlot(1));
        vm.RefreshTargetsFromHost();
        Assert.Equal(1u, host.SelectedSlot);
        Assert.Same(samePreset, vm.SelectedPresetItem);
        Assert.False(vm.IsCapturingKey);
        Assert.Equal(InputKey.Space, vm.NewKey);
    }

    [Fact]
    public void CaptureKey_AssigningMappingProfile_CancelsCapture()
    {
        using var fixture = new HostFixture();
        using var host = fixture.CreateHost();
        var status = new StatusRecorder();
        var vm = CreateViewModel(host, status);
        vm.NewPresetName = "profile-capture";
        vm.AddPresetCommand.Execute(null);

        host.SaveMappingProfile(new MappingProfile(
            "alt",
            "Alternate",
            AnsiKeyboardLayout.LayoutId,
            XboxControllerLayout.LayoutId));
        vm.RefreshTargetOptions();
        var alt = vm.MappingProfileOptions.Single(option => option.ProfileId == "alt");
        Assert.NotEqual("alt", host.GetMappingProfileForSlot(host.SelectedSlot).ProfileId);

        vm.ToggleKeyCaptureCommand.Execute(null);
        Assert.True(vm.IsCapturingKey);

        vm.SelectedMappingProfileOption = alt;

        Assert.False(vm.IsCapturingKey);
        Assert.Equal("alt", host.GetMappingProfileForSlot(host.SelectedSlot).ProfileId);
        Assert.Equal(InputKey.Space, vm.NewKey);
    }

    [Fact]
    public void CancelKeyCapture_PublicMethod_DisarmsWithoutChangingKey_AndIsIdempotent()
    {
        using var fixture = new HostFixture();
        fixture.Monitor.KeyboardsList.Add(TestDevices.CreateKeyboard(1));
        using var host = fixture.CreateHost();
        var keyboard = fixture.Monitor.KeyboardsList[0];
        var status = new StatusRecorder();
        var vm = CreateViewModel(host, status, pointerOverAppUi: () => false);
        vm.NewPresetName = "cancel";
        vm.AddPresetCommand.Execute(null);
        vm.ToggleKeyCaptureCommand.Execute(null);
        Assert.True(vm.IsCapturingKey);

        vm.CancelKeyCapture();

        Assert.False(vm.IsCapturingKey);
        Assert.Equal("Key capture cancelled.", status.Last.Message);
        Assert.Equal(InputKey.Space, vm.NewKey);

        // A later key press no longer changes the key, and cancelling again is a no-op.
        fixture.Monitor.RaiseInput(keyboard, InputKey.K, true);
        Assert.Equal(InputKey.Space, vm.NewKey);
        var statusCount = status.Entries.Count;
        vm.CancelKeyCapture();
        Assert.Equal(statusCount, status.Entries.Count);
    }

    [Fact]
    public void Dispose_DetachesFromInputAndCircularEvents_ClearsCapture_AndIsIdempotent()
    {
        using var fixture = new HostFixture();
        fixture.Monitor.KeyboardsList.Add(TestDevices.CreateKeyboard(1));
        using var host = fixture.CreateHost();
        var keyboard = fixture.Monitor.KeyboardsList[0];
        var status = new StatusRecorder();
        var vm = CreateViewModel(host, status, pointerOverAppUi: () => false);
        vm.NewPresetName = "dispose";
        vm.AddPresetCommand.Execute(null);

        vm.ToggleKeyCaptureCommand.Execute(null);
        Assert.True(vm.IsCapturingKey);

        vm.Dispose();
        vm.Dispose();

        Assert.False(vm.IsCapturingKey);
        fixture.Monitor.RaiseInput(keyboard, InputKey.K, true);
        Assert.Equal(InputKey.Space, vm.NewKey);
        Assert.DoesNotContain(status.Entries, entry => entry.Message.StartsWith("Captured", StringComparison.Ordinal));

        // A disposed view-model refuses to re-arm capture again.
        vm.ToggleKeyCaptureCommand.Execute(null);
        Assert.False(vm.IsCapturingKey);
        fixture.Monitor.RaiseInput(keyboard, InputKey.K, true);
        Assert.Equal(InputKey.Space, vm.NewKey);
    }

    [Fact]
    public void DuplicatePreset_ClonesBindingsAndSocdWithUniqueNames()
    {
        using var fixture = new HostFixture();
        using var host = fixture.CreateHost();
        var status = new StatusRecorder();
        var vm = CreateViewModel(host, status);
        var changed = 0;
        vm.PresetsChanged += (_, _) => changed++;
        vm.NewPresetName = "combo";
        vm.AddPresetCommand.Execute(null);
        var original = vm.SelectedPresetItem!;
        vm.NewButton = XboxButton.B;
        vm.NewKey = InputKey.K;
        vm.AddButtonBindingCommand.Execute(null);
        vm.SelectedPresetSocd = SocdMode.Neutral;

        vm.DuplicatePresetCommand.Execute(null);

        Assert.Equal(2, changed);
        Assert.Equal(3, vm.PresetItems.Count);
        var copy = vm.SelectedPresetItem!;
        Assert.NotSame(original.Model, copy.Model);
        Assert.Equal("combo copy", copy.Model.Name);
        Assert.Equal(SocdMode.Neutral, copy.Model.SocdMode);
        var copiedButton = Assert.Single(copy.Model.Buttons);
        Assert.Equal((uint)XboxButton.B, copiedButton.Button);
        Assert.Equal(InputKey.K, copiedButton.Key);
        Assert.Single(vm.ButtonBindings);
        Assert.Equal("Preset 'combo' duplicated as 'combo copy'.", status.Last.Message);
        Assert.False(status.Last.IsError);

        vm.SelectedPresetItem = original;
        vm.DuplicatePresetCommand.Execute(null);

        var secondCopy = vm.SelectedPresetItem!;
        Assert.Equal("combo copy 2", secondCopy.Model.Name);
        Assert.Equal(4, vm.PresetItems.Count);
        Assert.Equal(3, changed);
        Assert.Equal("Preset 'combo' duplicated as 'combo copy 2'.", status.Last.Message);

        secondCopy.Model.Buttons.Clear();

        Assert.Single(original.Model.Buttons);
        Assert.Single(vm.PresetItems.Single(item => item.Model.Name == "combo copy").Model.Buttons);
    }

    [Fact]
    public void DeletePreset_RemovesSelectedPresetAndKeepsFactoryDefaultImmutable()
    {
        using var fixture = new HostFixture();
        using var host = fixture.CreateHost();
        var status = new StatusRecorder();
        var vm = CreateViewModel(host, status);
        vm.NewPresetName = "temporary";
        vm.AddPresetCommand.Execute(null);
        var changed = 0;
        vm.PresetsChanged += (_, _) => changed++;

        vm.DeletePresetCommand.Execute(null);

        Assert.Equal(1, changed);
        Assert.Single(vm.PresetItems);
        Assert.Null(host.PresetManager.FindPreset("temporary"));
        Assert.Equal("default", vm.SelectedPreset?.Name);
        Assert.False(vm.SelectedPresetItem?.IsProtected ?? true);
        Assert.Equal("Preset 'temporary' deleted. Save presets to persist the change.", status.Last.Message);
        Assert.False(status.Last.IsError);
        Assert.True(vm.DeletePresetCommand.CanExecute(null));
        Assert.False(host.PresetManager.DeletePreset(Preset.Default));
    }

    [Fact]
    public void SaveAndReloadPresets_PersistsAndRestoresCustomPreset()
    {
        using var fixture = new HostFixture();
        using var host = fixture.CreateHost();
        var status = new StatusRecorder();
        var vm = CreateViewModel(host, status);

        vm.NewPresetName = "saved";
        vm.AddPresetCommand.Execute(null);
        vm.NewButton = XboxButton.Y;
        vm.NewKey = InputKey.J;
        vm.AddButtonBindingCommand.Execute(null);
        Assert.False(File.Exists(vm.PresetsFilePath));

        vm.SavePresetsCommand.Execute(null);

        Assert.True(File.Exists(vm.PresetsFilePath));
        Assert.Equal($"Presets saved to {vm.PresetsFilePath}.", status.Last.Message);
        Assert.False(status.Last.IsError);

        var saved = host.PresetManager.FindPreset("saved");
        Assert.NotNull(saved);
        Assert.True(host.PresetManager.DeletePreset(saved));
        var changed = 0;
        vm.PresetsChanged += (_, _) => changed++;

        vm.ReloadPresetsCommand.Execute(null);

        Assert.Equal(1, changed);
        Assert.Null(host.LastPresetError);
        var reloaded = host.PresetManager.FindPreset("saved");
        Assert.NotNull(reloaded);
        Assert.Equal("saved", vm.SelectedPreset?.Name);
        Assert.Same(reloaded, vm.SelectedPreset);
        var binding = Assert.Single(vm.ButtonBindings);
        Assert.Equal((uint)XboxButton.Y, binding.Model.Button);
        Assert.Equal(InputKey.J, binding.Model.Key);
        Assert.Equal($"Presets reloaded from {vm.PresetsFilePath}.", status.Last.Message);
        Assert.False(status.Last.IsError);
    }

    [Fact]
    public void ReloadPresets_WithCorruptFile_ReportsErrorAndRestoresBuiltInPreset()
    {
        using var fixture = new HostFixture();
        using var host = fixture.CreateHost();
        var status = new StatusRecorder();
        var vm = CreateViewModel(host, status);
        File.WriteAllText(vm.PresetsFilePath, "<preset_data><preset name='broken'", Encoding.Unicode);
        var changed = 0;
        vm.PresetsChanged += (_, _) => changed++;

        vm.ReloadPresetsCommand.Execute(null);

        Assert.Equal(1, changed);
        Assert.NotNull(host.LastPresetError);
        Assert.Equal(host.LastPresetError, status.Last.Message);
        Assert.True(status.Last.IsError);
        Assert.Contains("presets file", status.Last.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("default", Assert.Single(vm.PresetItems).Model.Name);
        Assert.Equal("default", vm.SelectedPreset?.Name);
        Assert.True(File.Exists(host.PresetManager.BackupFilePath));
    }
}
