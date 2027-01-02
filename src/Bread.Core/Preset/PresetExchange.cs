namespace Bread.Core.Preset;

using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

/// <summary>Import/export payload with explicit format metadata.</summary>
public sealed class PresetExchangeResult
{
    public PresetExchangeResult(IReadOnlyList<Preset> presets, string format, int schemaVersion)
    {
        Presets = presets;
        Format = format;
        SchemaVersion = schemaVersion;
    }

    public IReadOnlyList<Preset> Presets { get; }

    public string Format { get; }

    public int SchemaVersion { get; }
}

/// <summary>
/// Shared exchange formats for one or more presets. The native Bread format is the
/// checksummed binary <c>.breadctrl</c> document produced by <see cref="PresetBinarySerializer"/>.
/// The JSON wrapper document is
/// <c>{ "format": "bread-preset", "schemaVersion": 1, "presets": [ ... ] }</c>.
/// Single-preset JSON produced by <see cref="PresetJsonSerializer.ToJson(Preset, bool)"/>,
/// legacy UTF-16 XML preset files and binary files are accepted on import.
/// </summary>
public static class PresetExchange
{
    public const string FormatName = "bread-preset";

    public const int CurrentSchemaVersion = 1;

    public const string BinaryFormatName = "breadctrl";

    private static readonly JsonSerializerOptions DocumentOptions = CreateOptions();

    public static string ExportPreset(Preset preset) =>
        ExportPresets(preset is null ? throw new ArgumentNullException(nameof(preset)) : new[] { preset });

    public static string ExportPresets(IEnumerable<Preset> presets)
    {
        ArgumentNullException.ThrowIfNull(presets);
        var clones = presets.Select(preset => preset.DeepClone()).ToList();
        var document = new ExchangeDocument
        {
            Format = FormatName,
            SchemaVersion = CurrentSchemaVersion,
            Presets = clones,
        };
        return JsonSerializer.Serialize(document, DocumentOptions);
    }

    public static string ExportFile(Preset preset, string path) => ExportFile(new[] { preset }, path);

    /// <summary>
    /// Exports the presets to <paramref name="path"/>. A <c>.breadctrl</c> extension writes
    /// the native binary format atomically, a <c>.xml</c> extension writes legacy UTF-16 XML,
    /// and every other extension writes the versioned JSON exchange document. The returned
    /// string is the JSON/XML text, or the Base64 of the binary payload.
    /// </summary>
    public static string ExportFile(IEnumerable<Preset> presets, string path)
    {
        ArgumentNullException.ThrowIfNull(presets);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var clones = presets.Select(preset => preset.DeepClone()).ToList();

        if (PresetData.IsBinaryPath(path))
        {
            var data = new PresetData
            {
                Presets = new ObservableCollection<Preset>(clones),
            };
            var bytes = PresetBinarySerializer.Serialize(data);
            PresetBinarySerializer.WriteFileAtomically(path, bytes);
            return Convert.ToBase64String(bytes);
        }

        if (string.Equals(Path.GetExtension(path), ".xml", StringComparison.OrdinalIgnoreCase))
        {
            var data = new PresetData
            {
                Presets = new ObservableCollection<Preset>(clones),
            };
            data.SerializeAtomically(path);
            return PresetXmlSerializer.SerializeToString(data);
        }

        var json = ExportPresets(clones);
        var directory = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        File.WriteAllText(path, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        return json;
    }

    public static PresetExchangeResult Import(string content, string? path = null)
    {
        ArgumentNullException.ThrowIfNull(content);
        var trimmed = content.TrimStart('\uFEFF', ' ', '\t', '\r', '\n');
        if (trimmed.Length == 0)
        {
            throw new InvalidOperationException("Preset import content is empty.");
        }

        var extension = Path.GetExtension(path ?? string.Empty);
        if (string.Equals(extension, PresetBinarySerializer.FileExtension, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "Bread native .breadctrl preset files are binary; use ImportFile or ImportBinary instead.");
        }

        if (trimmed[0] is '{' or '[' || string.Equals(extension, ".json", StringComparison.OrdinalIgnoreCase))
        {
            return ImportJson(trimmed);
        }

        return ImportXml(trimmed);
    }

    public static PresetExchangeResult ImportFile(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!File.Exists(path))
        {
            throw new FileNotFoundException($"Preset file was not found: {path}", path);
        }

        var bytes = File.ReadAllBytes(path);
        if (PresetBinarySerializer.HasMagic(bytes))
        {
            return ImportBinary(bytes);
        }

        return Import(DecodeText(bytes), path);
    }

    public static PresetExchangeResult ImportBinary(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        var data = PresetBinarySerializer.Deserialize(bytes);
        return new PresetExchangeResult(data.Presets.ToList(), BinaryFormatName, data.SchemaVersion);
    }

    public static PresetExchangeResult ImportJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            throw new InvalidOperationException("Preset JSON is empty.");
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Array)
            {
                var presets = root.EnumerateArray()
                    .Select(element => element.Deserialize<Preset>(DocumentOptions)
                        ?? throw new InvalidOperationException("Preset array contains an empty entry."))
                    .ToList();
                return new PresetExchangeResult(presets, "json", CurrentSchemaVersion);
            }

            if (root.ValueKind == JsonValueKind.Object
                && TryGetProperty(root, "presets", out var presetsElement)
                && presetsElement.ValueKind == JsonValueKind.Array)
            {
                var schemaVersion = 1;
                if (TryGetProperty(root, "schemaVersion", out var schemaElement)
                    && schemaElement.ValueKind == JsonValueKind.Number
                    && schemaElement.TryGetInt32(out var parsedVersion))
                {
                    schemaVersion = parsedVersion;
                }

                if (schemaVersion > CurrentSchemaVersion)
                {
                    throw new InvalidDataException(
                        $"Preset JSON schema version {schemaVersion} is newer than supported version {CurrentSchemaVersion}.");
                }

                var presets = presetsElement.EnumerateArray()
                    .Select(element => element.Deserialize<Preset>(DocumentOptions)
                        ?? throw new InvalidOperationException("Preset document contains an empty entry."))
                    .ToList();
                return new PresetExchangeResult(presets, "json", schemaVersion);
            }

            var single = root.Deserialize<Preset>(DocumentOptions)
                ?? throw new InvalidOperationException("Preset JSON is empty or invalid.");
            return new PresetExchangeResult(new[] { single }, "json", CurrentSchemaVersion);
        }
        catch (JsonException exception)
        {
            throw new InvalidOperationException("Preset JSON is not valid.", exception);
        }
    }

    public static PresetExchangeResult ImportXml(string xml)
    {
        var trimmed = xml.TrimStart('\uFEFF', ' ', '\t', '\r', '\n');
        if (trimmed.StartsWith("<preset_data", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("<?xml", StringComparison.OrdinalIgnoreCase))
        {
            if (!trimmed.Contains("<preset_data", StringComparison.OrdinalIgnoreCase))
            {
                var single = PresetXmlSerializer.ParseStandalonePreset(trimmed);
                return new PresetExchangeResult(new[] { single }, "xml", 1);
            }

            var data = PresetXmlSerializer.DeserializeText(trimmed);
            return new PresetExchangeResult(data.Presets.ToList(), "xml", data.SchemaVersion);
        }

        if (!trimmed.Contains("<preset", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Import content is not a preset JSON, XML or .breadctrl document.");
        }

        var standalone = PresetXmlSerializer.ParseStandalonePreset(trimmed);
        return new PresetExchangeResult(new[] { standalone }, "xml", 1);
    }

    private static string DecodeText(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes, writable: false);
        using var reader = new StreamReader(
            stream,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    private static bool TryGetProperty(JsonElement element, string name, out JsonElement value)
    {
        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static JsonSerializerOptions CreateOptions()
    {
        var options = new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNameCaseInsensitive = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        };
        options.Converters.Add(new JsonStringEnumConverter());
        return options;
    }

    private sealed class ExchangeDocument
    {
        public string Format { get; set; } = FormatName;

        public int SchemaVersion { get; set; } = CurrentSchemaVersion;

        public List<Preset> Presets { get; set; } = new();
    }
}
