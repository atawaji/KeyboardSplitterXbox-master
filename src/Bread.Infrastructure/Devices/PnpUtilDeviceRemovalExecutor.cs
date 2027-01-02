namespace Bread.Infrastructure.Devices;

using System.ComponentModel;
using System.Diagnostics;
using System.Security.Principal;
using Bread.Core.Input;

/// <summary>Result of one pnputil process invocation.</summary>
public sealed record DeviceRemovalProcessResult(
    int ExitCode,
    bool Cancelled = false,
    string? Error = null);

/// <summary>
/// Removes one PnP device through <c>pnputil.exe /remove-device</c>. The process is started
/// directly when Bread is already elevated and through a <c>runas</c> UAC prompt otherwise.
/// </summary>
public sealed class PnpUtilDeviceRemovalExecutor : IDeviceRemovalExecutor
{
    public const string PnpUtilExecutable = "pnputil.exe";
    private const int ErrorCancelled = 1223;

    private readonly Func<bool> _isElevated;
    private readonly Func<ProcessStartInfo, DeviceRemovalProcessResult> _processRunner;

    public PnpUtilDeviceRemovalExecutor(
        Func<bool>? isElevated = null,
        Func<ProcessStartInfo, DeviceRemovalProcessResult>? processRunner = null)
    {
        _isElevated = isElevated ?? IsCurrentProcessElevated;
        _processRunner = processRunner ?? RunProcess;
    }

    public DeviceRemovalResult Remove(DeviceInventoryEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);

        var instanceId = entry.InstanceId?.Trim();
        if (string.IsNullOrWhiteSpace(instanceId)
            || instanceId.IndexOf('"') >= 0
            || instanceId.IndexOf('\0') >= 0
            || instanceId.IndexOf('\r') >= 0
            || instanceId.IndexOf('\n') >= 0)
        {
            return DeviceRemovalResult.Fail("The device instance id is invalid.");
        }

        bool elevated;
        try
        {
            elevated = _isElevated();
        }
        catch (Exception exception)
        {
            return DeviceRemovalResult.Fail($"Administrator state could not be determined: {exception.Message}");
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = PnpUtilExecutable,
            Arguments = "/remove-device \"" + instanceId + "\"",
            UseShellExecute = !elevated,
            CreateNoWindow = elevated,
            WindowStyle = elevated ? ProcessWindowStyle.Hidden : ProcessWindowStyle.Normal,
        };
        if (!elevated)
        {
            startInfo.Verb = "runas";
        }

        DeviceRemovalProcessResult result;
        try
        {
            result = _processRunner(startInfo);
        }
        catch (Exception exception)
        {
            return DeviceRemovalResult.Fail($"Starting pnputil.exe failed: {exception.Message}");
        }

        if (result is null)
        {
            return DeviceRemovalResult.Fail("pnputil.exe did not return a result.");
        }

        if (result.Cancelled)
        {
            return DeviceRemovalResult.Cancel(result.Error ?? "The elevation prompt was cancelled.");
        }

        if (result.ExitCode != 0)
        {
            return DeviceRemovalResult.Fail(
                string.IsNullOrWhiteSpace(result.Error)
                    ? $"pnputil.exe failed with exit code {result.ExitCode}."
                    : result.Error!);
        }

        return DeviceRemovalResult.Ok($"Removed device '{entry.DisplayName}' ({instanceId}).");
    }

    private static bool IsCurrentProcessElevated()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var principal = new WindowsPrincipal(identity);
        return principal.IsInRole(WindowsBuiltInRole.Administrator);
    }

    private static DeviceRemovalProcessResult RunProcess(ProcessStartInfo startInfo)
    {
        try
        {
            using var process = Process.Start(startInfo);
            if (process is null)
            {
                return new DeviceRemovalProcessResult(-1, Error: "pnputil.exe could not be started.");
            }

            process.WaitForExit();
            return new DeviceRemovalProcessResult(process.ExitCode);
        }
        catch (Win32Exception exception) when (exception.NativeErrorCode == ErrorCancelled)
        {
            return new DeviceRemovalProcessResult(-1, Cancelled: true, Error: "The elevation prompt was cancelled.");
        }
        catch (Win32Exception exception)
        {
            return new DeviceRemovalProcessResult(-1, Error: $"pnputil.exe could not be started: {exception.Message}");
        }
        catch (Exception exception)
        {
            return new DeviceRemovalProcessResult(-1, Error: exception.Message);
        }
    }
}
