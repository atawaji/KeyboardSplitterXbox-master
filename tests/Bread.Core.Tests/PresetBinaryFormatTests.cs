namespace Bread.Core.Tests;

using System.Text;
using Bread.Core.Analog;
using Bread.Core.Domain;
using Bread.Core.Preset;
using Bread.Core.Services;

public class PresetBinaryFormatTests
{
    private static Preset CreateRichPreset(string name = "Rich")
    {
        var preset = new Preset
        {
            Name = name,
            SocdMode = SocdMode.LastInputWins,
        };
        preset.Buttons.Add(new PresetButton((uint)XboxButton.A, InputKey.Z));
        preset.Buttons.Add(new PresetButton((uint)XboxButton.Start, InputKey.G));
        preset.Triggers.Add(new PresetTrigger((uint)XboxTrigger.Left, InputKey.Tab));
        preset.Axes.Add(new PresetAxis((uint)XboxAxis.Rx, (short)XboxAxisPosition.Max, InputKey.RightAlt));
        preset.Dpads.Add(new PresetDpad((int)XboxDpadDirection.Up, InputKey.Numpad8));
        preset.CustomFunctions.Add(new PresetCustom((uint)XboxCustomFunction.Button_A, InputKey.Enter));
        preset.Chords.Add(new PresetChord((uint)XboxButton.X, InputKey.LeftControl, InputKey.Q));
        preset.Toggles.Add(new PresetToggle((uint)XboxButton.Y, InputKey.T));
        var macro = new PresetMacro(InputKey.M, isToggle: true);
        macro.Steps.Add(new PresetMacroStep(XboxCustomFunction.Button_A, 40, 10));
        macro.Steps.Add(new PresetMacroStep(XboxCustomFunction.Button_B, 75, 0));
        preset.Macros.Add(macro);
        preset.FullRotations.Add(new PresetFullRotation(
            AnalogStickId.Left,
            FullRotationDirection.CounterClockwise,
            InputKey.R));
        preset.CircularMotion.LeftStick.Enabled = true;
        preset.CircularMotion.LeftStick.Direction = CircularDirection.Clockwise;
        preset.CircularMotion.LeftStick.DurationMode = CircularDurationMode.AngularSpeed;
        preset.CircularMotion.LeftStick.HalfTurnDurationMs = 180.5;
        preset.CircularMotion.LeftStick.AngularSpeedDegreesPerSecond = 1234.5;
        preset.CircularMotion.LeftStick.Easing = CircularEasingKind.Custom;
        preset.CircularMotion.LeftStick.CustomAcceleration = 0.21;
        preset.CircularMotion.LeftStick.CustomDeceleration = 0.32;
        preset.CircularMotion.LeftStick.InterruptionPolicy = CircularInterruptionPolicy.Queue;
        preset.CircularMotion.LeftStick.QueueCapacity = 7;
        preset.CircularMotion.LeftStick.EnableKey = InputKey.F;
        preset.CircularMotion.LeftStick.EnableKeyMode = CircularEnableMode.Toggle;
        preset.CircularMotion.RightStick.Enabled = true;
        preset.CircularMotion.RightStick.Direction = CircularDirection.CounterClockwise;
        preset.CircularMotion.RightStick.Easing = CircularEasingKind.EaseInOut;
        return preset;
    }

    [Fact]
    public void Binary_BeginsWithMagicHeaderAndRoundTripsEveryField()
    {
        var data = new PresetData();
        data.Presets.Add(CreateRichPreset());

        var bytes = PresetBinarySerializer.Serialize(data);

        Assert.True(PresetBinarySerializer.HasMagic(bytes));
        Assert.Equal("BRDCTRL\0", Encoding.ASCII.GetString(bytes, 0, 8));

        var restored = PresetBinarySerializer.Deserialize(bytes);
        Assert.Equal(2, restored.Presets.Count);
        var preset = restored.Presets.Single(p => p.Name == "Rich");
        var original = data.Presets.Single(p => p.Name == "Rich");
        Assert.True(PresetComparer.Compare(original, preset).AreEqual);
        Assert.Equal(SocdMode.LastInputWins, preset.SocdMode);
        Assert.Equal(InputKey.Z, preset.Buttons.Single(b => b.Button == (uint)XboxButton.A).Key);
        Assert.Equal(InputKey.Enter, preset.CustomFunctions.Single().Key);

        var left = preset.CircularMotion.LeftStick;
        Assert.True(left.Enabled);
        Assert.Equal(CircularDirection.Clockwise, left.Direction);
        Assert.Equal(CircularDurationMode.AngularSpeed, left.DurationMode);
        Assert.Equal(180.5, left.HalfTurnDurationMs);
        Assert.Equal(1234.5, left.AngularSpeedDegreesPerSecond);
        Assert.Equal(CircularEasingKind.Custom, left.Easing);
        Assert.Equal(0.21, left.CustomAcceleration);
        Assert.Equal(0.32, left.CustomDeceleration);
        Assert.Equal(CircularInterruptionPolicy.Queue, left.InterruptionPolicy);
        Assert.Equal(7, left.QueueCapacity);
        Assert.Equal(InputKey.F, left.EnableKey);
        Assert.Equal(CircularEnableMode.Toggle, left.EnableKeyMode);
        Assert.Equal(CircularDirection.CounterClockwise, preset.CircularMotion.RightStick.Direction);
        Assert.Equal(CircularEasingKind.EaseInOut, preset.CircularMotion.RightStick.Easing);

        var chord = Assert.Single(preset.Chords);
        Assert.Equal((uint)XboxButton.X, chord.Button);
        Assert.Equal(new[] { InputKey.LeftControl, InputKey.Q }, chord.GetKeys());
        var macro = Assert.Single(preset.Macros);
        Assert.Equal(InputKey.M, macro.Key);
        Assert.True(macro.IsToggle);
        Assert.Equal(2, macro.Steps.Count);
        Assert.Equal(40, macro.Steps[0].HoldMilliseconds);
        Assert.Equal(10, macro.Steps[0].DelayMilliseconds);
        var rotation = Assert.Single(preset.FullRotations);
        Assert.Equal(AnalogStickId.Left, rotation.Stick);
        Assert.Equal(FullRotationDirection.CounterClockwise, rotation.Direction);
        Assert.Equal(InputKey.R, rotation.Key);
    }

    [Fact]
    public void Binary_RejectsCorruptChecksumTruncationMagicAndFutureVersions()
    {
        var data = new PresetData();
        var bytes = PresetBinarySerializer.Serialize(data);

        var tampered = (byte[])bytes.Clone();
        tampered[^1] ^= 0xFF;
        Assert.Throws<InvalidDataException>(() => PresetBinarySerializer.Deserialize(tampered));

        Assert.Throws<InvalidDataException>(() => PresetBinarySerializer.Deserialize(bytes[..^1]));
        Assert.Throws<InvalidDataException>(() => PresetBinarySerializer.Deserialize(new byte[] { 1, 2, 3, 4 }));

        var futureFormat = (byte[])bytes.Clone();
        BitConverter.GetBytes(PresetBinarySerializer.CurrentFormatVersion + 1).CopyTo(futureFormat, 8);
        Assert.Throws<InvalidDataException>(() => PresetBinarySerializer.Deserialize(futureFormat));

        var futureSchema = (byte[])bytes.Clone();
        BitConverter.GetBytes(PresetData.CurrentSchemaVersion + 1).CopyTo(futureSchema, 12);
        Assert.Throws<InvalidDataException>(() => PresetBinarySerializer.Deserialize(futureSchema));

        var trailing = bytes.Concat(new byte[] { 0 }).ToArray();
        Assert.Throws<InvalidDataException>(() => PresetBinarySerializer.Deserialize(trailing));
    }

    [Fact]
    public void PresetData_BinaryFileIsDetectedByNameAndMagicAndWritesAtomically()
    {
        using var temp = new TempDirectory();
        var path = temp.File("library.breadctrl");
        var data = new PresetData();
        var editedDefault = data.Presets[0];
        editedDefault.Buttons[0].Key = InputKey.F12;
        data.Presets.Add(CreateRichPreset("Second"));

        data.SerializeAtomically(path);

        Assert.True(PresetBinarySerializer.HasMagic(File.ReadAllBytes(path)));
        Assert.Empty(Directory.GetFiles(temp.Path, "*.tmp"));
        var reloaded = PresetData.Deserialize(path);
        Assert.Equal(2, reloaded.Presets.Count);
        Assert.Equal(InputKey.F12, reloaded.Presets[0].Buttons[0].Key);
        Assert.Equal("Second", reloaded.Presets[1].Name);
    }

    [Fact]
    public void PresetData_BinaryLoadSeedsDefaultOnlyWhenMissing()
    {
        using var temp = new TempDirectory();
        var path = temp.File("seed.breadctrl");
        var data = new PresetData { Presets = new System.Collections.ObjectModel.ObservableCollection<Preset>() };
        data.Presets.Add(CreateRichPreset("Only"));
        data.Serialize(path);

        var loaded = PresetData.Deserialize(path);

        Assert.Equal(2, loaded.Presets.Count);
        Assert.Equal("default", loaded.Presets[0].Name);
        Assert.False(loaded.Presets[0].IsImmutable);
        Assert.Equal("Only", loaded.Presets[1].Name);
    }

    [Fact]
    public void Exchange_ExportsAndImportsNativeBinaryFiles()
    {
        using var temp = new TempDirectory();
        var source = CreateRichPreset("ExchangeBinary");
        var path = temp.File("exchange.breadctrl");

        PresetExchange.ExportFile(source, path);

        Assert.True(PresetBinarySerializer.HasMagic(File.ReadAllBytes(path)));
        var imported = PresetExchange.ImportFile(path);
        Assert.Equal("breadctrl", imported.Format);
        Assert.Equal(PresetData.CurrentSchemaVersion, imported.SchemaVersion);
        var preset = Assert.Single(imported.Presets);
        Assert.Equal("ExchangeBinary", preset.Name);
        Assert.True(PresetComparer.Compare(source, preset).AreEqual);

        Assert.Throws<InvalidOperationException>(() => PresetExchange.Import("BRDCTRL", path));
        Assert.Throws<ArgumentNullException>(() => PresetExchange.ImportBinary(null!));
    }

    [Fact]
    public void Exchange_ExportsLegacyXmlWhenRequestedByExtension()
    {
        using var temp = new TempDirectory();
        var source = CreateRichPreset("ExchangeXml");
        var path = temp.File("exchange.xml");

        PresetExchange.ExportFile(source, path);

        var bytes = File.ReadAllBytes(path);
        Assert.Equal(0xFF, bytes[0]);
        Assert.Equal(0xFE, bytes[1]);
        var imported = PresetExchange.ImportFile(path);
        Assert.Equal("xml", imported.Format);
        Assert.Equal("ExchangeXml", Assert.Single(imported.Presets).Name);
    }

    [Fact]
    public void Manager_MigratesLegacyXmlLibraryToBreadctrlAndKeepsXmlFile()
    {
        using var temp = new TempDirectory();
        var legacyPath = temp.File(PresetManager.LegacyPresetsFileName);
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "legacy_splitter_presets.xml"), legacyPath);
        var legacyBytes = File.ReadAllBytes(legacyPath);
        var manager = new PresetManager(temp.File(PresetManager.PresetsFileName));

        var loaded = manager.Load();

        Assert.True(loaded);
        Assert.Equal(3, manager.Presets.Count);
        Assert.Equal(new[] { "default", "DEFAULT", "MyGame" }, manager.Presets.Select(p => p.Name).ToArray());
        var targetPath = temp.File(PresetManager.PresetsFileName);
        Assert.True(File.Exists(targetPath));
        Assert.True(PresetBinarySerializer.HasMagic(File.ReadAllBytes(targetPath)));
        Assert.Equal(legacyBytes, File.ReadAllBytes(legacyPath));

        var secondManager = new PresetManager(targetPath);
        Assert.True(secondManager.Load());
        Assert.Equal(3, secondManager.Presets.Count);
        Assert.Equal("MyGame", secondManager.Presets[2].Name);
    }

    [Fact]
    public void Repository_SavesBreadctrlAndBacksUpWithMatchingExtension()
    {
        using var temp = new TempDirectory();
        var path = temp.File(PresetManager.PresetsFileName);
        var repository = new PresetRepository(path);
        var manager = new PresetManager(repository);
        var custom = CreateRichPreset("Custom");
        manager.AddPreset(custom);

        manager.Save();

        Assert.Equal(temp.File(PresetManager.BackupFileName), manager.BackupFilePath);
        Assert.True(PresetBinarySerializer.HasMagic(File.ReadAllBytes(path)));
        Assert.False(File.Exists(manager.BackupFilePath));

        custom.Buttons[0].Key = InputKey.F1;
        manager.Save();

        Assert.True(File.Exists(manager.BackupFilePath));
        Assert.True(PresetBinarySerializer.HasMagic(File.ReadAllBytes(manager.BackupFilePath)));
        var backup = PresetData.Deserialize(manager.BackupFilePath);
        Assert.Equal(InputKey.Z, backup.Presets.Single(p => p.Name == "Custom").Buttons[0].Key);
        var current = PresetData.Deserialize(path);
        Assert.Equal(InputKey.F1, current.Presets.Single(p => p.Name == "Custom").Buttons[0].Key);
        Assert.Empty(Directory.GetFiles(temp.Path, "*.tmp"));
    }
}
