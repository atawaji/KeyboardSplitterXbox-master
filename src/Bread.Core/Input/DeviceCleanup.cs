namespace Bread.Core.Input;

/// <summary>
/// One physical keyboard or mouse PnP device found in the Windows device inventory.
/// <see cref="InstanceId"/> is the full PnP instance id (for example
/// <c>HID\VID_046D&amp;PID_C31C\7&amp;0&amp;0</c>) and <see cref="HardwareId"/> is the
/// enumerator plus device-id part used to group duplicate active entries.
/// </summary>
public sealed record DeviceInventoryEntry(
    string InstanceId,
    string DisplayName,
    InputDeviceKind Kind,
    string HardwareId,
    bool IsPresent,
    bool IsActiveDuplicate = false)
{
    /// <summary>Gets whether the device is not currently present (a ghost/offline entry).</summary>
    public bool IsGhost => !IsPresent;

    /// <summary>Alias for <see cref="InstanceId"/>.</summary>
    public string DeviceInstanceId => InstanceId;

    /// <summary>Alias for <see cref="DisplayName"/>.</summary>
    public string Name => DisplayName;
}

/// <summary>A point-in-time inventory snapshot of input devices and cleanup candidates.</summary>
public sealed class DeviceInventorySnapshot
{
    private DeviceInventorySnapshot(IReadOnlyList<DeviceInventoryEntry> entries)
    {
        Entries = entries;
        GhostDevices = entries.Where(entry => entry.IsGhost).ToArray();
        PresentDevices = entries.Where(entry => entry.IsPresent).ToArray();
        ActiveDuplicates = entries.Where(entry => entry.IsPresent && entry.IsActiveDuplicate).ToArray();
    }

    /// <summary>An empty inventory snapshot.</summary>
    public static DeviceInventorySnapshot Empty { get; } =
        new DeviceInventorySnapshot(Array.Empty<DeviceInventoryEntry>());

    /// <summary>Gets every keyboard and mouse entry found by the scan.</summary>
    public IReadOnlyList<DeviceInventoryEntry> Entries { get; }

    /// <summary>Gets entries that are not currently present (ghost/offline devices).</summary>
    public IReadOnlyList<DeviceInventoryEntry> GhostDevices { get; }

    /// <summary>Alias for <see cref="GhostDevices"/>.</summary>
    public IReadOnlyList<DeviceInventoryEntry> OfflineDevices => GhostDevices;

    /// <summary>Gets currently present entries sharing a normalized hardware id with another present entry.</summary>
    public IReadOnlyList<DeviceInventoryEntry> ActiveDuplicates { get; }

    /// <summary>Alias for <see cref="ActiveDuplicates"/>.</summary>
    public IReadOnlyList<DeviceInventoryEntry> DuplicateDevices => ActiveDuplicates;

    /// <summary>Gets currently present input devices.</summary>
    public IReadOnlyList<DeviceInventoryEntry> PresentDevices { get; }

    /// <summary>Gets whether any ghost/offline device was detected.</summary>
    public bool HasGhostDevices => GhostDevices.Count > 0;

    /// <summary>Gets whether any active duplicate device was detected.</summary>
    public bool HasActiveDuplicates => ActiveDuplicates.Count > 0;

    /// <summary>Gets whether any cleanup candidate was detected.</summary>
    public bool HasCleanupCandidates => HasGhostDevices || HasActiveDuplicates;

    /// <summary>Builds a classified snapshot from raw entries.</summary>
    public static DeviceInventorySnapshot Classify(IEnumerable<DeviceInventoryEntry> entries) =>
        DeviceInventoryClassifier.Classify(entries);

    internal static DeviceInventorySnapshot FromClassifiedEntries(IReadOnlyList<DeviceInventoryEntry> entries) =>
        new(entries);
}

/// <summary>Pure classification rules for device inventory entries.</summary>
public static class DeviceInventoryClassifier
{
    /// <summary>
    /// Normalizes a hardware id for duplicate grouping: trims parts, ignores case and collapses
    /// repeated separators.
    /// </summary>
    public static string NormalizeHardwareId(string? hardwareId)
    {
        if (string.IsNullOrWhiteSpace(hardwareId))
        {
            return string.Empty;
        }

        var parts = hardwareId
            .Split('\\', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(part => part.ToUpperInvariant());
        return string.Join('\\', parts);
    }

    /// <summary>
    /// Classifies raw inventory entries. Present entries that share the same kind and
    /// normalized hardware id with at least one other present entry are marked as active
    /// duplicates. Non-present entries are ghosts and are never marked as active duplicates.
    /// </summary>
    public static DeviceInventorySnapshot Classify(IEnumerable<DeviceInventoryEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);

        var raw = entries
            .Where(entry => entry is not null && !string.IsNullOrWhiteSpace(entry.InstanceId))
            .ToList();

        var duplicateInstanceIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in raw
                     .Where(entry => entry.IsPresent)
                     .GroupBy(entry => (entry.Kind, HardwareId: NormalizeHardwareId(entry.HardwareId))))
        {
            if (group.Key.HardwareId.Length == 0 || group.Count() < 2)
            {
                continue;
            }

            foreach (var entry in group)
            {
                duplicateInstanceIds.Add(entry.InstanceId);
            }
        }

        var classified = raw
            .Select(entry => entry with
            {
                IsActiveDuplicate = entry.IsPresent && duplicateInstanceIds.Contains(entry.InstanceId),
            })
            .ToArray();
        return DeviceInventorySnapshot.FromClassifiedEntries(classified);
    }
}

/// <summary>JSON document written before an active duplicate device is removed.</summary>
public sealed record DeviceInventoryBackupDocument(
    int SchemaVersion,
    DateTimeOffset CreatedAtUtc,
    string Reason,
    DeviceInventoryEntry TargetDevice,
    IReadOnlyList<DeviceInventoryEntry> Devices)
{
    /// <summary>Current backup schema version.</summary>
    public const int CurrentSchemaVersion = 1;
}

/// <summary>Outcome of a device inventory scan or removal request.</summary>
public sealed record DeviceRemovalResult(
    bool Success,
    bool Cancelled,
    string? Error,
    string? BackupPath,
    string? Message)
{
    /// <summary>Alias for <see cref="Success"/>.</summary>
    public bool Succeeded => Success;

    /// <summary>Alias for <see cref="BackupPath"/>.</summary>
    public string? BackupInventoryPath => BackupPath;

    /// <summary>Creates a successful result.</summary>
    public static DeviceRemovalResult Ok(string? message = null, string? backupPath = null) =>
        new(true, false, null, backupPath, message);

    /// <summary>Creates a failed result.</summary>
    public static DeviceRemovalResult Fail(string error) =>
        new(false, false, string.IsNullOrWhiteSpace(error) ? "Device removal failed." : error, null, null);

    /// <summary>Creates a failed result for a cancelled UAC/elevation prompt.</summary>
    public static DeviceRemovalResult Cancel(string? message = null) =>
        new(
            false,
            true,
            string.IsNullOrWhiteSpace(message) ? "The elevation prompt was cancelled." : message,
            null,
            null);
}

/// <summary>Configuration for the device cleanup service.</summary>
public sealed class DeviceCleanupOptions
{
    /// <summary>Default folder used for inventory backups.</summary>
    public static string DefaultBackupDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Bread",
        "device-backups");

    /// <summary>Gets the folder where inventory backups are written.</summary>
    public string BackupDirectory { get; init; } = DefaultBackupDirectory;

    /// <summary>Gets the time provider used for backup timestamps.</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;
}

/// <summary>Provides a scan of the Windows keyboard/mouse PnP inventory.</summary>
public interface IDeviceInventoryProvider
{
    /// <summary>Scans the device inventory and classifies ghosts and active duplicates.</summary>
    DeviceInventorySnapshot Scan();

    /// <summary>Alias for <see cref="Scan"/>.</summary>
    DeviceInventorySnapshot GetInventory() => Scan();
}

/// <summary>Executes one physical device removal (typically through pnputil, elevated if needed).</summary>
public interface IDeviceRemovalExecutor
{
    /// <summary>Removes the supplied device instance and reports the outcome.</summary>
    DeviceRemovalResult Remove(DeviceInventoryEntry entry);
}

/// <summary>
/// Offers safe removal of ghost/offline input devices and confirmed active duplicates.
/// Ghost removal is a direct request; active duplicate removal requires explicit
/// per-device confirmation and a successful inventory backup before execution.
/// </summary>
public interface IDeviceCleanupService : IDeviceInventoryProvider
{
    /// <summary>Removes a ghost/offline device that is not currently present.</summary>
    DeviceRemovalResult RemoveGhost(DeviceInventoryEntry entry);

    /// <summary>
    /// Removes an active duplicate after the caller confirms that specific device. The
    /// implementation must write a backup inventory before invoking the executor and must
    /// refuse when confirmation is missing.
    /// </summary>
    DeviceRemovalResult RemoveActiveDuplicate(DeviceInventoryEntry entry, bool confirmed);

    /// <summary>Alias for <see cref="RemoveGhost"/>.</summary>
    DeviceRemovalResult RemoveGhostDevice(DeviceInventoryEntry entry) => RemoveGhost(entry);

    /// <summary>Alias for <see cref="RemoveActiveDuplicate"/>.</summary>
    DeviceRemovalResult RemoveDuplicateDevice(DeviceInventoryEntry entry, bool confirmed) =>
        RemoveActiveDuplicate(entry, confirmed);
}
