namespace Bread.Core.Preset;

using System.IO;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using System.Xml.Serialization;

/// <summary>
/// XML serialization boundary for <see cref="PresetData"/> and standalone presets.
/// Owns root version detection and migration; contains no file system logic.
/// </summary>
public static class PresetXmlSerializer
{
    public static PresetData Deserialize(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);

        using var reader = XmlReader.Create(stream, CreateReaderSettings());
        return DeserializeDocument(LoadDocument(reader));
    }

    public static PresetData DeserializeText(string xml)
    {
        ArgumentNullException.ThrowIfNull(xml);
        using var reader = XmlReader.Create(new StringReader(xml), CreateReaderSettings());
        return DeserializeDocument(LoadDocument(reader));
    }

    private static XDocument LoadDocument(XmlReader reader)
    {
        try
        {
            return XDocument.Load(reader, LoadOptions.None);
        }
        catch (XmlException exception)
        {
            throw new InvalidOperationException("Presets file is not valid XML.", exception);
        }
    }

    private static PresetData DeserializeDocument(XDocument document)
    {
        var root = document.Root ?? throw new InvalidOperationException("Presets file is empty or invalid.");
        if (!string.Equals(root.Name.LocalName, "preset_data", StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Unexpected root element '{root.Name.LocalName}'.");
        }

        var version = ReadSchemaVersion(root);
        if (version > PresetData.CurrentSchemaVersion)
        {
            throw new InvalidOperationException(
                $"Presets schema version {version} is newer than the supported version {PresetData.CurrentSchemaVersion}.");
        }

        var serializer = new XmlSerializer(typeof(PresetDataDocument));
        serializer.UnknownNode += (_, _) =>
            throw new InvalidOperationException("Deserialize found unknown node.");

        using var dataReader = document.CreateReader();
        if (serializer.Deserialize(dataReader) is not PresetDataDocument parsed)
        {
            throw new InvalidOperationException("Presets file is empty or invalid.");
        }

        // Constructing PresetData seeds an editable default; replace the collection with
        // exactly what the file contained so a saved default can be preserved verbatim.
        var data = new PresetData
        {
            SchemaVersion = version,
            Presets = new System.Collections.ObjectModel.ObservableCollection<Preset>(
                parsed.Presets ?? new System.Collections.Generic.List<Preset>()),
        };
        PresetDataMigrator.Migrate(data, version);
        return data;
    }

    public static void Serialize(Stream stream, PresetData data)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(data);

        data.SchemaVersion = PresetData.CurrentSchemaVersion;
        var serializer = new XmlSerializer(typeof(PresetData));
        serializer.Serialize(stream, data);
    }

    public static void Serialize(TextWriter writer, PresetData data)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(data);

        data.SchemaVersion = PresetData.CurrentSchemaVersion;
        var serializer = new XmlSerializer(typeof(PresetData));
        serializer.Serialize(writer, data);
    }

    public static string SerializeToString(PresetData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        using var stream = new MemoryStream();
        using (var writer = new StreamWriter(stream, Encoding.Unicode, leaveOpen: true))
        {
            Serialize(writer, data);
        }

        return Encoding.Unicode.GetString(stream.ToArray()).TrimStart('\uFEFF');
    }

    public static Preset ParseStandalonePreset(string xml)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(xml);
        Exception? lastError = null;
        foreach (var rootName in new[] { "preset", "Preset" })
        {
            try
            {
                var serializer = new XmlSerializer(typeof(Preset), new XmlRootAttribute(rootName));
                using var reader = XmlReader.Create(new StringReader(xml), CreateReaderSettings());
                if (serializer.Deserialize(reader) is Preset preset)
                {
                    return preset;
                }
            }
            catch (InvalidOperationException exception)
            {
                lastError = exception;
            }
        }

        throw new InvalidOperationException("Preset file is not a valid preset XML document.", lastError);
    }

    private static int ReadSchemaVersion(XElement root)
    {
        var attribute = root.Attribute("schemaVersion");
        if (attribute is null)
        {
            return 1;
        }

        if (!int.TryParse(attribute.Value, System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out var version) || version < 1)
        {
            throw new InvalidOperationException($"Presets schema version '{attribute.Value}' is invalid.");
        }

        return version;
    }

    private static XmlReaderSettings CreateReaderSettings() => new()
    {
        DtdProcessing = DtdProcessing.Prohibit,
        XmlResolver = null,
        IgnoreComments = true,
        IgnoreWhitespace = true,
    };
}

/// <summary>XML document shape for a preset library without constructor seeding.</summary>
[XmlType("preset_data")]
public sealed class PresetDataDocument
{
    [XmlAttribute("schemaVersion")]
    public int SchemaVersion { get; set; } = 1;

    [XmlElement("preset")]
    public System.Collections.Generic.List<Preset>? Presets { get; set; }
}

/// <summary>
/// Automatic upgrade path for older presets documents. Each migration step is idempotent
/// so a document already at the current schema version passes through unchanged.
/// </summary>
public static class PresetDataMigrator
{
    public const int InitialVersion = 1;

    public static void Migrate(PresetData data, int fromVersion)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (fromVersion > PresetData.CurrentSchemaVersion)
        {
            throw new InvalidOperationException(
                $"Cannot migrate presets schema version {fromVersion} to {PresetData.CurrentSchemaVersion}.");
        }

        var version = fromVersion;
        if (version < 2)
        {
            MigrateToVersion2(data);
            version = 2;
        }

        data.SchemaVersion = PresetData.CurrentSchemaVersion;
        _ = version;
    }

    private static void MigrateToVersion2(PresetData data)
    {
        foreach (var preset in data.Presets)
        {
            preset.CircularMotion ??= new Bread.Core.Analog.AnalogCircularMotionProfile();
            preset.FullRotations ??= new System.Collections.ObjectModel.ObservableCollection<PresetFullRotation>();
        }
    }
}
