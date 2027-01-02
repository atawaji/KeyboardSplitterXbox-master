namespace Bread.Core.Preset;

using System.Collections.ObjectModel;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Bread.Core.Analog;
using Bread.Core.Domain;

/// <summary>
/// Bread-native fast preset library format (<c>.breadctrl</c>). The file is a compact
/// binary document wrapped in a fixed header:
/// <list type="bullet">
/// <item><description>8-byte magic <c>BRDCTRL\0</c></description></item>
/// <item><description>int32 format version</description></item>
/// <item><description>int32 preset schema version</description></item>
/// <item><description>int32 payload byte length</description></item>
/// <item><description>32-byte SHA-256 checksum of the payload</description></item>
/// <item><description>payload bytes</description></item>
/// </list>
/// Legacy UTF-16 XML and JSON preset documents remain readable; this format is only
/// written to files with the <c>.breadctrl</c> extension.
/// </summary>
public static class PresetBinarySerializer
{
    public const string FileExtension = ".breadctrl";

    public const int CurrentFormatVersion = 1;

    public const int HeaderSize = 8 + 4 + 4 + 4 + 32;

    public const int MaxStringBytes = 1024 * 1024;

    public const int MaxCollectionItems = 1_000_000;

    private static readonly byte[] MagicBytes = Encoding.ASCII.GetBytes("BRDCTRL\0");

    /// <summary>Gets the magic header bytes (<c>BRDCTRL\0</c>).</summary>
    public static ReadOnlySpan<byte> Magic => MagicBytes;

    /// <summary>Gets the magic header as Latin-1 text (kept for callers holding a string).</summary>
    public static string MagicText => Encoding.Latin1.GetString(MagicBytes);

    public static bool IsBinaryFile(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!File.Exists(path))
        {
            return false;
        }

        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return HasMagic(stream);
    }

    public static bool HasMagic(ReadOnlySpan<byte> bytes) =>
        bytes.Length >= MagicBytes.Length && bytes[..MagicBytes.Length].SequenceEqual(MagicBytes);

    public static bool HasMagic(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (!stream.CanSeek)
        {
            throw new ArgumentException("A seekable stream is required to detect the preset format.", nameof(stream));
        }

        var position = stream.Position;
        try
        {
            Span<byte> header = stackalloc byte[MagicBytes.Length];
            var read = stream.Read(header);
            return read == MagicBytes.Length && header.SequenceEqual(MagicBytes);
        }
        finally
        {
            stream.Position = position;
        }
    }

    public static byte[] Serialize(PresetData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        var payload = SerializePayload(data);
        var checksum = SHA256.HashData(payload);

        using var output = new MemoryStream(HeaderSize + payload.Length);
        using var writer = new BinaryWriter(output, Encoding.UTF8, leaveOpen: true);
        writer.Write(MagicBytes);
        writer.Write(CurrentFormatVersion);
        writer.Write(data.SchemaVersion);
        writer.Write(payload.Length);
        writer.Write(checksum);
        writer.Write(payload);
        writer.Flush();
        return output.ToArray();
    }

    public static PresetData Deserialize(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        using var stream = new MemoryStream(bytes, writable: false);
        return Deserialize(stream);
    }

    public static PresetData Deserialize(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);

        using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
        var magic = TryReadExactly(reader, MagicBytes.Length);
        if (magic is null || !magic.AsSpan().SequenceEqual(MagicBytes))
        {
            throw new InvalidDataException("Preset file is not a Bread native preset document.");
        }

        var formatVersion = reader.ReadInt32();
        if (formatVersion <= 0 || formatVersion > CurrentFormatVersion)
        {
            throw new InvalidDataException(
                $"Preset binary format version {formatVersion} is not supported (maximum {CurrentFormatVersion}).");
        }

        var schemaVersion = reader.ReadInt32();
        if (schemaVersion < 1 || schemaVersion > PresetData.CurrentSchemaVersion)
        {
            throw new InvalidDataException(
                $"Preset schema version {schemaVersion} is not supported (maximum {PresetData.CurrentSchemaVersion}).");
        }

        var payloadLength = reader.ReadInt32();
        if (payloadLength < 0 || payloadLength > 256 * 1024 * 1024)
        {
            throw new InvalidDataException("Preset payload length is invalid.");
        }

        var expectedChecksum = TryReadExactly(reader, 32)
            ?? throw new InvalidDataException("Preset file header is truncated.");
        var payload = TryReadExactly(reader, payloadLength)
            ?? throw new InvalidDataException("Preset payload is truncated.");

        if (stream.CanSeek)
        {
            var remaining = stream.Length - stream.Position;
            if (remaining != 0)
            {
                throw new InvalidDataException("Preset file contains trailing data after the payload.");
            }
        }

        var actualChecksum = SHA256.HashData(payload);
        if (!CryptographicOperations.FixedTimeEquals(expectedChecksum, actualChecksum))
        {
            throw new InvalidDataException("Preset file checksum verification failed.");
        }

        var data = DeserializePayload(payload);
        data.SchemaVersion = schemaVersion;
        if (schemaVersion < PresetData.CurrentSchemaVersion)
        {
            PresetDataMigrator.Migrate(data, schemaVersion);
        }

        return data;
    }

    /// <summary>
    /// Writes <paramref name="data"/> atomically to <paramref name="path"/> using a temporary
    /// file in the same directory, flushing to disk and replacing the target in one move.
    /// </summary>
    public static void WriteFileAtomically(string path, PresetData data)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(data);
        WriteBytesAtomically(path, Serialize(data));
    }

    public static void WriteFileAtomically(string path, byte[] bytes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(bytes);
        WriteBytesAtomically(path, bytes);
    }

    private static void WriteBytesAtomically(string path, byte[] bytes)
    {
        var fullPath = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(fullPath) ?? string.Empty;
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var tempPath = Path.Combine(directory, $".{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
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

    private static byte[] SerializePayload(PresetData data)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);

        writer.Write(data.Presets.Count);
        foreach (var preset in data.Presets)
        {
            WritePreset(writer, preset ?? throw new InvalidDataException("Preset collection contains a null entry."));
        }

        writer.Flush();
        return stream.ToArray();
    }

    private static void WritePreset(BinaryWriter writer, Preset preset)
    {
        WriteString(writer, preset.Name);
        writer.Write((int)preset.SocdMode);

        var circular = preset.CircularMotion ?? new AnalogCircularMotionProfile();
        WriteStickSettings(writer, circular.LeftStick ?? new StickCircularMotionSettings());
        WriteStickSettings(writer, circular.RightStick ?? new StickCircularMotionSettings());

        writer.Write(preset.Buttons.Count);
        foreach (var item in preset.Buttons)
        {
            writer.Write(item.Button);
            writer.Write((int)item.Key);
        }

        writer.Write(preset.Triggers.Count);
        foreach (var item in preset.Triggers)
        {
            writer.Write(item.Trigger);
            writer.Write((int)item.Key);
        }

        writer.Write(preset.Axes.Count);
        foreach (var item in preset.Axes)
        {
            writer.Write(item.Axis);
            writer.Write(item.Value);
            writer.Write((int)item.Key);
        }

        writer.Write(preset.Dpads.Count);
        foreach (var item in preset.Dpads)
        {
            writer.Write(item.Direction);
            writer.Write((int)item.Key);
        }

        writer.Write(preset.CustomFunctions.Count);
        foreach (var item in preset.CustomFunctions)
        {
            writer.Write(item.Function);
            writer.Write((int)item.Key);
        }

        writer.Write(preset.Chords.Count);
        foreach (var item in preset.Chords)
        {
            writer.Write(item.Button);
            WriteString(writer, item.Keys);
        }

        writer.Write(preset.Toggles.Count);
        foreach (var item in preset.Toggles)
        {
            writer.Write(item.Button);
            writer.Write((int)item.Key);
        }

        writer.Write(preset.Macros.Count);
        foreach (var macro in preset.Macros)
        {
            writer.Write((int)macro.Key);
            writer.Write(macro.IsToggle);
            writer.Write(macro.Steps.Count);
            foreach (var step in macro.Steps)
            {
                writer.Write((int)step.Function);
                writer.Write(step.HoldMilliseconds);
                writer.Write(step.DelayMilliseconds);
            }
        }

        writer.Write(preset.FullRotations.Count);
        foreach (var rotation in preset.FullRotations)
        {
            writer.Write((int)rotation.Stick);
            writer.Write((int)rotation.Direction);
            writer.Write((int)rotation.Key);
        }
    }

    private static void WriteStickSettings(BinaryWriter writer, StickCircularMotionSettings settings)
    {
        writer.Write(settings.Enabled);
        writer.Write((int)settings.Direction);
        writer.Write((int)settings.DurationMode);
        writer.Write(settings.HalfTurnDurationMs);
        writer.Write(settings.AngularSpeedDegreesPerSecond);
        writer.Write((int)settings.Easing);
        writer.Write(settings.CustomAcceleration);
        writer.Write(settings.CustomDeceleration);
        writer.Write((int)settings.InterruptionPolicy);
        writer.Write(settings.QueueCapacity);
        writer.Write((int)settings.EnableKey);
        writer.Write((int)settings.EnableKeyMode);
    }

    private static void WriteString(BinaryWriter writer, string? value)
    {
        var bytes = Encoding.UTF8.GetBytes(value ?? string.Empty);
        if (bytes.Length > MaxStringBytes)
        {
            throw new InvalidDataException("Preset string value is too large.");
        }

        writer.Write(bytes.Length);
        writer.Write(bytes);
    }

    private static PresetData DeserializePayload(byte[] payload)
    {
        using var stream = new MemoryStream(payload, writable: false);
        using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);

        var presetCount = ReadCount(reader, "preset");
        var presets = new ObservableCollection<Preset>();
        for (var i = 0; i < presetCount; i++)
        {
            presets.Add(ReadPreset(reader));
        }

        if (stream.Position != stream.Length)
        {
            throw new InvalidDataException("Preset payload contains trailing data.");
        }

        return new PresetData
        {
            SchemaVersion = PresetData.CurrentSchemaVersion,
            Presets = presets,
        };
    }

    private static Preset ReadPreset(BinaryReader reader)
    {
        var preset = new Preset
        {
            Name = ReadString(reader),
            SocdMode = ReadEnum<SocdMode>(reader, "SOCD mode"),
        };

        var left = ReadStickSettings(reader);
        var right = ReadStickSettings(reader);
        preset.CircularMotion = new AnalogCircularMotionProfile
        {
            LeftStick = left,
            RightStick = right,
        };

        var buttonCount = ReadCount(reader, "button");
        for (var i = 0; i < buttonCount; i++)
        {
            preset.Buttons.Add(new PresetButton(reader.ReadUInt32(), ReadKey(reader)));
        }

        var triggerCount = ReadCount(reader, "trigger");
        for (var i = 0; i < triggerCount; i++)
        {
            preset.Triggers.Add(new PresetTrigger(reader.ReadUInt32(), ReadKey(reader)));
        }

        var axisCount = ReadCount(reader, "axis");
        for (var i = 0; i < axisCount; i++)
        {
            var axis = reader.ReadUInt32();
            var value = reader.ReadInt16();
            preset.Axes.Add(new PresetAxis(axis, value, ReadKey(reader)));
        }

        var dpadCount = ReadCount(reader, "dpad");
        for (var i = 0; i < dpadCount; i++)
        {
            preset.Dpads.Add(new PresetDpad(reader.ReadInt32(), ReadKey(reader)));
        }

        var customCount = ReadCount(reader, "custom");
        for (var i = 0; i < customCount; i++)
        {
            preset.CustomFunctions.Add(new PresetCustom(reader.ReadUInt32(), ReadKey(reader)));
        }

        var chordCount = ReadCount(reader, "chord");
        for (var i = 0; i < chordCount; i++)
        {
            var button = reader.ReadUInt32();
            var keys = ReadString(reader);
            preset.Chords.Add(new PresetChord(button) { Keys = keys });
        }

        var toggleCount = ReadCount(reader, "toggle");
        for (var i = 0; i < toggleCount; i++)
        {
            preset.Toggles.Add(new PresetToggle(reader.ReadUInt32(), ReadKey(reader)));
        }

        var macroCount = ReadCount(reader, "macro");
        for (var i = 0; i < macroCount; i++)
        {
            var key = ReadKey(reader);
            var isToggle = reader.ReadBoolean();
            var macro = new PresetMacro(key, isToggle);
            var stepCount = ReadCount(reader, "macro step");
            for (var j = 0; j < stepCount; j++)
            {
                var function = ReadEnum<XboxCustomFunction>(reader, "macro step function");
                var hold = reader.ReadInt32();
                var delay = reader.ReadInt32();
                macro.Steps.Add(new PresetMacroStep(function, hold, delay));
            }

            preset.Macros.Add(macro);
        }

        var rotationCount = ReadCount(reader, "full rotation");
        for (var i = 0; i < rotationCount; i++)
        {
            var stick = ReadEnum<AnalogStickId>(reader, "full rotation stick");
            var direction = ReadEnum<FullRotationDirection>(reader, "full rotation direction");
            var key = ReadKey(reader);
            preset.FullRotations.Add(new PresetFullRotation(stick, direction, key));
        }

        return preset;
    }

    private static StickCircularMotionSettings ReadStickSettings(BinaryReader reader)
    {
        return new StickCircularMotionSettings
        {
            Enabled = reader.ReadBoolean(),
            Direction = ReadEnum<CircularDirection>(reader, "circular direction"),
            DurationMode = ReadEnum<CircularDurationMode>(reader, "circular duration mode"),
            HalfTurnDurationMs = reader.ReadDouble(),
            AngularSpeedDegreesPerSecond = reader.ReadDouble(),
            Easing = ReadEnum<CircularEasingKind>(reader, "circular easing"),
            CustomAcceleration = reader.ReadDouble(),
            CustomDeceleration = reader.ReadDouble(),
            InterruptionPolicy = ReadEnum<CircularInterruptionPolicy>(reader, "interruption policy"),
            QueueCapacity = reader.ReadInt32(),
            EnableKey = ReadKey(reader),
            EnableKeyMode = ReadEnum<CircularEnableMode>(reader, "enable key mode"),
        };
    }

    private static InputKey ReadKey(BinaryReader reader)
    {
        var raw = reader.ReadInt32();
        if (raw is < 0 or > ushort.MaxValue)
        {
            throw new InvalidDataException($"Preset key value {raw} is invalid.");
        }

        return (InputKey)raw;
    }

    private static TEnum ReadEnum<TEnum>(BinaryReader reader, string label)
        where TEnum : struct, Enum
    {
        var raw = reader.ReadInt32();
        var value = (TEnum)Enum.ToObject(typeof(TEnum), raw);
        if (!Enum.IsDefined(value))
        {
            throw new InvalidDataException($"Preset {label} value {raw} is not supported.");
        }

        return value;
    }

    private static int ReadCount(BinaryReader reader, string label)
    {
        var count = reader.ReadInt32();
        if (count is < 0 or > MaxCollectionItems)
        {
            throw new InvalidDataException($"Preset {label} count {count} is invalid.");
        }

        return count;
    }

    private static string ReadString(BinaryReader reader)
    {
        var length = reader.ReadInt32();
        if (length is < 0 or > MaxStringBytes)
        {
            throw new InvalidDataException($"Preset string length {length} is invalid.");
        }

        var bytes = TryReadExactly(reader, length)
            ?? throw new InvalidDataException("Preset payload is truncated.");
        try
        {
            return new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(bytes);
        }
        catch (DecoderFallbackException exception)
        {
            throw new InvalidDataException("Preset string is not valid UTF-8.", exception);
        }
    }

    private static byte[]? TryReadExactly(BinaryReader reader, int count)
    {
        if (count < 0)
        {
            return null;
        }

        var buffer = new byte[count];
        var offset = 0;
        while (offset < count)
        {
            var read = reader.Read(buffer, offset, count - offset);
            if (read <= 0)
            {
                return null;
            }

            offset += read;
        }

        return buffer;
    }
}
