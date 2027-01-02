namespace Bread.Core.Tests;

using System.Text;
using Bread.Core.Domain;
using Bread.Core.Emulation;
using Bread.Core.Preset;
using Bread.Core.Services;

public class PresetManagerTests
{
    private static Preset CreateCustomPreset(string name = "MyGame")
    {
        var preset = new Preset { Name = name };
        preset.Reset();
        preset.Buttons[0].Key = InputKey.S;
        return preset;
    }

    [Fact]
    public void Constructor_RejectsBlankPath_AndComputesBackupPathNextToFile()
    {
        Assert.Throws<ArgumentException>(() => new PresetManager(" "));

        using var temp = new TempDirectory();
        var manager = new PresetManager(temp.File(PresetManager.PresetsFileName));

        Assert.Equal(temp.File("splitter_presets.breadctrl"), manager.PresetsFilePath);
        Assert.Equal(temp.File(PresetManager.BackupFileName), manager.BackupFilePath);
        Assert.Equal("splitter_presets_backup.breadctrl", PresetManager.BackupFileName);

        var xmlManager = new PresetManager(temp.File("legacy_splitter_presets.xml"));
        Assert.Equal(temp.File("legacy_splitter_presets_backup.xml"), xmlManager.BackupFilePath);
    }

    [Fact]
    public void Load_MissingFile_ReturnsTrueAndUsesBuiltInPresets()
    {
        using var temp = new TempDirectory();
        var manager = new PresetManager(temp.File("splitter_presets.xml"));
        var slot = new TestEmulationSlot();

        var result = manager.Load(new[] { slot });

        Assert.True(result);
        Assert.Null(manager.LastLoadError);
        Assert.Single(manager.Presets);
        Assert.NotSame(Preset.Default, manager.Presets[0]);
        Assert.Equal("default", manager.Presets[0].Name);
        Assert.Equal(SlotInvalidationReason.None, slot.InvalidateReason);
    }

    [Fact]
    public void Load_ValidFile_ReturnsTrueAndKeepsBuiltInFirst()
    {
        using var temp = new TempDirectory();
        var path = temp.File("splitter_presets.xml");
        var data = new PresetData();
        data.Presets.Add(CreateCustomPreset());
        data.Serialize(path);

        var manager = new PresetManager(path);
        var loaded = manager.Load();

        Assert.True(loaded);
        Assert.Null(manager.LastLoadError);
        Assert.Equal(2, manager.Presets.Count);
        Assert.Equal("default", manager.Presets[0].Name);
        Assert.Equal("MyGame", manager.Presets[1].Name);
        Assert.Equal(InputKey.S, manager.Presets[1].Buttons[0].Key);
    }

    [Fact]
    public void Load_MalformedFile_ReportsFailureCreatesBackupAndInvalidatesSlots()
    {
        using var temp = new TempDirectory();
        var path = temp.File("splitter_presets.xml");
        const string badContent = "<preset_data><preset name=\"broken\">";
        File.WriteAllText(path, badContent, Encoding.Unicode);

        var manager = new PresetManager(path);
        // Simulate an earlier successful load so we can verify the in-memory data is reset.
        var oldPreset = CreateCustomPreset("Old");
        manager.AddPreset(oldPreset);

        var slot = new TestEmulationSlot { InvalidateReason = SlotInvalidationReason.None };
        PresetLoadFailedEventArgs? eventArgs = null;
        manager.LoadFailed += (_, e) => eventArgs = e;

        var result = manager.Load(new[] { slot });

        Assert.False(result);
        Assert.NotNull(manager.LastLoadError);
        Assert.NotNull(eventArgs);
        Assert.Same(manager.LastLoadError, eventArgs.Exception);
        Assert.True(eventArgs.IsBackupCreated);
        Assert.Equal(manager.BackupFilePath, eventArgs.BackupFilePath);
        Assert.Equal(SlotInvalidationReason.Presets_Parse_Failed, slot.InvalidateReason);

        Assert.True(File.Exists(manager.BackupFilePath));
        Assert.Equal(badContent, File.ReadAllText(manager.BackupFilePath, Encoding.Unicode));

        // Malformed content is replaced in memory by an editable default preset.
        Assert.Single(manager.Presets);
        Assert.NotSame(Preset.Default, manager.Presets[0]);
        Assert.Equal("default", manager.Presets[0].Name);
    }

    [Fact]
    public void Load_MalformedFileWithExistingBackup_DoesNotOverwriteBackup()
    {
        using var temp = new TempDirectory();
        var path = temp.File("splitter_presets.xml");
        var backupPath = PresetRepository.DeriveBackupPath(path);
        File.WriteAllText(path, "<bad>", Encoding.Unicode);
        File.WriteAllText(backupPath, "original backup", Encoding.Unicode);

        var manager = new PresetManager(path);
        PresetLoadFailedEventArgs? eventArgs = null;
        manager.LoadFailed += (_, e) => eventArgs = e;

        Assert.False(manager.Load());

        Assert.NotNull(eventArgs);
        Assert.False(eventArgs.IsBackupCreated);
        Assert.Equal("original backup", File.ReadAllText(backupPath, Encoding.Unicode));
    }

    [Fact]
    public void Load_UnknownElementFile_FailsAndBacksUp()
    {
        using var temp = new TempDirectory();
        var path = temp.File("splitter_presets.xml");
        File.WriteAllText(
            path,
            """
            <?xml version="1.0" encoding="utf-16"?>
            <preset_data>
              <preset name="x"><bogus /></preset>
            </preset_data>
            """,
            Encoding.Unicode);

        var manager = new PresetManager(path);

        Assert.False(manager.Load());
        Assert.True(File.Exists(manager.BackupFilePath));
        Assert.Single(manager.Presets);
    }

    [Fact]
    public void Save_AndSaveAs_WriteUtf16FileKeepingEditableDefaultPreset()
    {
        using var temp = new TempDirectory();
        var path = temp.File("splitter_presets.xml");
        var manager = new PresetManager(path);
        manager.AddPreset(CreateCustomPreset());

        manager.Save();

        Assert.True(File.Exists(path));
        var bytes = File.ReadAllBytes(path);
        Assert.Equal(0xFF, bytes[0]);
        Assert.Equal(0xFE, bytes[1]);
        var reloaded = PresetData.Deserialize(path);
        Assert.Equal(2, reloaded.Presets.Count);
        Assert.Equal("MyGame", reloaded.Presets[1].Name);

        var otherPath = temp.File("copy.xml");
        manager.Save(otherPath);
        Assert.True(File.Exists(otherPath));
        Assert.Equal(2, PresetData.Deserialize(otherPath).Presets.Count);
    }

    [Fact]
    public void AddPreset_RejectsNull_AndDeletePreset_AllowsDefaultRemoval()
    {
        using var temp = new TempDirectory();
        var manager = new PresetManager(temp.File("splitter_presets.xml"));

        Assert.Throws<ArgumentNullException>(() => manager.AddPreset(null!));
        Assert.Throws<ArgumentNullException>(() => manager.DeletePreset(null!));

        // Presets not present in the library cannot be deleted.
        Assert.False(manager.DeletePreset(new Preset { Name = "DeFaUlT" }));
        Assert.False(manager.DeletePreset(new Preset { Name = "Default" }));

        // The default preset is editable and removable like any other preset.
        Assert.True(manager.DeletePreset(manager.Presets[0]));
        Assert.Empty(manager.Presets);
        Assert.False(manager.DeletePreset(manager.Presets.FirstOrDefault() ?? new Preset()));

        var custom = CreateCustomPreset();
        manager.AddPreset(custom);
        Assert.True(manager.DeletePreset(custom));
        Assert.False(manager.DeletePreset(custom));
        Assert.Empty(manager.Presets);
    }

    [Fact]
    public void IsProtectedPreset_AlwaysFalseForEditableLibrary()
    {
        using var temp = new TempDirectory();
        var manager = new PresetManager(temp.File("splitter_presets.xml"));

        Assert.False(manager.IsProtectedPreset("default"));
        Assert.False(manager.IsProtectedPreset("DEFAULT"));
        Assert.False(manager.IsProtectedPreset("MyGame"));
        Assert.False(manager.IsProtectedPreset(null));
    }

    [Fact]
    public void FindPreset_IsCaseInsensitiveAndReturnsNullWhenMissing()
    {
        using var temp = new TempDirectory();
        var manager = new PresetManager(temp.File("splitter_presets.xml"));
        var custom = CreateCustomPreset("MyGame");
        manager.AddPreset(custom);

        var defaultPreset = manager.FindPreset("DeFaUlT");
        Assert.NotNull(defaultPreset);
        Assert.NotSame(Preset.Default, defaultPreset);
        Assert.Equal("default", defaultPreset!.Name);
        Assert.Same(custom, manager.FindPreset("mygame"));
        Assert.Null(manager.FindPreset("missing"));
    }

    [Fact]
    public void IsPresetChanged_DefaultPresetIsTrackedLikeAnyOtherPreset()
    {
        using var temp = new TempDirectory();
        var manager = new PresetManager(temp.File("splitter_presets.xml"));
        var defaultPreset = manager.Presets[0];

        Assert.True(manager.IsPresetChanged(defaultPreset));
        manager.Save();
        Assert.False(manager.IsPresetChanged(defaultPreset));
        defaultPreset.Buttons[0].Key = InputKey.Q;
        Assert.True(manager.IsPresetChanged(defaultPreset));
    }

    [Fact]
    public void IsPresetChanged_UnknownPreset_Throws()
    {
        using var temp = new TempDirectory();
        var manager = new PresetManager(temp.File("splitter_presets.xml"));

        Assert.Throws<InvalidOperationException>(() => manager.IsPresetChanged(CreateCustomPreset("NotInCollection")));
        Assert.Throws<ArgumentNullException>(() => manager.IsPresetChanged(null!));
    }

    [Fact]
    public void IsPresetChanged_DetectsAddedSavedModifiedAndDeletedPresets()
    {
        using var temp = new TempDirectory();
        var path = temp.File("splitter_presets.xml");
        var manager = new PresetManager(path);
        var preset = CreateCustomPreset();
        manager.AddPreset(preset);

        // File does not exist yet: treated as an unsaved new preset.
        Assert.True(manager.IsPresetChanged(preset));

        manager.Save();
        Assert.False(manager.IsPresetChanged(preset));

        // Modifying any mapped control marks the preset as changed.
        preset.Buttons[0].Key = InputKey.D;
        Assert.True(manager.IsPresetChanged(preset));

        // Reverting makes it identical again.
        preset.Buttons[0].Key = InputKey.S;
        Assert.False(manager.IsPresetChanged(preset));

        // Preset present in memory but missing from disk is new.
        var second = CreateCustomPreset("Second");
        manager.AddPreset(second);
        Assert.True(manager.IsPresetChanged(second));
        manager.Save();
        Assert.False(manager.IsPresetChanged(second));

        // After the preset is removed from disk, it counts as changed.
        File.Delete(path);
        Assert.True(manager.IsPresetChanged(second));
    }

    [Fact]
    public void IsPresetChanged_MalformedFileOnDisk_TreatedAsChanged()
    {
        using var temp = new TempDirectory();
        var path = temp.File("splitter_presets.xml");
        var manager = new PresetManager(path);
        var preset = CreateCustomPreset();
        manager.AddPreset(preset);
        manager.Save();
        File.WriteAllText(path, "<broken", Encoding.Unicode);

        Assert.True(manager.IsPresetChanged(preset));
    }
}

internal sealed class TestEmulationSlot : EmulationSlot
{
    public TestEmulationSlot()
        : base(1, new FakeVirtualGamepad(1), TestDevices.CreateKeyboard(), Mouse.None, Bread.Core.Preset.Preset.Default)
    {
    }

    public TestEmulationSlot(uint slotNumber, IVirtualGamepad gamepad, Keyboard keyboard, Mouse mouse, IPreset preset)
        : base(slotNumber, gamepad, keyboard, mouse, preset)
    {
    }

    public int InvalidateChangedCount { get; private set; }

    protected override void OnSlotInvalidateChanged() => InvalidateChangedCount++;
}
