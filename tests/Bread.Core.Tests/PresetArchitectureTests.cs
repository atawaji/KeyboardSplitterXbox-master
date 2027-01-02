namespace Bread.Core.Tests;

using System.Text;
using Bread.Core.Domain;
using Bread.Core.Preset;
using Bread.Core.Services;

public class PresetArchitectureTests
{
    private static Preset CreateCustom(string name = "Custom")
    {
        var preset = new Preset { Name = name };
        preset.Buttons.Add(new PresetButton((uint)XboxButton.A, InputKey.S));
        preset.Buttons.Add(new PresetButton((uint)XboxButton.B, InputKey.D));
        preset.Triggers.Add(new PresetTrigger((uint)XboxTrigger.Left, InputKey.Q));
        preset.Axes.Add(new PresetAxis((uint)XboxAxis.X, (short)XboxAxisPosition.Max, InputKey.Right));
        preset.Dpads.Add(new PresetDpad((int)XboxDpadDirection.Up, InputKey.I));
        preset.CustomFunctions.Add(new PresetCustom((uint)XboxCustomFunction.Button_A, InputKey.Enter));
        preset.Chords.Add(new PresetChord((uint)XboxButton.X, InputKey.LeftControl, InputKey.Q));
        preset.Toggles.Add(new PresetToggle((uint)XboxButton.Start, InputKey.Tab));
        var macro = new PresetMacro(InputKey.M, isToggle: true);
        macro.Steps.Add(new PresetMacroStep(XboxCustomFunction.Button_A, 40, 10));
        preset.Macros.Add(macro);
        preset.FullRotations.Add(new PresetFullRotation(
            Bread.Core.Analog.AnalogStickId.Left,
            Bread.Core.Analog.FullRotationDirection.Clockwise,
            InputKey.R));
        return preset;
    }

    [Fact]
    public void BuiltInPreset_IsDeeplyImmutable()
    {
        Assert.True(Preset.Default.IsImmutable);
        Assert.Throws<InvalidOperationException>(() => Preset.Default.Buttons.Add(new PresetButton((uint)XboxButton.A, InputKey.S)));
        Assert.Throws<InvalidOperationException>(() => Preset.Default.Buttons[0].Key = InputKey.Q);
        Assert.Throws<InvalidOperationException>(() => Preset.Default.Name = "x");

        var motion = Preset.Default.CircularMotion;
        motion.LeftStick.Enabled = true;
        Assert.False(Preset.Default.CircularMotion.LeftStick.Enabled);

        var data = new PresetData();
        Assert.Single(data.Presets);
        Assert.NotSame(Preset.Default, data.Presets[0]);
        Assert.False(data.Presets[0].IsImmutable);
        data.Presets[0].Buttons.Clear();
        data.Presets[0].Name = "edited default";
        Assert.Equal(11, Preset.Default.Buttons.Count);
        Assert.Equal("default", Preset.Default.Name);
    }

    [Fact]
    public void DeepClone_CopiesEveryMappingWithoutSharedReferences()
    {
        var original = CreateCustom();
        var clone = original.DeepClone();

        Assert.NotSame(original, clone);
        Assert.Equal(original.Name, clone.Name);
        Assert.Equal(original.Buttons.Count, clone.Buttons.Count);
        Assert.Equal(original.Macros[0].Steps[0].HoldMilliseconds, clone.Macros[0].Steps[0].HoldMilliseconds);
        Assert.Equal(original.Chords[0].Keys, clone.Chords[0].Keys);
        Assert.Equal(original.FullRotations[0].Key, clone.FullRotations[0].Key);

        clone.Buttons[0].Key = InputKey.K;
        clone.Macros[0].Steps[0].HoldMilliseconds = 99;
        clone.CircularMotion.LeftStick.Enabled = true;

        Assert.Equal(InputKey.S, original.Buttons[0].Key);
        Assert.Equal(40, original.Macros[0].Steps[0].HoldMilliseconds);
        Assert.False(original.CircularMotion.LeftStick.Enabled);
    }

    [Fact]
    public void CopyFrom_ReplacesContentsInPlaceAndKeepsIdentity()
    {
        var target = new Preset { Name = "target" };
        target.Buttons.Add(new PresetButton((uint)XboxButton.A, InputKey.K));
        var source = CreateCustom();

        target.CopyFrom(source, copyName: false);

        Assert.Equal("target", target.Name);
        Assert.Equal(source.Buttons.Count, target.Buttons.Count);
        Assert.Equal(InputKey.Enter, target.CustomFunctions[0].Key);
        source.Buttons[0].Key = InputKey.Z;
        Assert.Equal(InputKey.S, target.Buttons[0].Key);
    }

    [Fact]
    public void Compare_ReportsChangedAddedAndRemovedMappings()
    {
        var before = CreateCustom("v1");
        var after = before.DeepClone();
        Assert.True(PresetComparer.Compare(before, after).AreEqual);

        after.Buttons[0].Key = InputKey.K;
        after.Buttons.Add(new PresetButton((uint)XboxButton.Y, InputKey.W));
        after.Macros[0].Steps[0].DelayMilliseconds = 25;
        after.SocdMode = SocdMode.LastInputWins;

        var comparison = PresetComparer.Compare(before, after);

        Assert.False(comparison.AreEqual);
        Assert.Contains(comparison.Differences, d => d.Contains("Button 4096", StringComparison.Ordinal) && d.Contains("S -> K"));
        Assert.Contains(comparison.Differences, d => d.Contains("Button 32768", StringComparison.Ordinal) && d.Contains("added"));
        Assert.Contains(comparison.Differences, d => d.Contains("SOCD mode", StringComparison.Ordinal));
        Assert.Contains(comparison.Differences, d => d.Contains("Macro M", StringComparison.Ordinal));
    }

    [Fact]
    public void Validation_SeparatesWarningsFromBlockingErrors()
    {
        var preset = new Preset { Name = "warn" };
        preset.Reset();
        preset.Buttons[0].Key = InputKey.S;

        var result = PresetValidator.ValidateDetailed(preset);

        Assert.True(result.IsValid);
        Assert.NotEmpty(result.Warnings);
        Assert.Empty(result.Errors);
        Assert.Contains(result.Warnings, w => w.Contains("unused", StringComparison.OrdinalIgnoreCase));
        Assert.Empty(PresetValidator.Validate(preset));
    }

    [Fact]
    public void Validation_FlagsInvalidMacroTimingAndConflictingChords()
    {
        var preset = CreateCustom();
        preset.Macros[0].Steps[0].HoldMilliseconds = 0;
        preset.Macros[0].Steps[0].DelayMilliseconds = -5;
        preset.Chords.Add(new PresetChord((uint)XboxButton.B, InputKey.LeftControl, InputKey.Q));

        var result = PresetValidator.ValidateDetailed(preset);

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Contains("non-positive hold", StringComparison.Ordinal));
        Assert.Contains(result.Errors, e => e.Contains("negative delay", StringComparison.Ordinal));
        Assert.Contains(result.Errors, e => e.Contains("conflicts with chord", StringComparison.Ordinal));
    }

    [Fact]
    public void Repository_SavesAtomicallyBacksUpPreviousFileAndLeavesNoTempFiles()
    {
        using var temp = new TempDirectory();
        var path = temp.File("splitter_presets.xml");
        var repository = new PresetRepository(path);
        var manager = new PresetManager(repository);
        var preset = CreateCustom();
        manager.AddPreset(preset);

        manager.Save();
        Assert.True(File.Exists(path));
        Assert.False(File.Exists(manager.BackupFilePath));

        preset.Buttons[0].Key = InputKey.K;
        manager.Save();

        Assert.True(File.Exists(manager.BackupFilePath));
        var backup = PresetData.Deserialize(manager.BackupFilePath);
        Assert.Equal(InputKey.S, Assert.Single(backup.Presets, p => p.Name == "Custom").Buttons[0].Key);
        var current = PresetData.Deserialize(path);
        Assert.Equal(InputKey.K, Assert.Single(current.Presets, p => p.Name == "Custom").Buttons[0].Key);
        Assert.Empty(Directory.GetFiles(temp.Path, "*.tmp"));
    }

    [Fact]
    public void Manager_DelegatesPersistenceToRepositoryAbstraction()
    {
        var fake = new FakePresetRepository();
        var manager = new PresetManager(fake);
        manager.AddPreset(CreateCustom());

        manager.Save();
        manager.Save(fake.PresetsFilePath + ".copy");

        Assert.Equal(1, fake.SaveCount);
        Assert.Equal(1, fake.SaveCopyCount);
        Assert.Equal("copy", fake.LastCopyPath);
    }

    [Fact]
    public void Load_RecoversFromValidBackupWhenMainFileIsCorrupt()
    {
        using var temp = new TempDirectory();
        var path = temp.File("splitter_presets.xml");
        var manager = new PresetManager(path);
        var preset = CreateCustom();
        manager.AddPreset(preset);
        manager.Save();
        preset.Buttons[0].Key = InputKey.K;
        manager.Save(); // backup now holds the S version
        File.WriteAllText(path, "<preset_data><broken", Encoding.Unicode);

        var reloaded = new PresetManager(path);
        var loaded = reloaded.Load();

        Assert.True(loaded);
        Assert.True(reloaded.LastLoadRecoveredFromBackup);
        Assert.Equal(InputKey.S, Assert.Single(reloaded.Presets, p => p.Name == "Custom").Buttons[0].Key);
    }

    [Fact]
    public void SchemaVersion_LegacyDocumentMigratesAndFutureVersionIsRejected()
    {
        using var temp = new TempDirectory();
        var legacyPath = temp.File("legacy.xml");
        File.WriteAllText(
            legacyPath,
            """
            <?xml version="1.0" encoding="utf-16"?>
            <preset_data>
              <preset name="old">
                <button id="4096">S</button>
              </preset>
            </preset_data>
            """,
            Encoding.Unicode);

        var data = PresetData.Deserialize(legacyPath);

        Assert.Equal(PresetData.CurrentSchemaVersion, data.SchemaVersion);
        Assert.Equal(InputKey.S, Assert.Single(data.Presets, p => p.Name == "old").Buttons[0].Key);

        var savedPath = temp.File("saved.xml");
        data.SerializeAtomically(savedPath);
        var text = File.ReadAllText(savedPath, Encoding.Unicode);
        Assert.Contains($"schemaVersion=\"{PresetData.CurrentSchemaVersion}\"", text);

        var futurePath = temp.File("future.xml");
        File.WriteAllText(
            futurePath,
            $"""
            <?xml version="1.0" encoding="utf-16"?>
            <preset_data schemaVersion="{PresetData.CurrentSchemaVersion + 1}">
              <preset name="newer" />
            </preset_data>
            """,
            Encoding.Unicode);
        Assert.Throws<InvalidOperationException>(() => PresetData.Deserialize(futurePath));
    }

    [Fact]
    public void Manager_ResetPresetRevertsToSavedCopyAndRejectsUnsaved()
    {
        using var temp = new TempDirectory();
        var manager = new PresetManager(temp.File("splitter_presets.xml"));
        var preset = CreateCustom();
        manager.AddPreset(preset);

        Assert.False(manager.ResetPreset(preset, out var error));
        Assert.Contains("no saved copy", error, StringComparison.OrdinalIgnoreCase);

        manager.Save();
        preset.Buttons[0].Key = InputKey.K;
        Assert.True(manager.IsPresetChanged(preset));

        Assert.True(manager.ResetPreset(preset, out error));
        Assert.Null(error);
        Assert.Equal(InputKey.S, preset.Buttons[0].Key);
        Assert.False(manager.IsPresetChanged(preset));

        // The seeded default is an ordinary editable preset and can be reset like any other.
        var defaultPreset = manager.Presets.Single(p => p.Name == "default");
        defaultPreset.Buttons[0].Key = InputKey.F12;
        Assert.True(manager.ResetPreset(defaultPreset, out error));
        Assert.Null(error);
        Assert.Equal(InputKey.G, defaultPreset.Buttons[0].Key);
    }

    [Fact]
    public void JsonExchange_RoundTripsDocumentAndAcceptsLegacySinglePresetAndNumericEnums()
    {
        var original = CreateCustom("Exchange");

        var json = PresetExchange.ExportPreset(original);
        Assert.Contains("\"format\": \"bread-preset\"", json);
        Assert.Contains("\"schemaVersion\": 1", json);

        var imported = PresetExchange.Import(json, "exchange.json");
        var preset = Assert.Single(imported.Presets);
        Assert.Equal("Exchange", preset.Name);
        Assert.Equal(InputKey.S, preset.Buttons[0].Key);
        Assert.Equal(InputKey.LeftControl, preset.Chords[0].GetKeys()[0]);
        Assert.Equal(40, preset.Macros[0].Steps[0].HoldMilliseconds);

        // Legacy single-preset JSON still imports.
        var single = PresetJsonSerializer.ToJson(original);
        Assert.Equal("Exchange", Assert.Single(PresetExchange.Import(single).Presets).Name);

        // Numeric enum values are preserved.
        var numeric = $$"""{"name":"numeric","buttons":[{"button":4096,"key":{{(int)InputKey.S}}}],"chords":[]}""";
        var numericPreset = Assert.Single(PresetExchange.Import(numeric).Presets);
        Assert.Equal(InputKey.S, numericPreset.Buttons[0].Key);

        var future = """{"format":"bread-preset","schemaVersion":99,"presets":[]}""";
        Assert.Throws<InvalidDataException>(() => PresetExchange.Import(future));
    }

    [Fact]
    public void Exchange_ImportsLegacyUtf16XmlAndStandalonePresetXml()
    {
        using var temp = new TempDirectory();
        var legacyPath = temp.File("legacy_splitter_presets.xml");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "legacy_splitter_presets.xml"), legacyPath);

        var imported = PresetExchange.ImportFile(legacyPath);

        Assert.Equal("xml", imported.Format);
        Assert.Equal(new[] { "default", "DEFAULT", "MyGame" }, imported.Presets.Select(p => p.Name).ToArray());
        var preset = Assert.Single(imported.Presets, p => p.Name == "MyGame");
        Assert.Contains(preset.Buttons, b => b.Button == (uint)XboxButton.A && b.Key == InputKey.S);
        Assert.Contains(preset.Axes, a => a.Axis == (uint)XboxAxis.X && a.Value == (short)XboxAxisPosition.Min && a.Key == InputKey.Left);

        var standalone = CreateCustom("standalone").ToXml();
        Assert.Equal("standalone", Assert.Single(PresetExchange.Import(standalone).Presets).Name);
    }

    private sealed class FakePresetRepository : IPresetRepository
    {
        public string PresetsFilePath => "memory.xml";

        public string BackupFilePath => "memory_backup.xml";

        public int SaveCount { get; private set; }

        public int SaveCopyCount { get; private set; }

        public string? LastCopyPath { get; private set; }

        public PresetData Load() => new();

        public void Save(PresetData data) => SaveCount++;

        public void SaveCopy(PresetData data, string filePath)
        {
            SaveCopyCount++;
            LastCopyPath = filePath.Contains("copy", StringComparison.Ordinal) ? "copy" : filePath;
        }

        public bool TryCreateBackup() => false;

        public bool TryLoadBackup(out PresetData? data)
        {
            data = null;
            return false;
        }
    }
}
