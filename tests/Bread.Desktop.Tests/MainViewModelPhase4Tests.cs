namespace Bread.Desktop.Tests;

using Bread.Application;
using Bread.Application.Logging;
using Bread.Application.Tests;
using Bread.Core.Domain;
using Bread.Core.Emulation;
using Bread.Core.Input;
using Bread.Core.Preset;
using Bread.Desktop.ViewModels;

public class MainViewModelPhase4Tests
{
    private static BreadHostOptions TwoSlotOptions(HostFixture fixture) => new()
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

    [Fact]
    public void Constructor_ExposesAboutPageViewModel()
    {
        using var fixture = new HostFixture();
        using var host = fixture.CreateHost();
        using var vm = new MainViewModel(host, new LogHub(capacity: 50));

        Assert.NotNull(vm.About);
        Assert.Equal("Bread", vm.About.AppName);
        Assert.Equal("pre-release", vm.About.ReleaseLabel);
        Assert.Contains(vm.About.BuildVersion, vm.About.VersionLine, StringComparison.Ordinal);
        Assert.Equal(AboutViewModel.AuthorUrlValue, vm.About.AuthorUrl);
        Assert.Equal(AboutViewModel.RepositoryUrlValue, vm.About.RepositoryUrl);
        Assert.NotNull(vm.About.OpenAuthorCommand);
        Assert.NotNull(vm.About.OpenRepositoryCommand);
        Assert.NotEmpty(vm.About.ModelCredits);
        Assert.Contains(vm.About.ModelCredits, credit => credit.Name == "Mouse model");
        Assert.False(string.IsNullOrWhiteSpace(vm.About.HidMaestroLicense));
        Assert.False(string.IsNullOrWhiteSpace(vm.About.ThirdPartyNotices));
    }

    [Fact]
    public void HostSelectedSlotChange_UpdatesPresetsAndVisualMapperTargets()
    {
        using var fixture = new HostFixture();
        ViewModelTestHelpers.AddDefaultDevices(fixture);
        using var host = fixture.CreateHost(TwoSlotOptions(fixture));
        using var vm = new MainViewModel(host, new LogHub(capacity: 50));

        Assert.Equal(2, vm.Slots.Count);
        Assert.Equal(2, vm.Presets.SlotOptions.Count);
        Assert.Equal(2, vm.VisualMapper.SlotOptions.Count);
        Assert.Equal(1u, vm.Presets.SelectedSlotOption?.SlotNumber);
        Assert.Equal(1u, vm.VisualMapper.SelectedSlotOption?.SlotNumber);

        var presetsSummaryChanges = ViewModelTestHelpers.RecordPropertyChanged(vm.Presets);
        var mapperSummaryChanges = ViewModelTestHelpers.RecordPropertyChanged(vm.VisualMapper);
        Assert.True(host.SetSelectedSlot(2));

        Assert.Equal(2u, vm.Presets.SelectedSlotOption?.SlotNumber);
        Assert.Equal(2u, vm.Presets.SelectedSlotNumber);
        Assert.Equal(2u, vm.VisualMapper.SelectedSlotOption?.SlotNumber);
        Assert.Equal(2u, vm.VisualMapper.SlotOptions.Single(option => option.SlotNumber == 2).SlotNumber);
        Assert.Equal(2u, host.SelectedSlot);
        Assert.Contains(nameof(PresetsViewModel.TargetSummary), presetsSummaryChanges);
        Assert.Contains(nameof(PresetsViewModel.SelectedSlotOption), presetsSummaryChanges);
        Assert.Contains(nameof(VisualMapperViewModel.TargetSummary), mapperSummaryChanges);
        Assert.Contains(nameof(VisualMapperViewModel.SelectedSlotOption), mapperSummaryChanges);
        Assert.Contains("Controller 2", vm.Presets.TargetSummary);
        Assert.Contains("Controller 2", vm.VisualMapper.TargetSummary);
    }

    [Fact]
    public void CopyPresetToProfile_RefreshesVisualMapperFromSameProfileObject()
    {
        using var fixture = new HostFixture();
        ViewModelTestHelpers.AddDefaultDevices(fixture);
        using var host = fixture.CreateHost();
        using var vm = new MainViewModel(host, new LogHub(capacity: 50));
        var mapper = vm.VisualMapper;
        var activeProfile = host.ActiveMappingProfile;
        Assert.Empty(mapper.Mappings);
        Assert.False(mapper.HasUnsavedChanges);

        var defaults = vm.Presets.SelectedPreset;
        Assert.NotNull(defaults);
        var expected = PresetMappingAdapter.ToMappings(defaults!).Count;
        Assert.True(expected > 0);
        var mappingSummaryChanges = ViewModelTestHelpers.RecordPropertyChanged(mapper);

        Assert.True(vm.Presets.CopyPresetToProfileCommand.CanExecute(null));
        vm.Presets.CopyPresetToProfileCommand.Execute(null);

        Assert.Same(activeProfile, host.ActiveMappingProfile);
        Assert.Equal(expected, activeProfile.Mappings.Count);
        Assert.Equal(expected, mapper.Mappings.Count);
        Assert.Contains(nameof(VisualMapperViewModel.Mappings), mappingSummaryChanges);
        Assert.Contains(nameof(VisualMapperViewModel.MappingSummary), mappingSummaryChanges);
        Assert.False(mapper.HasUnsavedChanges);
        Assert.Equal($"{expected} mappings", mapper.MappingSummary);
        Assert.Contains(
            mapper.Mappings,
            mapping => mapping.Direction == MappingDirection.KeyboardToGamepad
                && mapping.SourceInputId.SemanticId == "Key.S"
                && mapping.TargetAction.SemanticId == "Pad.FaceNorth");
        var loaded = new MappingProfileStore(fixture.Options.MappingProfilesFilePath).Load()
            .Single(profile => profile.ProfileId == activeProfile.ProfileId);
        Assert.Equal(expected, loaded.Mappings.Count);
    }

    [Fact]
    public void VisualMapperSaveProfile_SyncsCustomPresetPersistsAndRefreshesPresetsTab()
    {
        using var fixture = new HostFixture();
        ViewModelTestHelpers.AddDefaultDevices(fixture);
        using var host = fixture.CreateHost();
        using var vm = new MainViewModel(host, new LogHub(capacity: 50));
        var presets = vm.Presets;
        var mapper = vm.VisualMapper;

        presets.NewPresetName = "custom";
        presets.AddPresetCommand.Execute(null);
        presets.AssignPresetToSlotCommand.Execute(null);
        Assert.Equal("custom", host.SelectedPreset?.Name);
        Assert.Equal("custom", presets.SelectedPreset?.Name);
        Assert.Empty(presets.SelectedPreset!.Buttons);
        Assert.False(File.Exists(presets.PresetsFilePath));

        mapper.StartMapping(MappingDirection.KeyboardToGamepad);
        mapper.SelectKey(InputKey.K);
        mapper.SelectControl("face_a");
        Assert.Single(mapper.Mappings);
        Assert.True(mapper.HasUnsavedChanges);
        var presetChanged = 0;
        presets.PresetsChanged += (_, _) => presetChanged++;

        mapper.SaveProfileCommand.Execute(null);

        Assert.False(mapper.HasUnsavedChanges);
        Assert.Equal(0, presetChanged);
        Assert.True(File.Exists(presets.PresetsFilePath));
        var saved = host.PresetManager.FindPreset("custom");
        Assert.NotNull(saved);
        var button = Assert.Single(saved!.Buttons);
        Assert.Equal((uint)XboxButton.A, button.Button);
        Assert.Equal(InputKey.K, button.Key);
        Assert.Empty(saved.Triggers);
        Assert.Equal("custom", presets.SelectedPreset?.Name);
        Assert.Equal("custom", presets.SelectedPresetItem?.Model.Name);
        Assert.False(presets.SelectedPresetItem?.IsProtected ?? true);
        var binding = Assert.Single(presets.ButtonBindings);
        Assert.Equal((uint)XboxButton.A, binding.Model.Button);
        Assert.Equal(InputKey.K, binding.Model.Key);
        Assert.False(presets.HasUnsavedChanges);
        Assert.Equal("No unsaved changes", presets.SaveStateText);
        Assert.Equal("custom", presets.SelectedSlotPresetName);
        Assert.Contains("custom", presets.TargetSummary);

        var diskJson = File.ReadAllText(presets.PresetsFilePath);
        Assert.Contains("custom", diskJson);
        Assert.Contains("K", diskJson);
    }

    [Fact]
    public void ConfirmDiscard_InjectedIntoMainViewModel_GuardsPresetsAndVisualMapperSlotSwitches()
    {
        using var fixture = new HostFixture();
        ViewModelTestHelpers.AddDefaultDevices(fixture);
        using var host = fixture.CreateHost(TwoSlotOptions(fixture));
        var prompts = new List<string>();
        var confirmResult = false;
        using var vm = new MainViewModel(
            host,
            new LogHub(capacity: 50),
            dispatch: null,
            installDriver: null,
            confirmDiscard: message =>
            {
                prompts.Add(message);
                return confirmResult;
            });

        var presets = vm.Presets;
        var mapper = vm.VisualMapper;
        presets.NewPresetName = "guarded";
        presets.AddPresetCommand.Execute(null);
        presets.AssignPresetToSlotCommand.Execute(null);
        presets.SavePresetsCommand.Execute(null);
        presets.SelectedPresetSocd = SocdMode.Neutral;
        Assert.True(presets.HasUnsavedChanges);

        presets.SelectedSlotOption = presets.SlotOptions.Single(option => option.SlotNumber == 2);

        Assert.Equal(
            "Discard unsaved changes to preset 'guarded' before switching controllers?",
            Assert.Single(prompts));
        Assert.Equal(1u, host.SelectedSlot);
        Assert.Equal(1u, presets.SelectedSlotOption?.SlotNumber);
        Assert.Equal("guarded", presets.SelectedPreset?.Name);
        Assert.True(presets.HasUnsavedChanges);

        mapper.StartMapping(MappingDirection.KeyboardToGamepad);
        mapper.SelectKey(InputKey.K);
        mapper.SelectControl("face_a");
        Assert.True(mapper.HasUnsavedChanges);
        Assert.Equal(1u, mapper.SelectedSlotOption?.SlotNumber);

        mapper.SelectedSlotOption = mapper.SlotOptions.Single(option => option.SlotNumber == 2);

        Assert.Equal(2, prompts.Count);
        Assert.Contains(
            "Discard unsaved changes to mapping profile 'Default Profile' before switching controller?",
            prompts[^1]);
        Assert.Equal(1u, host.SelectedSlot);
        Assert.Equal(1u, mapper.SelectedSlotOption?.SlotNumber);
        Assert.True(mapper.HasUnsavedChanges);
        Assert.Single(mapper.Mappings);

        // Retry with confirmation granted: the preset switch lands. Slot 2 falls back to the
        // same default profile object, so the mapper's unsaved edits stay on that shared target.
        confirmResult = true;
        presets.SelectedSlotOption = presets.SlotOptions.Single(option => option.SlotNumber == 2);
        Assert.Equal(2u, host.SelectedSlot);
        Assert.Equal(2u, presets.SelectedSlotOption?.SlotNumber);
        Assert.Equal(2u, mapper.SelectedSlotOption?.SlotNumber);
        Assert.False(presets.HasUnsavedChanges);
        Assert.Equal("default", mapper.SelectedMappingProfileOption?.ProfileId);
        Assert.True(mapper.HasUnsavedChanges);
        Assert.Single(mapper.Mappings);

        // Switching the mapper itself asks the injected prompt and rolls its edits back on confirm.
        var promptsBeforeMapperSwitch = prompts.Count;
        mapper.SelectedSlotOption = mapper.SlotOptions.Single(option => option.SlotNumber == 1);
        Assert.Equal(promptsBeforeMapperSwitch + 1, prompts.Count);
        Assert.Equal(
            "Discard unsaved changes to mapping profile 'Default Profile' before switching controller?",
            prompts[^1]);
        Assert.Equal(1u, host.SelectedSlot);
        Assert.Equal(1u, mapper.SelectedSlotOption?.SlotNumber);
        Assert.False(mapper.HasUnsavedChanges);
        Assert.Empty(mapper.Mappings);
        Assert.Equal(1u, presets.SelectedSlotOption?.SlotNumber);
        Assert.False(presets.HasUnsavedChanges);
    }
}
