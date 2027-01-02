namespace Bread.Core.Tests;

using System.Text;
using Bread.Core.Domain;
using Bread.Core.Preset;

public class PresetDataTests
{
    private static string FixturePath(string name) =>
        Path.Combine(AppContext.BaseDirectory, "Fixtures", name);

    [Fact]
    public void Deserialize_LegacyFixture_ParsesAllElementKindsAndPreservesSavedDefaults()
    {
        var data = PresetData.Deserialize(FixturePath("legacy_splitter_presets.xml"));

        Assert.Equal(3, data.Presets.Count);
        Assert.Equal("default", data.Presets[0].Name);
        Assert.Equal("DEFAULT", data.Presets[1].Name);
        Assert.Equal("MyGame", data.Presets[2].Name);
        Assert.Contains(data.Presets[0].Buttons, x => x.Button == (uint)XboxButton.A && x.Key == InputKey.A);
        Assert.Contains(data.Presets[1].Buttons, x => x.Button == (uint)XboxButton.A && x.Key == InputKey.B);

        var myGame = data.Presets[2];
        Assert.Equal(2, myGame.Buttons.Count);
        Assert.Contains(myGame.Buttons, x => x.Button == (uint)XboxButton.Start && x.Key == InputKey.Escape);
        Assert.Contains(myGame.Buttons, x => x.Button == (uint)XboxButton.A && x.Key == InputKey.S);

        Assert.Equal(2, myGame.Triggers.Count);
        Assert.Contains(myGame.Triggers, x => x.Trigger == (uint)XboxTrigger.Left && x.Key == InputKey.Q);
        Assert.Contains(myGame.Triggers, x => x.Trigger == (uint)XboxTrigger.Right && x.Key == InputKey.E);

        Assert.Equal(8, myGame.Axes.Count);
        Assert.Contains(myGame.Axes, x => x.Axis == (uint)XboxAxis.X && x.Value == (short)XboxAxisPosition.Min && x.Key == InputKey.Left);
        Assert.Contains(myGame.Axes, x => x.Axis == (uint)XboxAxis.X && x.Value == (short)XboxAxisPosition.Max && x.Key == InputKey.Right);
        Assert.Contains(myGame.Axes, x => x.Axis == (uint)XboxAxis.Rx && x.Value == (short)XboxAxisPosition.Min && x.Key == InputKey.Numpad4);
        Assert.Contains(myGame.Axes, x => x.Axis == (uint)XboxAxis.Ry && x.Value == (short)XboxAxisPosition.Max && x.Key == InputKey.Numpad8);

        Assert.Equal(4, myGame.Dpads.Count);
        Assert.Contains(myGame.Dpads, x => x.Direction == (int)XboxDpadDirection.Up && x.Key == InputKey.I);
        Assert.Contains(myGame.Dpads, x => x.Direction == (int)XboxDpadDirection.Down && x.Key == InputKey.K);
        Assert.Contains(myGame.Dpads, x => x.Direction == (int)XboxDpadDirection.Left && x.Key == InputKey.J);
        Assert.Contains(myGame.Dpads, x => x.Direction == (int)XboxDpadDirection.Right && x.Key == InputKey.L);

        Assert.Equal(4, myGame.CustomFunctions.Count);
        Assert.Contains(myGame.CustomFunctions, x => x.Function == (uint)XboxCustomFunction.Button_A && x.Key == InputKey.Enter);
        Assert.Contains(myGame.CustomFunctions, x => x.Function == (uint)XboxCustomFunction.Left_Trigger && x.Key == InputKey.F);
        Assert.Contains(myGame.CustomFunctions, x => x.Function == (uint)XboxCustomFunction.Axis_X_Min && x.Key == InputKey.G);
        Assert.Contains(myGame.CustomFunctions, x => x.Function == (uint)XboxCustomFunction.Dpad_Up && x.Key == InputKey.T);

        // Saved default presets are ordinary editable presets and are never replaced or filtered.
        Assert.NotSame(Preset.Default, data.Presets[0]);
        Assert.False(data.Presets[0].IsImmutable);
        data.Presets[0].Buttons.Add(new PresetButton((uint)XboxButton.Start, InputKey.G));
        Assert.Single(data.Presets[0].Buttons, x => x.Button == (uint)XboxButton.Start && x.Key == InputKey.G);
    }

    [Fact]
    public void Serialize_WritesUtf16WithXsiAndXsdNamespacesAndPersistsDefaultPreset()
    {
        using var temp = new TempDirectory();
        var path = temp.File("splitter_presets.xml");

        var data = new PresetData();
        var custom = new Preset { Name = "MyGame" };
        custom.Reset();
        custom.Buttons[0].Key = InputKey.Q;
        custom.Axes[0].Key = InputKey.Left;
        custom.Dpads[0].Key = InputKey.I;
        custom.Triggers[0].Key = InputKey.E;
        custom.CustomFunctions.Add(new PresetCustom((uint)XboxCustomFunction.Button_Guide, InputKey.G));
        data.Presets.Add(custom);

        // Every preset, including the editable default, is persisted.
        data.Serialize(path);

        var bytes = File.ReadAllBytes(path);
        Assert.Equal(0xFF, bytes[0]);
        Assert.Equal(0xFE, bytes[1]);

        var text = Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        Assert.Contains("xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\"", text);
        Assert.Contains("xmlns:xsd=\"http://www.w3.org/2001/XMLSchema\"", text);
        Assert.Contains("<preset name=\"MyGame\">", text);
        Assert.Contains("<button id=\"16\">Q</button>", text);
        Assert.Contains("<axis id=\"1\" value=\"-32768\">Left</axis>", text);
        Assert.Contains("<trigger id=\"65536\">E</trigger>", text);
        Assert.Contains("<dpad direction=\"1\">I</dpad>", text);
        Assert.Contains("<custom function=\"1024\">G</custom>", text);
        Assert.Contains("name=\"default\"", text, StringComparison.OrdinalIgnoreCase);

        var reloaded = PresetData.Deserialize(path);
        Assert.Equal(2, reloaded.Presets.Count);
        Assert.Equal("default", reloaded.Presets[0].Name);
        Assert.Equal("MyGame", reloaded.Presets[1].Name);
        Assert.Equal(InputKey.Q, reloaded.Presets[1].Buttons[0].Key);
        Assert.Equal((uint)XboxCustomFunction.Button_Guide, reloaded.Presets[1].CustomFunctions[0].Function);
        Assert.Equal(InputKey.G, reloaded.Presets[0].Buttons.Single(b => b.Button == (uint)XboxButton.Start).Key);
    }

    [Fact]
    public void Deserialize_UnknownNode_Throws()
    {
        using var temp = new TempDirectory();
        var path = temp.File("bad.xml");
        File.WriteAllText(
            path,
            """
            <?xml version="1.0" encoding="utf-16"?>
            <preset_data>
              <preset name="x">
                <unknown id="1">A</unknown>
              </preset>
            </preset_data>
            """,
            Encoding.Unicode);

        Assert.Throws<InvalidOperationException>(() => PresetData.Deserialize(path));
    }

    [Fact]
    public void Deserialize_UnknownRootElement_Throws()
    {
        using var temp = new TempDirectory();
        var path = temp.File("bad-root.xml");
        File.WriteAllText(path, "<not_preset_data />", Encoding.Unicode);

        Assert.Throws<InvalidOperationException>(() => PresetData.Deserialize(path));
    }

    [Fact]
    public void Deserialize_MalformedXml_Throws()
    {
        using var temp = new TempDirectory();
        var path = temp.File("broken.xml");
        File.WriteAllText(path, "<preset_data><preset name=\"x\">", Encoding.Unicode);

        Assert.ThrowsAny<Exception>(() => PresetData.Deserialize(path));
    }

    [Fact]
    public void Deserialize_Dtd_IsProhibited()
    {
        using var temp = new TempDirectory();
        var path = temp.File("dtd.xml");
        File.WriteAllText(
            path,
            """
            <?xml version="1.0" encoding="utf-16"?>
            <!DOCTYPE preset_data [<!ENTITY xxe "boom">]>
            <preset_data><preset name="&xxe;" /></preset_data>
            """,
            Encoding.Unicode);

        var exception = Assert.Throws<InvalidOperationException>(() => PresetData.Deserialize(path));
        Assert.IsType<System.Xml.XmlException>(exception.InnerException);
    }

    [Fact]
    public void Deserialize_MissingFile_ThrowsFileNotFound()
    {
        using var temp = new TempDirectory();
        Assert.Throws<FileNotFoundException>(() => PresetData.Deserialize(temp.File("missing.xml")));
    }

    [Fact]
    public void Constructor_SeedsAnIndependentEditableDefaultPreset()
    {
        var data = new PresetData();

        Assert.Single(data.Presets);
        Assert.NotSame(Preset.Default, data.Presets[0]);
        Assert.False(data.Presets[0].IsImmutable);
        Assert.Equal("default", data.Presets[0].Name);

        var seeded = data.Presets[0];
        seeded.Buttons[0].Key = InputKey.Q;
        Assert.Equal(InputKey.G, Preset.Default.Buttons[0].Key);
        Assert.True(Preset.Default.IsImmutable);
    }
}

public class PresetTests
{
    [Fact]
    public void DefaultPreset_MatchesDefaultPspBindings()
    {
        var preset = Preset.Default;

        Assert.Equal("default", preset.Name);
        Assert.Equal(11, preset.Buttons.Count);
        Assert.Contains(preset.Buttons, x => x.Button == (uint)XboxButton.Start && x.Key == InputKey.G);
        Assert.Contains(preset.Buttons, x => x.Button == (uint)XboxButton.Back && x.Key == InputKey.J);
        Assert.Contains(preset.Buttons, x => x.Button == (uint)XboxButton.LeftThumb && x.Key == InputKey.N);
        Assert.Contains(preset.Buttons, x => x.Button == (uint)XboxButton.RightThumb && x.Key == InputKey.M);
        Assert.Contains(preset.Buttons, x => x.Button == (uint)XboxButton.LeftBumper && x.Key == InputKey.Q);
        Assert.Contains(preset.Buttons, x => x.Button == (uint)XboxButton.RightBumper && x.Key == InputKey.E);
        Assert.Contains(preset.Buttons, x => x.Button == (uint)XboxButton.Guide && x.Key == InputKey.B);
        Assert.Contains(preset.Buttons, x => x.Button == (uint)XboxButton.A && x.Key == InputKey.Z);
        Assert.Contains(preset.Buttons, x => x.Button == (uint)XboxButton.B && x.Key == InputKey.X);
        Assert.Contains(preset.Buttons, x => x.Button == (uint)XboxButton.X && x.Key == InputKey.A);
        Assert.Contains(preset.Buttons, x => x.Button == (uint)XboxButton.Y && x.Key == InputKey.S);

        Assert.Equal(2, preset.Triggers.Count);
        Assert.Contains(preset.Triggers, x => x.Trigger == (uint)XboxTrigger.Left && x.Key == InputKey.Tab);
        Assert.Contains(preset.Triggers, x => x.Trigger == (uint)XboxTrigger.Right && x.Key == InputKey.R);

        Assert.Equal(8, preset.Axes.Count);
        Assert.Contains(preset.Axes, x => x.Axis == (uint)XboxAxis.X && x.Value == (short)XboxAxisPosition.Min && x.Key == InputKey.Left);
        Assert.Contains(preset.Axes, x => x.Axis == (uint)XboxAxis.X && x.Value == (short)XboxAxisPosition.Max && x.Key == InputKey.Right);
        Assert.Contains(preset.Axes, x => x.Axis == (uint)XboxAxis.Y && x.Value == (short)XboxAxisPosition.Min && x.Key == InputKey.Down);
        Assert.Contains(preset.Axes, x => x.Axis == (uint)XboxAxis.Y && x.Value == (short)XboxAxisPosition.Max && x.Key == InputKey.Up);
        Assert.Contains(preset.Axes, x => x.Axis == (uint)XboxAxis.Rx && x.Value == (short)XboxAxisPosition.Min && x.Key == InputKey.C);
        Assert.Contains(preset.Axes, x => x.Axis == (uint)XboxAxis.Rx && x.Value == (short)XboxAxisPosition.Max && x.Key == InputKey.RightAlt);
        Assert.Contains(preset.Axes, x => x.Axis == (uint)XboxAxis.Ry && x.Value == (short)XboxAxisPosition.Min && x.Key == InputKey.V);
        Assert.Contains(preset.Axes, x => x.Axis == (uint)XboxAxis.Ry && x.Value == (short)XboxAxisPosition.Max && x.Key == InputKey.F);

        Assert.Equal(4, preset.Dpads.Count);
        Assert.Contains(preset.Dpads, x => x.Direction == (int)XboxDpadDirection.Up && x.Key == InputKey.Numpad8);
        Assert.Contains(preset.Dpads, x => x.Direction == (int)XboxDpadDirection.Down && x.Key == InputKey.Numpad2);
        Assert.Contains(preset.Dpads, x => x.Direction == (int)XboxDpadDirection.Left && x.Key == InputKey.Numpad4);
        Assert.Contains(preset.Dpads, x => x.Direction == (int)XboxDpadDirection.Right && x.Key == InputKey.Numpad6);

        Assert.Single(preset.CustomFunctions);
        Assert.Equal((uint)XboxCustomFunction.Button_A, preset.CustomFunctions[0].Function);
        Assert.Equal(InputKey.Enter, preset.CustomFunctions[0].Key);
    }

    [Fact]
    public void Reset_EmptiesMappingsAndPopulatesAllControlsWithNone()
    {
        var preset = new Preset { Name = "X" };
        preset.Buttons.Add(new PresetButton((uint)XboxButton.A, InputKey.S));
        preset.Triggers.Add(new PresetTrigger((uint)XboxTrigger.Left, InputKey.Q));
        preset.Axes.Add(new PresetAxis((uint)XboxAxis.X, (short)XboxAxisPosition.Max, InputKey.Right));
        preset.Dpads.Add(new PresetDpad((int)XboxDpadDirection.Up, InputKey.I));
        preset.CustomFunctions.Add(new PresetCustom((uint)XboxCustomFunction.Button_A, InputKey.Enter));

        preset.Reset();

        Assert.Equal(11, preset.Buttons.Count);
        Assert.Equal(2, preset.Triggers.Count);
        Assert.Equal(8, preset.Axes.Count);
        Assert.Equal(4, preset.Dpads.Count);
        Assert.Empty(preset.CustomFunctions);
        Assert.All(preset.Buttons, x => Assert.Equal(InputKey.None, x.Key));
        Assert.All(preset.Triggers, x => Assert.Equal(InputKey.None, x.Key));
        Assert.All(preset.Axes, x => Assert.Equal(InputKey.None, x.Key));
        Assert.All(preset.Dpads, x => Assert.Equal(InputKey.None, x.Key));
        Assert.Equal("X", preset.Name);
        Assert.Equal(4, preset.Axes.Count(x => x.Value == (short)XboxAxisPosition.Min));
        Assert.Equal(4, preset.Axes.Count(x => x.Value == (short)XboxAxisPosition.Max));
        Assert.DoesNotContain(preset.Dpads, x => x.Direction == (int)XboxDpadDirection.Off);
    }

    [Fact]
    public void FilterByKey_ReturnsOnlyEventsBoundToThatKeyAndKeepsName()
    {
        var preset = new Preset { Name = "p" };
        preset.Buttons.Add(new PresetButton((uint)XboxButton.A, InputKey.S));
        preset.Buttons.Add(new PresetButton((uint)XboxButton.B, InputKey.D));
        preset.Triggers.Add(new PresetTrigger((uint)XboxTrigger.Left, InputKey.S));
        preset.Axes.Add(new PresetAxis((uint)XboxAxis.X, (short)XboxAxisPosition.Max, InputKey.S));
        preset.Dpads.Add(new PresetDpad((int)XboxDpadDirection.Up, InputKey.S));
        preset.Dpads.Add(new PresetDpad((int)XboxDpadDirection.Down, InputKey.K));
        preset.CustomFunctions.Add(new PresetCustom((uint)XboxCustomFunction.Button_A, InputKey.S));
        preset.CustomFunctions.Add(new PresetCustom((uint)XboxCustomFunction.Button_B, InputKey.D));

        var filtered = preset.FilterByKey(InputKey.S);

        Assert.Equal("p", filtered.Name);
        Assert.Single(filtered.Buttons);
        Assert.Equal((uint)XboxButton.A, filtered.Buttons[0].Button);
        Assert.Single(filtered.Triggers);
        Assert.Single(filtered.Axes);
        Assert.Single(filtered.Dpads);
        Assert.Equal((int)XboxDpadDirection.Up, filtered.Dpads[0].Direction);
        Assert.Single(filtered.CustomFunctions);
        Assert.Equal((uint)XboxCustomFunction.Button_A, filtered.CustomFunctions[0].Function);

        var empty = preset.FilterByKey(InputKey.F12);
        Assert.Empty(empty.Buttons);
        Assert.Empty(empty.Triggers);
        Assert.Empty(empty.Axes);
        Assert.Empty(empty.Dpads);
        Assert.Empty(empty.CustomFunctions);
    }

    [Fact]
    public void GetKeys_Button_IncludesDirectAndCustomBindings()
    {
        var preset = new Preset { Name = "p" };
        preset.Buttons.Add(new PresetButton((uint)XboxButton.A, InputKey.S));
        preset.Buttons.Add(new PresetButton((uint)XboxButton.A, InputKey.F));
        preset.Buttons.Add(new PresetButton((uint)XboxButton.B, InputKey.D));
        preset.CustomFunctions.Add(new PresetCustom((uint)XboxCustomFunction.Button_A, InputKey.Enter));
        preset.CustomFunctions.Add(new PresetCustom((uint)XboxCustomFunction.Button_B, InputKey.Escape));

        // Equality is by value, not by reference: a different PresetButton instance must match.
        var keys = preset.GetKeys(new PresetButton((uint)XboxButton.A, InputKey.None));

        Assert.Equal(new[] { InputKey.S, InputKey.F, InputKey.Enter }, keys);
        Assert.Throws<ArgumentNullException>(() => preset.GetKeys((PresetButton)null!));
    }

    [Fact]
    public void GetKeys_Trigger_IncludesDirectAndCustomBindings()
    {
        var preset = new Preset { Name = "p" };
        preset.Triggers.Add(new PresetTrigger((uint)XboxTrigger.Left, InputKey.Q));
        preset.CustomFunctions.Add(new PresetCustom((uint)XboxCustomFunction.Left_Trigger, InputKey.F));
        preset.CustomFunctions.Add(new PresetCustom((uint)XboxCustomFunction.Right_Trigger, InputKey.G));

        Assert.Equal(
            new[] { InputKey.Q, InputKey.F },
            preset.GetKeys(new PresetTrigger((uint)XboxTrigger.Left, InputKey.None)));
        Assert.Equal(new[] { InputKey.G }, preset.GetKeys(new PresetTrigger((uint)XboxTrigger.Right, InputKey.None)));

        Assert.Throws<ArgumentNullException>(() => preset.GetKeys((PresetTrigger)null!));
    }

    [Fact]
    public void GetKeys_Axis_MatchesAxisAndValueAndCustomBindings()
    {
        var preset = new Preset { Name = "p" };
        preset.Axes.Add(new PresetAxis((uint)XboxAxis.X, (short)XboxAxisPosition.Min, InputKey.Left));
        preset.Axes.Add(new PresetAxis((uint)XboxAxis.X, (short)XboxAxisPosition.Max, InputKey.Right));
        preset.CustomFunctions.Add(new PresetCustom((uint)XboxCustomFunction.Axis_X_Min, InputKey.A));
        preset.CustomFunctions.Add(new PresetCustom((uint)XboxCustomFunction.Axis_X_Max, InputKey.D));

        Assert.Equal(
            new[] { InputKey.Left, InputKey.A },
            preset.GetKeys(new PresetAxis((uint)XboxAxis.X, (short)XboxAxisPosition.Min, InputKey.None)));
        Assert.Equal(
            new[] { InputKey.Right, InputKey.D },
            preset.GetKeys(new PresetAxis((uint)XboxAxis.X, (short)XboxAxisPosition.Max, InputKey.None)));
        Assert.Empty(preset.GetKeys(new PresetAxis((uint)XboxAxis.Y, (short)XboxAxisPosition.Min, InputKey.None)));
        Assert.Throws<ArgumentNullException>(() => preset.GetKeys((PresetAxis)null!));
    }

    [Fact]
    public void GetKeys_Dpad_IncludesDirectAndCustomBindings()
    {
        var preset = new Preset { Name = "p" };
        preset.Dpads.Add(new PresetDpad((int)XboxDpadDirection.Up, InputKey.I));
        preset.CustomFunctions.Add(new PresetCustom((uint)XboxCustomFunction.Dpad_Up, InputKey.T));
        preset.CustomFunctions.Add(new PresetCustom((uint)XboxCustomFunction.Dpad_Down, InputKey.G));

        Assert.Equal(
            new[] { InputKey.I, InputKey.T },
            preset.GetKeys(new PresetDpad((int)XboxDpadDirection.Up, InputKey.None)));
        Assert.Equal(new[] { InputKey.G }, preset.GetKeys(new PresetDpad((int)XboxDpadDirection.Down, InputKey.None)));
        Assert.Throws<ArgumentNullException>(() => preset.GetKeys((PresetDpad)null!));
    }

    [Fact]
    public void GetKeys_Custom_AddsKeysOfMatchingStandardBindings()
    {
        var preset = new Preset { Name = "p" };
        preset.CustomFunctions.Add(new PresetCustom((uint)XboxCustomFunction.Button_A, InputKey.Enter));
        preset.Buttons.Add(new PresetButton((uint)XboxButton.A, InputKey.S));
        preset.Buttons.Add(new PresetButton((uint)XboxButton.B, InputKey.D));

        var keys = preset.GetKeys(new PresetCustom((uint)XboxCustomFunction.Button_A, InputKey.None));

        Assert.Equal(new[] { InputKey.Enter, InputKey.S }, keys);
        Assert.Throws<ArgumentNullException>(() => preset.GetKeys((PresetCustom)null!));
    }

    [Fact]
    public void ToString_ReturnsName()
    {
        Assert.Equal("hello", new Preset { Name = "hello" }.ToString());
    }

    [Fact]
    public void PresetSerializer_ToXml_RoundTripsAndIncludesName()
    {
        var preset = new Preset { Name = "RoundTrip" };
        preset.Buttons.Add(new PresetButton((uint)XboxButton.A, InputKey.S));

        var xml = preset.ToXml();

        Assert.Contains("<preset ", xml);
        Assert.Contains("name=\"RoundTrip\"", xml);
        Assert.Contains("<button id=\"4096\">S</button>", xml);
        Assert.Throws<ArgumentNullException>(() => PresetSerializer.ToXml(null!));
    }
}

public class PresetUpgraderTests
{
    [Fact]
    public void GetUpgradedPresets_ConvertsVersionOneFile()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "legacy_v1_presets.xml");

        var upgraded = PresetUpgrader.GetUpgradedPresets(path);

        var preset = Assert.Single(upgraded);
        Assert.Equal("OldGame", preset.Name);
        Assert.Contains(preset.Buttons, x => x.Button == (uint)XboxButton.A && x.Key == InputKey.S);
        Assert.Contains(preset.Buttons, x => x.Button == (uint)XboxButton.Start && x.Key == InputKey.Escape);
        Assert.Contains(preset.Triggers, x => x.Trigger == (uint)XboxTrigger.Left && x.Key == InputKey.Q);
        Assert.Contains(preset.Triggers, x => x.Trigger == (uint)XboxTrigger.Right && x.Key == InputKey.E);
        Assert.Contains(preset.Axes, x => x.Axis == (uint)XboxAxis.X && x.Value == (short)XboxAxisPosition.Min && x.Key == InputKey.Left);
        Assert.Contains(preset.Axes, x => x.Axis == (uint)XboxAxis.X && x.Value == (short)XboxAxisPosition.Max && x.Key == InputKey.Right);
        Assert.Contains(preset.Axes, x => x.Axis == (uint)XboxAxis.Y && x.Value == (short)XboxAxisPosition.Min && x.Key == InputKey.Down);
        Assert.Contains(preset.Axes, x => x.Axis == (uint)XboxAxis.Y && x.Value == (short)XboxAxisPosition.Max && x.Key == InputKey.Up);
        Assert.Contains(preset.Dpads, x => x.Direction == (int)XboxDpadDirection.Up && x.Key == InputKey.I);
        Assert.Contains(preset.Dpads, x => x.Direction == (int)XboxDpadDirection.Down && x.Key == InputKey.K);
        Assert.Contains(preset.Dpads, x => x.Direction == (int)XboxDpadDirection.Left && x.Key == InputKey.J);
        Assert.Contains(preset.Dpads, x => x.Direction == (int)XboxDpadDirection.Right && x.Key == InputKey.L);
        Assert.Contains(preset.CustomFunctions, x => x.Function == (uint)XboxCustomFunction.Button_A && x.Key == InputKey.Enter);
        Assert.Contains(preset.CustomFunctions, x => x.Function == (uint)XboxCustomFunction.Left_Trigger && x.Key == InputKey.F);
        Assert.Contains(preset.CustomFunctions, x => x.Function == (uint)XboxCustomFunction.Axis_X_Min && x.Key == InputKey.G);
        Assert.Contains(preset.CustomFunctions, x => x.Function == (uint)XboxCustomFunction.Dpad_Up && x.Key == InputKey.T);
    }

    [Fact]
    public void GetUpgradedPresets_RejectsInvalidPath()
    {
        Assert.Throws<ArgumentException>(() => PresetUpgrader.GetUpgradedPresets(" "));
    }
}
