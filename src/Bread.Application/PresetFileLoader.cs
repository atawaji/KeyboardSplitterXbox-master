namespace Bread.Application;

using System.IO;
using System.Text;
using System.Xml;
using System.Xml.Serialization;
using Bread.Core.Preset;

/// <summary>
/// Loads a standalone preset file referenced by a game profile. The native binary
/// <c>.breadctrl</c> format is detected by its magic header, JSON by the <c>.json</c>
/// extension or a leading <c>{</c>, and everything else is treated as XML with either a
/// <c>&lt;preset&gt;</c> or <c>&lt;Preset&gt;</c> root element.
/// </summary>
public static class PresetFileLoader
{
    public static Preset Load(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!File.Exists(path))
        {
            throw new FileNotFoundException($"Preset file was not found: {path}", path);
        }

        return ParseBytes(File.ReadAllBytes(path), path);
    }

    public static Preset ParseBytes(byte[] content, string? path = null)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (PresetBinarySerializer.HasMagic(content))
        {
            try
            {
                var data = PresetBinarySerializer.Deserialize(content);
                return data.Presets.FirstOrDefault()
                    ?? throw new InvalidOperationException("Preset file does not contain any presets.");
            }
            catch (Exception exception) when (exception is InvalidDataException or EndOfStreamException or IOException)
            {
                throw new InvalidOperationException("Preset file is not a valid .breadctrl document.", exception);
            }
        }

        return Parse(DecodeText(content), path);
    }

    public static Preset Parse(string content, string? path = null)
    {
        ArgumentNullException.ThrowIfNull(content);
        var trimmed = content.TrimStart('\uFEFF', ' ', '\t', '\r', '\n');
        if (trimmed.Length == 0)
        {
            throw new InvalidOperationException("Preset file is empty.");
        }

        if (trimmed.StartsWith(PresetBinarySerializer.MagicText, StringComparison.Ordinal)
            || string.Equals(Path.GetExtension(path), PresetBinarySerializer.FileExtension, StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var data = PresetBinarySerializer.Deserialize(Encoding.Latin1.GetBytes(trimmed));
                return data.Presets.FirstOrDefault()
                    ?? throw new InvalidOperationException("Preset file does not contain any presets.");
            }
            catch (Exception exception) when (exception is InvalidDataException or EndOfStreamException or IOException)
            {
                throw new InvalidOperationException("Preset file is not a valid .breadctrl document.", exception);
            }
        }

        if (trimmed[0] == '{' || string.Equals(Path.GetExtension(path), ".json", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                return PresetJsonSerializer.FromJson(trimmed);
            }
            catch (System.Text.Json.JsonException exception)
            {
                throw new InvalidOperationException("Preset file is not a valid JSON preset document.", exception);
            }
        }

        return FromXml(trimmed);
    }

    public static Preset FromXml(string xml)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(xml);
        Exception? lastError = null;
        foreach (var rootName in new[] { "preset", "Preset" })
        {
            try
            {
                var serializer = new XmlSerializer(typeof(Preset), new XmlRootAttribute(rootName));
                using var reader = XmlReader.Create(
                    new StringReader(xml),
                    new XmlReaderSettings
                    {
                        DtdProcessing = DtdProcessing.Prohibit,
                        XmlResolver = null,
                        IgnoreComments = true,
                        IgnoreWhitespace = true
                    });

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

    private static string DecodeText(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes, writable: false);
        using var reader = new StreamReader(
            stream,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }
}
