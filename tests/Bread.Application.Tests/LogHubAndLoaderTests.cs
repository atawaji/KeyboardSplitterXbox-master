namespace Bread.Application.Tests;

using System.Xml.Serialization;
using Bread.Application.Logging;
using Bread.Core.Domain;
using Bread.Core.Preset;
using Microsoft.Extensions.Logging;

public class LogHubAndLoaderTests
{
    private static Preset SamplePreset()
    {
        var preset = new Preset { Name = "sample", SocdMode = SocdMode.Neutral };
        preset.Buttons.Add(new PresetButton((uint)XboxButton.A, InputKey.S));
        return preset;
    }

    private static string SerializeXml(Preset preset, string rootName)
    {
        var serializer = new XmlSerializer(typeof(Preset), new XmlRootAttribute(rootName));
        using var writer = new StringWriter();
        serializer.Serialize(writer, preset);
        return writer.ToString();
    }

    [Fact]
    public void LogHub_RecordsEntriesAboveMinimumLevelAndRaisesEvent()
    {
        var hub = new LogHub(capacity: 10);
        var raised = new List<LogEntry>();
        hub.LogAdded += (_, entry) => raised.Add(entry);
        var logger = hub.CreateLogger("Bread.Core.Translation.Splitter");

        Assert.False(logger.IsEnabled(LogLevel.Debug));
        Assert.True(logger.IsEnabled(LogLevel.Information));
        Assert.False(logger.IsEnabled(LogLevel.None));
        Assert.Null(logger.BeginScope("scope"));

        logger.LogDebug("hidden");
        logger.LogInformation("hello {Name}", "world");
        var exception = new InvalidOperationException("boom");
        logger.LogWarning(exception, "failed");

        Assert.Equal(2, raised.Count);
        Assert.Equal(hub.Snapshot(), raised);
        Assert.Equal(2, hub.Count);

        var info = raised[0];
        Assert.Equal(LogLevel.Information, info.Level);
        Assert.Equal("hello world", info.Message);
        Assert.Equal("Bread.Core.Translation.Splitter", info.Category);
        Assert.Equal("Splitter", info.ShortCategory);
        Assert.Null(info.Exception);
        Assert.Contains("[Information] Splitter: hello world", info.ToString());
        Assert.DoesNotContain("UTC", info.ToString());

        var warning = raised[1];
        Assert.Equal(LogLevel.Warning, warning.Level);
        Assert.Equal("failed", warning.Message);
        Assert.Same(exception, warning.Exception);
        Assert.Contains("InvalidOperationException: boom", warning.ToString());
    }

    [Fact]
    public void LogHub_TrimsToCapacityClearsAndHonorsCustomMinimumLevel()
    {
        var hub = new LogHub(capacity: 2, minimumLevel: LogLevel.Trace);
        var logger = hub.CreateLogger("Cat");
        Assert.True(logger.IsEnabled(LogLevel.Trace));

        logger.LogTrace("one");
        logger.LogTrace("two");
        logger.LogTrace("three");

        Assert.Equal(2, hub.Count);
        Assert.Equal(new[] { "two", "three" }, hub.Snapshot().Select(e => e.Message).ToArray());
        Assert.Equal("Cat", hub.Snapshot()[0].ShortCategory);

        hub.Clear();
        Assert.Equal(0, hub.Count);
        Assert.Empty(hub.Snapshot());
        hub.Dispose();
        Assert.Throws<ArgumentOutOfRangeException>(() => new LogHub(0));
        Assert.Throws<ArgumentNullException>(() => hub.AddProvider(null!));
        Assert.Throws<ArgumentNullException>(() => logger.Log(
            LogLevel.Information,
            default,
            "state",
            null,
            null!));
    }

    [Fact]
    public void PresetFileLoader_ParsesJsonAndXmlWithEitherPresetRoot()
    {
        var preset = SamplePreset();
        var json = PresetJsonSerializer.ToJson(preset);

        var fromJson = PresetFileLoader.Parse(json);
        Assert.Equal("sample", fromJson.Name);
        Assert.Equal(SocdMode.Neutral, fromJson.SocdMode);
        var button = Assert.Single(fromJson.Buttons);
        Assert.Equal((uint)XboxButton.A, button.Button);
        Assert.Equal(InputKey.S, button.Key);

        // Leading whitespace/BOM is ignored and a .json extension forces JSON parsing.
        Assert.Equal("sample", PresetFileLoader.Parse("\uFEFF  \r\n" + json).Name);
        Assert.Equal("sample", PresetFileLoader.Parse(json, "preset.json").Name);

        foreach (var root in new[] { "preset", "Preset" })
        {
            var xml = SerializeXml(preset, root);
            var fromXml = PresetFileLoader.Parse(xml);
            Assert.Equal("sample", fromXml.Name);
            Assert.Equal(SocdMode.Neutral, fromXml.SocdMode);
            Assert.Equal(InputKey.S, Assert.Single(fromXml.Buttons).Key);
            Assert.Equal("sample", PresetFileLoader.Parse(xml, "preset.xml").Name);
        }
    }

    [Fact]
    public void PresetFileLoader_LoadsFromDiskAndRejectsInvalidContent()
    {
        using var temp = new TempDirectory();
        var preset = SamplePreset();
        var jsonPath = temp.File("preset.json");
        var xmlPath = temp.File("preset.xml");
        File.WriteAllText(jsonPath, PresetJsonSerializer.ToJson(preset));
        File.WriteAllText(xmlPath, SerializeXml(preset, "preset"));

        var binaryPath = temp.File("preset.breadctrl");
        new Bread.Core.Preset.PresetData().Serialize(binaryPath);

        Assert.Equal("sample", PresetFileLoader.Load(jsonPath).Name);
        Assert.Equal("sample", PresetFileLoader.Load(xmlPath).Name);
        Assert.Equal("default", PresetFileLoader.Load(binaryPath).Name);
        Assert.Throws<InvalidOperationException>(() => PresetFileLoader.ParseBytes(new byte[] { 1, 2, 3 }, "bad.breadctrl"));

        var missing = Assert.Throws<FileNotFoundException>(() => PresetFileLoader.Load(temp.File("missing.json")));
        Assert.Contains("missing.json", missing.Message);
        Assert.Throws<ArgumentException>(() => PresetFileLoader.Load("  "));
        Assert.Throws<ArgumentNullException>(() => PresetFileLoader.Parse(null!));
        Assert.Throws<InvalidOperationException>(() => PresetFileLoader.Parse("   "));
        Assert.Throws<InvalidOperationException>(() => PresetFileLoader.Parse("<not-a-preset />"));
        Assert.Throws<InvalidOperationException>(() => PresetFileLoader.Parse("{ not json", "broken.json"));
        Assert.Throws<InvalidOperationException>(() => PresetFileLoader.FromXml("<preset"));
    }
}
