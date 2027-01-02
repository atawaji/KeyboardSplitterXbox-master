namespace Bread.Core.Services;

using System.Collections.ObjectModel;
using Bread.Core.Domain;
using Bread.Core.Emulation;
using Bread.Core.Preset;
using Microsoft.Extensions.Logging;

/// <summary>
/// UI-agnostic equivalent of the legacy <c>PresetDataManager</c>: loads, backs up and persists
/// presets, writes the native <c>.breadctrl</c> library by default and migrates legacy
/// <c>splitter_presets.xml</c> libraries on first load. File persistence and backups are
/// delegated to <see cref="IPresetRepository"/>; validation, cloning, comparison and reset
/// live on the preset models.
/// </summary>
public sealed class PresetManager
{
    public const string PresetsFileName = "splitter_presets.breadctrl";

    public const string BackupFileName = "splitter_presets_backup.breadctrl";

    public const string LegacyPresetsFileName = "splitter_presets.xml";

    private readonly ILogger<PresetManager>? _logger;
    private readonly IPresetRepository _repository;
    private PresetData _data;

    public PresetManager(string presetsFilePath, ILogger<PresetManager>? logger = null)
        : this(new PresetRepository(presetsFilePath, logger: null), logger)
    {
    }

    public PresetManager(IPresetRepository repository, ILogger<PresetManager>? logger = null)
    {
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        if (string.IsNullOrWhiteSpace(repository.PresetsFilePath))
        {
            throw new ArgumentException("A presets file path is required.", nameof(repository));
        }

        _logger = logger;
        _data = new PresetData();
    }

    /// <summary>
    /// Raised after a malformed presets file was detected. Subscribers (UI) can show a notification.
    /// </summary>
    public event EventHandler<PresetLoadFailedEventArgs>? LoadFailed;

    public IPresetRepository Repository => _repository;

    public string PresetsFilePath => _repository.PresetsFilePath;

    public string BackupFilePath => _repository.BackupFilePath;

    public Exception? LastLoadError { get; private set; }

    /// <summary>True when the last load fell back to a valid backup copy.</summary>
    public bool LastLoadRecoveredFromBackup { get; private set; }

    public ObservableCollection<Preset> Presets => _data.Presets;

    /// <summary>
    /// Reads the presets file. A missing file is not an error (built-in presets are returned).
    /// On a malformed file the corrupt file is preserved as a backup when no earlier backup
    /// exists; if an earlier valid backup exists its contents are recovered instead of
    /// resetting to the built-ins.
    /// </summary>
    /// <param name="slots">
    /// Optional emulation slots that get invalidated with <see cref="SlotInvalidationReason.Presets_Parse_Failed"/>
    /// when the presets file is malformed and no valid backup can be recovered.
    /// </param>
    /// <returns><see langword="true"/> when the file was loaded successfully, recovered from a valid backup, or does not exist.</returns>
    public bool Load(IEnumerable<IEmulationSlot>? slots = null)
    {
        _data = new PresetData();
        LastLoadError = null;
        LastLoadRecoveredFromBackup = false;

        if (!File.Exists(PresetsFilePath))
        {
            return TryMigrateLegacyPresets();
        }

        try
        {
            _data = _repository.Load();
            return true;
        }
        catch (Exception exception)
        {
            LastLoadError = exception;
            _logger?.LogError(exception, "Reading presets file [{File}] failed", PresetsFilePath);

            // A load failure must never overwrite an earlier backup; only preserve the
            // corrupt file when no backup exists yet.
            var isBackupCreated = !File.Exists(BackupFilePath) && _repository.TryCreateBackup();
            var recovered = false;
            if (!isBackupCreated && _repository.TryLoadBackup(out var backupData) && backupData is not null)
            {
                _data = backupData;
                LastLoadRecoveredFromBackup = true;
                recovered = true;
                _logger?.LogWarning("Presets file was corrupt; recovered from {BackupFile}", BackupFilePath);
            }

            if (!recovered && slots is not null)
            {
                foreach (var slot in slots)
                {
                    slot.InvalidateReason = SlotInvalidationReason.Presets_Parse_Failed;
                }
            }

            LoadFailed?.Invoke(this, new PresetLoadFailedEventArgs(exception, isBackupCreated, BackupFilePath, recovered));
            return recovered;
        }
    }

    /// <summary>
    /// Persists the current presets to <see cref="PresetsFilePath"/> using an atomic
    /// write (temp file, flush, rename) and backs up the previous file before modification.
    /// </summary>
    public void Save()
    {
        ValidatePresets();
        _repository.Save(_data);
    }

    /// <summary>
    /// Persists the current presets to <paramref name="fileFullPath"/> using an atomic
    /// write (temp file, flush, rename).
    /// </summary>
    public void Save(string fileFullPath)
    {
        ValidatePresets();
        _repository.SaveCopy(_data, fileFullPath);
    }

    private void ValidatePresets()
    {
        foreach (var preset in _data.Presets)
        {
            var result = PresetValidator.ValidateDetailed(preset);
            if (!result.IsValid)
            {
                throw new InvalidOperationException(
                    $"Preset '{preset.Name}' is invalid: {string.Join("; ", result.Errors)}");
            }
        }
    }

    public void AddPreset(Preset preset)
    {
        ArgumentNullException.ThrowIfNull(preset);
        _data.Presets.Add(preset);
    }

    public bool DeletePreset(Preset preset)
    {
        ArgumentNullException.ThrowIfNull(preset);
        return _data.Presets.Remove(preset);
    }

    /// <summary>
    /// Retained for API compatibility. Every preset in the manager is user editable, so no
    /// preset is protected from editing, resetting, renaming or deletion.
    /// </summary>
    public bool IsProtectedPreset(string? presetName) => false;

    public Preset? FindPreset(string presetName) =>
        Presets.FirstOrDefault(x => string.Equals(x.Name, presetName, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Compares a preset against the copy stored on disk.
    /// </summary>
    public bool IsPresetChanged(Preset preset)
    {
        ArgumentNullException.ThrowIfNull(preset);
        return CompareWithSaved(preset) is not { AreEqual: true };
    }

    /// <summary>
    /// Returns a detailed comparison against the saved copy, or <see langword="null"/> when
    /// no saved copy exists yet.
    /// </summary>
    public PresetComparison? CompareWithSaved(Preset preset)
    {
        ArgumentNullException.ThrowIfNull(preset);

        if (!Presets.Contains(preset))
        {
            throw new InvalidOperationException(
                "The following preset does not exist in the current preset data: " + preset);
        }

        if (!File.Exists(PresetsFilePath))
        {
            return null;
        }

        try
        {
            var fileData = PresetData.Deserialize(PresetsFilePath);
            var original = fileData.Presets.FirstOrDefault(x => string.Equals(x.Name, preset.Name, StringComparison.Ordinal));
            return original is null ? null : PresetComparer.Compare(original, preset);
        }
        catch (Exception exception)
        {
            _logger?.LogWarning(exception, "Could not compare preset [{Preset}] with the file copy", preset.Name);
            return null;
        }
    }

    /// <summary>
    /// Reverts a preset in place to the version last saved on disk. Returns false with a
    /// reason when the preset has never been saved or is not loaded.
    /// </summary>
    public bool ResetPreset(Preset preset, out string? error)
    {
        ArgumentNullException.ThrowIfNull(preset);
        error = null;

        if (!Presets.Contains(preset))
        {
            error = "The preset is not loaded in the current preset list.";
            return false;
        }

        if (!File.Exists(PresetsFilePath))
        {
            error = $"Preset '{preset.Name}' has no saved copy to reset to.";
            return false;
        }

        try
        {
            var fileData = PresetData.Deserialize(PresetsFilePath);
            var original = fileData.Presets.FirstOrDefault(x =>
                string.Equals(x.Name, preset.Name, StringComparison.Ordinal));
            if (original is null)
            {
                error = $"Preset '{preset.Name}' has no saved copy to reset to.";
                return false;
            }

            preset.CopyFrom(original, copyName: true);
            return true;
        }
        catch (Exception exception)
        {
            _logger?.LogWarning(exception, "Could not reset preset [{Preset}] from the saved file", preset.Name);
            error = $"Preset '{preset.Name}' could not be reset: {exception.Message}";
            return false;
        }
    }

    /// <summary>True when any preset differs from the saved file or is not saved yet.</summary>
    public bool HasUnsavedChanges() =>
        _data.Presets.Any(IsPresetChanged);

    private bool TryMigrateLegacyPresets()
    {
        if (!string.Equals(Path.GetFileName(PresetsFilePath), PresetsFileName, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var directory = Path.GetDirectoryName(Path.GetFullPath(PresetsFilePath)) ?? string.Empty;
        var legacyPath = Path.Combine(directory, LegacyPresetsFileName);
        if (!File.Exists(legacyPath))
        {
            return true;
        }

        try
        {
            var legacyData = PresetData.Deserialize(legacyPath);
            _data = legacyData;
            try
            {
                // Persist the migrated library without touching the legacy XML file.
                _repository.Save(_data);
                _logger?.LogInformation(
                    "Migrated legacy presets from {LegacyFile} to {File}",
                    legacyPath,
                    PresetsFilePath);
            }
            catch (Exception saveException)
            {
                _logger?.LogWarning(
                    saveException,
                    "Legacy presets were loaded from {LegacyFile} but could not be migrated to {File}",
                    legacyPath,
                    PresetsFilePath);
            }

            return true;
        }
        catch (Exception exception)
        {
            LastLoadError = exception;
            _logger?.LogError(exception, "Reading legacy presets file [{File}] failed", legacyPath);
            return false;
        }
    }
}
