namespace Bread.Core.Preset;

using System.IO;
using Microsoft.Extensions.Logging;

/// <summary>
/// Persistence boundary for the presets file. Implementations own file placement,
/// atomic replacement and backups; XML/JSON serialization lives elsewhere.
/// </summary>
public interface IPresetRepository
{
    string PresetsFilePath { get; }

    string BackupFilePath { get; }

    /// <summary>Reads the document. Throws when the file exists but cannot be parsed.</summary>
    PresetData Load();

    /// <summary>Atomically replaces the document, backing up the previous file first.</summary>
    void Save(PresetData data);

    /// <summary>Atomically writes a copy without touching the main file or its backup.</summary>
    void SaveCopy(PresetData data, string filePath);

    /// <summary>Copies the current main file to the backup path when it exists.</summary>
    bool TryCreateBackup();

    /// <summary>Attempts to parse the backup as a recovery document.</summary>
    bool TryLoadBackup(out PresetData? data);
}

/// <summary>
/// File-system repository for the presets library. The native <c>.breadctrl</c> format is
/// selected by extension; legacy UTF-16 XML files remain readable and writable. Serialization
/// is delegated to <see cref="PresetBinarySerializer"/> and <see cref="PresetXmlSerializer"/>.
/// </summary>
public sealed class PresetRepository : IPresetRepository
{
    private readonly ILogger<PresetRepository>? _logger;

    public PresetRepository(string presetsFilePath, string? backupFilePath = null, ILogger<PresetRepository>? logger = null)
    {
        if (string.IsNullOrWhiteSpace(presetsFilePath))
        {
            throw new ArgumentException("A presets file path is required.", nameof(presetsFilePath));
        }

        PresetsFilePath = presetsFilePath;
        BackupFilePath = string.IsNullOrWhiteSpace(backupFilePath)
            ? DeriveBackupPath(presetsFilePath)
            : backupFilePath;
        _logger = logger;
    }

    /// <summary>Computes the default backup file next to the presets file, keeping its extension.</summary>
    public static string DeriveBackupPath(string presetsFilePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(presetsFilePath);
        var directory = Path.GetDirectoryName(Path.GetFullPath(presetsFilePath)) ?? string.Empty;
        var fileName = Path.GetFileNameWithoutExtension(presetsFilePath);
        var extension = Path.GetExtension(presetsFilePath);
        if (string.IsNullOrEmpty(extension))
        {
            extension = ".xml";
        }

        return Path.Combine(directory, $"{fileName}_backup{extension}");
    }

    public string PresetsFilePath { get; }

    public string BackupFilePath { get; }

    public PresetData Load()
    {
        if (!File.Exists(PresetsFilePath))
        {
            return new PresetData();
        }

        return PresetData.Deserialize(PresetsFilePath);
    }

    public void Save(PresetData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        EnsureDirectoryFor(PresetsFilePath);
        if (File.Exists(PresetsFilePath))
        {
            TryCreateBackup();
        }

        data.SerializeAtomically(PresetsFilePath);
        _logger?.LogInformation("Presets saved atomically to {File}", PresetsFilePath);
    }

    public void SaveCopy(PresetData data, string filePath)
    {
        ArgumentNullException.ThrowIfNull(data);
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        EnsureDirectoryFor(filePath);
        data.SerializeAtomically(filePath);
    }

    public bool TryCreateBackup()
    {
        if (!File.Exists(PresetsFilePath))
        {
            return false;
        }

        var backupDirectory = Path.GetDirectoryName(Path.GetFullPath(BackupFilePath));
        if (!string.IsNullOrEmpty(backupDirectory))
        {
            Directory.CreateDirectory(backupDirectory);
        }

        var tempPath = $"{BackupFilePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.Copy(PresetsFilePath, tempPath, overwrite: true);
            File.Move(tempPath, BackupFilePath, overwrite: true);
            _logger?.LogInformation("Presets backup created at {BackupFile}", BackupFilePath);
            return true;
        }
        catch (Exception exception)
        {
            _logger?.LogWarning(exception, "Presets backup failed");
            TryDelete(tempPath);
            return false;
        }
    }

    public bool TryLoadBackup(out PresetData? data)
    {
        data = null;
        if (!File.Exists(BackupFilePath))
        {
            return false;
        }

        try
        {
            data = PresetData.Deserialize(BackupFilePath);
            return true;
        }
        catch (Exception exception)
        {
            _logger?.LogWarning(exception, "Presets backup at {BackupFile} could not be read", BackupFilePath);
            return false;
        }
    }

    private static void EnsureDirectoryFor(string filePath)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(filePath));
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
    }
}
