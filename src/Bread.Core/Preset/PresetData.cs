namespace Bread.Core.Preset;

using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using System.Xml.Serialization;

/// <summary>
/// Root of the preset library file and owner of the preset collection. Bread writes the
/// compact native <c>.breadctrl</c> format by default while legacy <c>.xml</c> library files
/// remain readable and are migrated to <c>.breadctrl</c>.
/// </summary>
/// <remarks>
/// The XML layout is kept compatible with presets saved by earlier versions of Keyboard Splitter.
/// The <c>schemaVersion</c> root attribute records the document format; older files without it
/// load as version 1 and are migrated automatically.
/// </remarks>
[Serializable]
[XmlType("preset_data")]
public class PresetData
{
    public const int CurrentSchemaVersion = 2;

    public PresetData()
    {
        Presets = new ObservableCollection<Preset>();
        EnsureDefaultPreset();
    }

    [XmlAttribute("schemaVersion")]
    public int SchemaVersion { get; set; } = CurrentSchemaVersion;

    [XmlElement("preset")]
    public ObservableCollection<Preset> Presets { get; set; }

    /// <summary>
    /// Ensures the library contains an independently editable preset named
    /// <see cref="Preset.Default"/>. Saved presets (including a user edited <c>default</c>)
    /// are never replaced or removed.
    /// </summary>
    public void EnsureDefaultPreset()
    {
        if (Presets.Any(preset => string.Equals(preset?.Name, Preset.Default.Name, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        Presets.Insert(0, Preset.Default.DeepClone());
    }

    public static PresetData Deserialize(string path)
    {
        if (!File.Exists(path))
        {
            throw new FileNotFoundException("Presets file was not found.", path);
        }

        PresetData data;
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            if (PresetBinarySerializer.HasMagic(stream))
            {
                data = PresetBinarySerializer.Deserialize(stream);
            }
            else
            {
                data = PresetXmlSerializer.Deserialize(stream);
            }
        }

        data.SchemaVersion = CurrentSchemaVersion;
        data.EnsureDefaultPreset();
        return data;
    }

    public void Serialize(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        SchemaVersion = CurrentSchemaVersion;
        if (IsBinaryPath(path))
        {
            PresetBinarySerializer.WriteFileAtomically(path, this);
            return;
        }

        var serializer = new XmlSerializer(GetType());
        using var writer = new StreamWriter(path, append: false, encoding: Encoding.Unicode);
        serializer.Serialize(writer, this);
    }

    /// <summary>
    /// Serializes to a temporary file in the same directory, flushes it to disk and
    /// atomically moves it over the target path. Prevents partial writes from corrupting
    /// the presets file. The <c>.breadctrl</c> extension selects the native binary format;
    /// every other extension keeps the legacy UTF-16 XML format.
    /// </summary>
    public void SerializeAtomically(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        SchemaVersion = CurrentSchemaVersion;
        if (IsBinaryPath(path))
        {
            PresetBinarySerializer.WriteFileAtomically(path, this);
            return;
        }

        var fullPath = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(fullPath) ?? string.Empty;
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var tempPath = Path.Combine(directory, $".{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            var serializer = new XmlSerializer(GetType());
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(stream, Encoding.Unicode, bufferSize: 4096, leaveOpen: true))
            {
                serializer.Serialize(writer, this);
                writer.Flush();
                stream.Flush(flushToDisk: true);
            }

            File.Move(tempPath, fullPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try
                {
                    File.Delete(tempPath);
                }
                catch (IOException)
                {
                }
            }
        }
    }

    public static bool IsBinaryPath(string path) =>
        string.Equals(Path.GetExtension(path), PresetBinarySerializer.FileExtension, StringComparison.OrdinalIgnoreCase);
}
