namespace Bread.Infrastructure.Devices;

using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Bread.Core.Input;
using Microsoft.Extensions.Logging;

/// <summary>
/// Device cleanup service backed by a Windows PnP inventory provider and pnputil executor.
/// Ghost/offline entries may be removed directly by explicit request. Active duplicate
/// entries require per-device confirmation and a successful inventory backup before the
/// executor is invoked.
/// </summary>
public sealed class WindowsDeviceCleanupService : IDeviceCleanupService
{
    private static readonly JsonSerializerOptions JsonOptions = CreateJsonOptions();

    private readonly IDeviceInventoryProvider _inventoryProvider;
    private readonly IDeviceRemovalExecutor _removalExecutor;
    private readonly DeviceCleanupOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<WindowsDeviceCleanupService>? _logger;

    public WindowsDeviceCleanupService(
        IDeviceInventoryProvider? inventoryProvider = null,
        IDeviceRemovalExecutor? removalExecutor = null,
        DeviceCleanupOptions? options = null,
        ILogger<WindowsDeviceCleanupService>? logger = null)
    {
        _options = options ?? new DeviceCleanupOptions();
        _inventoryProvider = inventoryProvider ?? new WindowsDeviceInventoryProvider();
        _removalExecutor = removalExecutor ?? new PnpUtilDeviceRemovalExecutor();
        _timeProvider = _options.TimeProvider ?? TimeProvider.System;
        _logger = logger;
    }

    public string BackupDirectory => string.IsNullOrWhiteSpace(_options.BackupDirectory)
        ? DeviceCleanupOptions.DefaultBackupDirectory
        : _options.BackupDirectory;

    public DeviceInventorySnapshot Scan()
    {
        try
        {
            return _inventoryProvider.Scan();
        }
        catch (Exception exception)
        {
            _logger?.LogWarning(exception, "Scanning the device inventory failed.");
            return DeviceInventorySnapshot.Empty;
        }
    }

    public DeviceInventorySnapshot GetInventory() => Scan();

    public DeviceRemovalResult RemoveGhost(DeviceInventoryEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);

        if (entry.IsPresent)
        {
            return DeviceRemovalResult.Fail(
                $"Device '{entry.DisplayName}' is currently present and cannot be removed as a ghost or offline device.");
        }

        try
        {
            return _removalExecutor.Remove(entry);
        }
        catch (Exception exception)
        {
            _logger?.LogWarning(exception, "Removing ghost device {InstanceId} failed.", entry.InstanceId);
            return DeviceRemovalResult.Fail($"Removing the ghost device failed: {exception.Message}");
        }
    }

    public DeviceRemovalResult RemoveActiveDuplicate(DeviceInventoryEntry entry, bool confirmed)
    {
        ArgumentNullException.ThrowIfNull(entry);

        if (!confirmed)
        {
            return DeviceRemovalResult.Fail(
                $"Removing active duplicate '{entry.DisplayName}' requires explicit per-device confirmation.");
        }

        if (!entry.IsPresent)
        {
            return DeviceRemovalResult.Fail(
                $"Device '{entry.DisplayName}' is not present and cannot be removed as an active duplicate.");
        }

        if (!entry.IsActiveDuplicate)
        {
            return DeviceRemovalResult.Fail(
                $"Device '{entry.DisplayName}' is not an active duplicate.");
        }

        var backupPath = TryWriteBackup(entry, out var backupError);
        if (backupPath is null)
        {
            return DeviceRemovalResult.Fail(
                $"Could not write the inventory backup; device removal was aborted: {backupError}");
        }

        DeviceRemovalResult result;
        try
        {
            result = _removalExecutor.Remove(entry);
        }
        catch (Exception exception)
        {
            _logger?.LogWarning(exception, "Removing active duplicate {InstanceId} failed.", entry.InstanceId);
            result = DeviceRemovalResult.Fail($"Removing the active duplicate failed: {exception.Message}");
        }

        return result with { BackupPath = backupPath };
    }

    private string? TryWriteBackup(DeviceInventoryEntry target, out string? error)
    {
        error = null;
        try
        {
            var snapshot = _inventoryProvider.Scan();
            var devices = snapshot.Entries.ToList();
            if (!devices.Any(device =>
                    string.Equals(device.InstanceId, target.InstanceId, StringComparison.OrdinalIgnoreCase)))
            {
                devices.Add(target);
            }

            var now = _timeProvider.GetUtcNow().ToUniversalTime();
            var document = new DeviceInventoryBackupDocument(
                DeviceInventoryBackupDocument.CurrentSchemaVersion,
                now,
                "active-duplicate-removal",
                target,
                devices);

            var directory = Path.GetFullPath(BackupDirectory);
            Directory.CreateDirectory(directory);
            var fileName = $"device-inventory-{now:yyyyMMdd-HHmmssfff}-{Guid.NewGuid().ToString("N")[..8]}.json";
            var path = Path.Combine(directory, fileName);
            var json = JsonSerializer.Serialize(document, JsonOptions);

            var tempPath = path + ".tmp";
            try
            {
                File.WriteAllText(tempPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                File.Move(tempPath, path);
            }
            catch
            {
                try
                {
                    if (File.Exists(tempPath))
                    {
                        File.Delete(tempPath);
                    }
                }
                catch (Exception)
                {
                }

                throw;
            }

            return path;
        }
        catch (Exception exception)
        {
            error = exception.Message;
            _logger?.LogWarning(exception, "Writing the device inventory backup failed.");
            return null;
        }
    }

    private static JsonSerializerOptions CreateJsonOptions()
    {
        var options = new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        };
        options.Converters.Add(new JsonStringEnumConverter());
        return options;
    }
}
