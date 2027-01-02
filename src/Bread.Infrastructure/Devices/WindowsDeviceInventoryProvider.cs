namespace Bread.Infrastructure.Devices;

using Bread.Core.Input;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;

/// <summary>
/// Enumerates keyboard and mouse PnP entries from the Windows device Enum registry hive and
/// classifies them against the currently present device-id list obtained from cfgmgr32.
/// </summary>
public sealed class WindowsDeviceInventoryProvider : IDeviceInventoryProvider
{
    private const string EnumRegistryPath = @"SYSTEM\CurrentControlSet\Enum";
    private const string KeyboardClassGuid = "{4d36e96b-e325-11ce-bfc1-08002be10318}";
    private const string MouseClassGuid = "{4d36e96f-e325-11ce-bfc1-08002be10318}";
    private const uint CmGetIdListFilterPresent = 0x00000100;
    private const int CrSuccess = 0;

    private readonly ILogger<WindowsDeviceInventoryProvider>? _logger;

    public WindowsDeviceInventoryProvider(ILogger<WindowsDeviceInventoryProvider>? logger = null)
    {
        _logger = logger;
    }

    public DeviceInventorySnapshot Scan() => GetInventory();

    public DeviceInventorySnapshot GetInventory()
    {
        if (!TryGetPresentInstanceIds(out var presentIds, out var error))
        {
            _logger?.LogWarning("Unable to enumerate present Windows device ids; skipping device cleanup scan: {Error}", error);
            return DeviceInventorySnapshot.Empty;
        }

        var entries = new List<DeviceInventoryEntry>();
        try
        {
            using var root = Registry.LocalMachine.OpenSubKey(EnumRegistryPath);
            if (root is null)
            {
                return DeviceInventorySnapshot.Empty;
            }

            foreach (var enumeratorName in root.GetSubKeyNames())
            {
                using var enumeratorKey = root.OpenSubKey(enumeratorName);
                if (enumeratorKey is null)
                {
                    continue;
                }

                foreach (var deviceIdName in enumeratorKey.GetSubKeyNames())
                {
                    var hardwareId = enumeratorName + "\\" + deviceIdName;
                    using var deviceKey = enumeratorKey.OpenSubKey(deviceIdName);
                    if (deviceKey is null)
                    {
                        continue;
                    }

                    foreach (var instanceName in deviceKey.GetSubKeyNames())
                    {
                        using var instanceKey = deviceKey.OpenSubKey(instanceName);
                        if (instanceKey is null)
                        {
                            continue;
                        }

                        if (!TryGetKind(instanceKey, out var kind))
                        {
                            continue;
                        }

                        var instanceId = hardwareId + "\\" + instanceName;
                        var displayName = ResolveDisplayName(instanceKey, instanceName);
                        entries.Add(new DeviceInventoryEntry(
                            instanceId,
                            displayName,
                            kind,
                            hardwareId,
                            presentIds.Contains(instanceId)));
                    }
                }
            }
        }
        catch (Exception exception)
        {
            _logger?.LogWarning(exception, "Enumeration of the Windows device registry failed.");
            return DeviceInventorySnapshot.Empty;
        }

        return DeviceInventoryClassifier.Classify(entries);
    }

    private static bool TryGetKind(RegistryKey instanceKey, out InputDeviceKind kind)
    {
        kind = default;
        try
        {
            var classGuid = instanceKey.GetValue("ClassGUID") as string;
            if (string.IsNullOrWhiteSpace(classGuid))
            {
                return false;
            }

            var normalized = classGuid.Trim();
            if (string.Equals(normalized, KeyboardClassGuid, StringComparison.OrdinalIgnoreCase))
            {
                kind = InputDeviceKind.Keyboard;
                return true;
            }

            if (string.Equals(normalized, MouseClassGuid, StringComparison.OrdinalIgnoreCase))
            {
                kind = InputDeviceKind.Mouse;
                return true;
            }
        }
        catch (Exception)
        {
            // Unreadable entries are skipped instead of guessed.
        }

        return false;
    }

    private static string ResolveDisplayName(RegistryKey instanceKey, string fallback)
    {
        try
        {
            var friendly = CleanName(instanceKey.GetValue("FriendlyName") as string);
            if (friendly.Length > 0)
            {
                return friendly;
            }

            var description = CleanName(instanceKey.GetValue("DeviceDesc") as string);
            if (description.Length > 0)
            {
                return description;
            }
        }
        catch (Exception)
        {
            // Fall back to the instance name below.
        }

        return fallback;
    }

    private static string CleanName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        var separator = raw.LastIndexOf(';');
        var value = separator >= 0 ? raw[(separator + 1)..] : raw;
        return value.Trim();
    }

    private static bool TryGetPresentInstanceIds(out HashSet<string> presentIds, out string? error)
    {
        presentIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        error = null;
        try
        {
            var result = CM_Get_Device_ID_List_SizeW(out var length, null, CmGetIdListFilterPresent);
            if (result != CrSuccess || length == 0)
            {
                error = $"CM_Get_Device_ID_List_SizeW returned {result} (length {length}).";
                return false;
            }

            var buffer = new char[length];
            result = CM_Get_Device_ID_ListW(null, buffer, length, CmGetIdListFilterPresent);
            if (result != CrSuccess)
            {
                error = $"CM_Get_Device_ID_ListW returned {result}.";
                return false;
            }

            var start = 0;
            for (var index = 0; index < buffer.Length; index++)
            {
                if (buffer[index] != '\0')
                {
                    continue;
                }

                if (index == start)
                {
                    break;
                }

                presentIds.Add(new string(buffer, start, index - start));
                start = index + 1;
            }

            return true;
        }
        catch (Exception exception)
        {
            error = exception.Message;
            return false;
        }
    }

    [System.Runtime.InteropServices.DllImport("cfgmgr32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int CM_Get_Device_ID_List_SizeW(
        out uint pulLen,
        string? pszFilter,
        uint ulFlags);

    [System.Runtime.InteropServices.DllImport("cfgmgr32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int CM_Get_Device_ID_ListW(
        string? pszFilter,
        [System.Runtime.InteropServices.Out] char[] buffer,
        uint bufferLen,
        uint ulFlags);
}
