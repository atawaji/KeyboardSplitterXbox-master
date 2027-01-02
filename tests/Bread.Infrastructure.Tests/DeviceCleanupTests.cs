namespace Bread.Infrastructure.Tests;

using System.Diagnostics;
using System.Text.Json;
using Bread.Core.Input;
using Bread.Infrastructure.Devices;

public class DeviceCleanupTests
{
    private static readonly DateTimeOffset FixedNow = new(2026, 2, 3, 4, 5, 6, 789, TimeSpan.Zero);

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class FakeInventory : IDeviceInventoryProvider
    {
        public DeviceInventorySnapshot Snapshot { get; set; } = DeviceInventorySnapshot.Empty;

        public int ScanCount { get; private set; }

        public Exception? ScanException { get; set; }

        public DeviceInventorySnapshot Scan()
        {
            ScanCount++;
            if (ScanException is not null)
            {
                throw ScanException;
            }

            return Snapshot;
        }
    }

    private sealed class FakeExecutor : IDeviceRemovalExecutor
    {
        public List<DeviceInventoryEntry> Removed { get; } = new();

        public DeviceRemovalResult? Result { get; set; }

        public Exception? Exception { get; set; }

        public Func<DeviceInventoryEntry, DeviceRemovalResult>? Handler { get; set; }

        public DeviceRemovalResult Remove(DeviceInventoryEntry entry)
        {
            Removed.Add(entry);
            if (Exception is not null)
            {
                throw Exception;
            }

            return Handler is not null
                ? Handler(entry)
                : Result ?? DeviceRemovalResult.Ok($"Removed {entry.InstanceId}.");
        }
    }

    private sealed class DuplicateScenario : IDisposable
    {
        public DuplicateScenario()
        {
            Temp = new TempDirectory();
            BackupDirectory = Path.Combine(Temp.Path, "backups");
            First = Entry(@"HID\VID_046D&PID_C31C\1", displayName: "Mouse 1");
            Second = Entry(@"HID\VID_046D&PID_C31C\2", displayName: "Mouse 2");
            Ghost = Entry(@"HID\VID_046D&PID_C31C\3", present: false, displayName: "Ghost Mouse");
            Provider = new FakeInventory
            {
                Snapshot = DeviceInventorySnapshot.Classify(new[] { First, Second, Ghost }),
            };
            Target = Provider.Snapshot.ActiveDuplicates[0];
            Service = new WindowsDeviceCleanupService(
                Provider,
                Executor,
                new DeviceCleanupOptions
                {
                    BackupDirectory = BackupDirectory,
                    TimeProvider = new FixedTimeProvider(FixedNow),
                });
        }

        public TempDirectory Temp { get; }

        public string BackupDirectory { get; }

        public DeviceInventoryEntry First { get; }

        public DeviceInventoryEntry Second { get; }

        public DeviceInventoryEntry Ghost { get; }

        public FakeInventory Provider { get; }

        public FakeExecutor Executor { get; } = new();

        public WindowsDeviceCleanupService Service { get; }

        public DeviceInventoryEntry Target { get; }

        public void Dispose() => Temp.Dispose();
    }

    private static DeviceInventoryEntry Entry(
        string instanceId,
        InputDeviceKind kind = InputDeviceKind.Mouse,
        string hardwareId = @"HID\VID_046D&PID_C31C",
        bool present = true,
        bool duplicate = false,
        string? displayName = null) =>
        new(instanceId, displayName ?? "Logitech Mouse", kind, hardwareId, present, duplicate);

    // ---- classification -------------------------------------------------------------------

    [Fact]
    public void Classify_SeparatesGhostsAndActiveDuplicates_ByKindAndNormalizedHardwareId()
    {
        var entries = new[]
        {
            Entry(@"HID\VID_046D&PID_C31C\1", InputDeviceKind.Mouse, @"HID\VID_046D&PID_C31C"),
            Entry(@"HID\VID_046D&PID_C31C\2", InputDeviceKind.Mouse, @"hid\vid_046d&pid_c31c"),
            Entry(@"HID\VID_046D&PID_C31C\3", InputDeviceKind.Keyboard, @"HID\VID_046D&PID_C31C"),
            Entry(@"HID\VID_046D&PID_C31C\4", InputDeviceKind.Mouse, @"HID\VID_046D&PID_C31C", present: false),
            Entry(@"HID\VID_0000&PID_0000\5", InputDeviceKind.Mouse, string.Empty),
            Entry(@"HID\VID_0000&PID_0000\6", InputDeviceKind.Mouse, string.Empty),
        };

        var snapshot = DeviceInventorySnapshot.Classify(entries);

        Assert.Equal(6, snapshot.Entries.Count);
        Assert.Equal(5, snapshot.PresentDevices.Count);
        var ghost = Assert.Single(snapshot.GhostDevices);
        Assert.Equal(@"HID\VID_046D&PID_C31C\4", ghost.InstanceId);
        Assert.True(ghost.IsGhost);
        Assert.Same(snapshot.GhostDevices, snapshot.OfflineDevices);

        Assert.Equal(2, snapshot.ActiveDuplicates.Count);
        Assert.Contains(
            snapshot.ActiveDuplicates,
            entry => entry.InstanceId == @"HID\VID_046D&PID_C31C\1" && entry.IsActiveDuplicate);
        Assert.Contains(snapshot.ActiveDuplicates, entry => entry.InstanceId == @"HID\VID_046D&PID_C31C\2");
        Assert.DoesNotContain(snapshot.ActiveDuplicates, entry => entry.Kind == InputDeviceKind.Keyboard);
        Assert.DoesNotContain(snapshot.ActiveDuplicates, entry => entry.HardwareId.Length == 0);
        Assert.Same(snapshot.ActiveDuplicates, snapshot.DuplicateDevices);
        Assert.True(snapshot.HasGhostDevices);
        Assert.True(snapshot.HasActiveDuplicates);
        Assert.True(snapshot.HasCleanupCandidates);
    }

    [Theory]
    [InlineData(@"hid\\vid_046d&pid_c31c", @"HID\VID_046D&PID_C31C")]
    [InlineData("  HID\\VID_046D&PID_C31C  ", @"HID\VID_046D&PID_C31C")]
    [InlineData("HID/VID_046D&PID_C31C", "HID/VID_046D&PID_C31C")]
    [InlineData("", "")]
    [InlineData("   ", "")]
    [InlineData(null, "")]
    public void NormalizeHardwareId_TrimsCaseAndRepeatedSeparators(string? input, string expected)
    {
        Assert.Equal(expected, DeviceInventoryClassifier.NormalizeHardwareId(input));
    }

    [Fact]
    public void Classify_NullEntries_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => DeviceInventoryClassifier.Classify(null!));
    }

    // ---- ghost removal --------------------------------------------------------------------

    [Fact]
    public void RemoveGhost_OfflineDevice_CallsExecutorWithoutWritingBackup()
    {
        using var scenario = new DuplicateScenario();

        var result = scenario.Service.RemoveGhost(scenario.Ghost);

        Assert.True(result.Success);
        Assert.False(result.Cancelled);
        Assert.Null(result.BackupPath);
        var removed = Assert.Single(scenario.Executor.Removed);
        Assert.Equal(scenario.Ghost.InstanceId, removed.InstanceId);
        Assert.False(Directory.Exists(scenario.BackupDirectory));
    }

    [Fact]
    public void RemoveGhost_PresentDevice_IsRejectedWithoutCallingExecutor()
    {
        using var scenario = new DuplicateScenario();

        var result = scenario.Service.RemoveGhost(scenario.First);

        Assert.False(result.Success);
        Assert.Contains("currently present", result.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(scenario.Executor.Removed);
        Assert.False(Directory.Exists(scenario.BackupDirectory));
    }

    [Fact]
    public void RemoveGhost_ExecutorFailure_ReturnsFailure()
    {
        using var scenario = new DuplicateScenario();
        scenario.Executor.Result = DeviceRemovalResult.Fail("pnputil failed.");

        var result = scenario.Service.RemoveGhost(scenario.Ghost);

        Assert.False(result.Success);
        Assert.Equal("pnputil failed.", result.Error);
        Assert.Single(scenario.Executor.Removed);
    }

    [Fact]
    public void RemoveGhost_ExecutorException_ReturnsFailure()
    {
        using var scenario = new DuplicateScenario();
        scenario.Executor.Exception = new InvalidOperationException("boom");

        var result = scenario.Service.RemoveGhost(scenario.Ghost);

        Assert.False(result.Success);
        Assert.Contains("boom", result.Error, StringComparison.Ordinal);
    }

    // ---- active duplicate removal ---------------------------------------------------------

    [Fact]
    public void RemoveActiveDuplicate_WithoutConfirmation_IsRejectedWithoutBackupOrExecutor()
    {
        using var scenario = new DuplicateScenario();

        var result = scenario.Service.RemoveActiveDuplicate(scenario.Target, confirmed: false);

        Assert.False(result.Success);
        Assert.Contains("confirmation", result.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Null(result.BackupPath);
        Assert.Empty(scenario.Executor.Removed);
        Assert.False(Directory.Exists(scenario.BackupDirectory));
    }

    [Fact]
    public void RemoveActiveDuplicate_NonDuplicateOrNotPresent_IsRejected()
    {
        using var scenario = new DuplicateScenario();
        var unique = Entry(@"HID\VID_1234&PID_5678\9", hardwareId: @"HID\VID_1234&PID_5678");

        var notDuplicate = scenario.Service.RemoveActiveDuplicate(unique, confirmed: true);
        var notPresent = scenario.Service.RemoveActiveDuplicate(scenario.Ghost, confirmed: true);

        Assert.False(notDuplicate.Success);
        Assert.Contains("not an active duplicate", notDuplicate.Error, StringComparison.OrdinalIgnoreCase);
        Assert.False(notPresent.Success);
        Assert.Contains("not present", notPresent.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(scenario.Executor.Removed);
        Assert.False(Directory.Exists(scenario.BackupDirectory));
    }

    [Fact]
    public void RemoveActiveDuplicate_Confirmed_WritesInventoryBackupBeforeExecutorAndReturnsPath()
    {
        using var scenario = new DuplicateScenario();
        string? backupPathAtExecution = null;
        var backupJson = string.Empty;
        scenario.Executor.Handler = entry =>
        {
            var files = Directory.Exists(scenario.BackupDirectory)
                ? Directory.GetFiles(scenario.BackupDirectory, "*.json")
                : Array.Empty<string>();
            backupPathAtExecution = Assert.Single(files);
            backupJson = File.ReadAllText(backupPathAtExecution);
            return DeviceRemovalResult.Ok("removed duplicate.");
        };

        var result = scenario.Service.RemoveActiveDuplicate(scenario.Target, confirmed: true);

        Assert.True(result.Success);
        Assert.False(result.Cancelled);
        Assert.Null(result.Error);
        Assert.Equal("removed duplicate.", result.Message);
        Assert.NotNull(backupPathAtExecution);
        Assert.Equal(backupPathAtExecution, result.BackupPath);
        Assert.NotNull(result.BackupPath);
        Assert.True(File.Exists(result.BackupPath));
        Assert.Equal(Path.GetFullPath(scenario.BackupDirectory), Path.GetDirectoryName(result.BackupPath));
        Assert.Equal(1, scenario.Provider.ScanCount);
        var removed = Assert.Single(scenario.Executor.Removed);
        Assert.Equal(scenario.Target.InstanceId, removed.InstanceId);

        using var document = JsonDocument.Parse(backupJson);
        var root = document.RootElement;
        Assert.Equal(1, root.GetProperty("schemaVersion").GetInt32());
        Assert.Equal("active-duplicate-removal", root.GetProperty("reason").GetString());
        Assert.Equal(FixedNow, root.GetProperty("createdAtUtc").GetDateTimeOffset());
        Assert.Equal(
            scenario.Target.InstanceId,
            root.GetProperty("targetDevice").GetProperty("instanceId").GetString());

        var devices = root.GetProperty("devices").EnumerateArray().ToArray();
        Assert.Equal(3, devices.Length);
        Assert.Contains(devices, device => device.GetProperty("instanceId").GetString() == scenario.First.InstanceId);
        Assert.Contains(devices, device => device.GetProperty("instanceId").GetString() == scenario.Second.InstanceId);
        Assert.Contains(devices, device => device.GetProperty("instanceId").GetString() == scenario.Ghost.InstanceId);
        Assert.All(devices, device => Assert.Equal("Mouse", device.GetProperty("kind").GetString()));
    }

    [Fact]
    public void RemoveActiveDuplicate_BackupWriteFailure_AbortsWithoutCallingExecutor()
    {
        using var scenario = new DuplicateScenario();
        File.WriteAllText(scenario.BackupDirectory, "not a directory");

        var result = scenario.Service.RemoveActiveDuplicate(scenario.Target, confirmed: true);

        Assert.False(result.Success);
        Assert.Null(result.BackupPath);
        Assert.Contains("backup", result.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(scenario.Executor.Removed);
    }

    [Fact]
    public void RemoveActiveDuplicate_ExecutorFailure_StillReportsBackupPath()
    {
        using var scenario = new DuplicateScenario();
        scenario.Executor.Result = DeviceRemovalResult.Fail("pnputil failed.");

        var result = scenario.Service.RemoveActiveDuplicate(scenario.Target, confirmed: true);

        Assert.False(result.Success);
        Assert.Equal("pnputil failed.", result.Error);
        Assert.NotNull(result.BackupPath);
        Assert.True(File.Exists(result.BackupPath));
    }

    [Fact]
    public void RemoveActiveDuplicate_ExecutorCancelled_StillReportsBackupPath()
    {
        using var scenario = new DuplicateScenario();
        scenario.Executor.Result = DeviceRemovalResult.Cancel("UAC prompt cancelled.");

        var result = scenario.Service.RemoveActiveDuplicate(scenario.Target, confirmed: true);

        Assert.False(result.Success);
        Assert.True(result.Cancelled);
        Assert.Equal("UAC prompt cancelled.", result.Error);
        Assert.NotNull(result.BackupPath);
        Assert.True(File.Exists(result.BackupPath));
    }

    [Fact]
    public void RemoveActiveDuplicate_ExecutorException_StillReportsBackupPath()
    {
        using var scenario = new DuplicateScenario();
        scenario.Executor.Exception = new InvalidOperationException("boom");

        var result = scenario.Service.RemoveActiveDuplicate(scenario.Target, confirmed: true);

        Assert.False(result.Success);
        Assert.Contains("boom", result.Error, StringComparison.Ordinal);
        Assert.NotNull(result.BackupPath);
        Assert.True(File.Exists(result.BackupPath));
    }

    // ---- scan ------------------------------------------------------------------------------

    [Fact]
    public void Scan_DelegatesToProviderAndClassifies()
    {
        using var scenario = new DuplicateScenario();

        var snapshot = scenario.Service.Scan();

        Assert.Equal(1, scenario.Provider.ScanCount);
        Assert.Equal(2, snapshot.ActiveDuplicates.Count);
        Assert.Single(snapshot.GhostDevices);
    }

    [Fact]
    public void Scan_ProviderException_ReturnsEmptySnapshot()
    {
        using var temp = new TempDirectory();
        var provider = new FakeInventory { ScanException = new InvalidOperationException("registry failed") };
        var service = new WindowsDeviceCleanupService(
            provider,
            new FakeExecutor(),
            new DeviceCleanupOptions { BackupDirectory = Path.Combine(temp.Path, "backups") });

        var snapshot = service.Scan();

        Assert.Empty(snapshot.Entries);
        Assert.Empty(snapshot.GhostDevices);
        Assert.Empty(snapshot.ActiveDuplicates);
    }

    // ---- pnputil executor ------------------------------------------------------------------

    [Fact]
    public void Remove_Elevated_RunsPnputilDirectlyWithoutUac()
    {
        ProcessStartInfo? captured = null;
        var executor = new PnpUtilDeviceRemovalExecutor(
            isElevated: () => true,
            processRunner: info =>
            {
                captured = info;
                return new DeviceRemovalProcessResult(0);
            });

        var result = executor.Remove(Entry(@"HID\VID_046D&PID_C31C\1"));

        Assert.True(result.Success);
        Assert.NotNull(captured);
        Assert.Equal("pnputil.exe", captured!.FileName);
        Assert.Equal("/remove-device \"HID\\VID_046D&PID_C31C\\1\"", captured.Arguments);
        Assert.False(captured.UseShellExecute);
        Assert.True(captured.CreateNoWindow);
        Assert.Equal(ProcessWindowStyle.Hidden, captured.WindowStyle);
        Assert.True(string.IsNullOrEmpty(captured.Verb));
    }

    [Fact]
    public void Remove_NotElevated_UsesRunAsUacPrompt()
    {
        ProcessStartInfo? captured = null;
        var executor = new PnpUtilDeviceRemovalExecutor(
            isElevated: () => false,
            processRunner: info =>
            {
                captured = info;
                return new DeviceRemovalProcessResult(0);
            });

        var result = executor.Remove(Entry(@"HID\VID_046D&PID_C31C\1"));

        Assert.True(result.Success);
        Assert.NotNull(captured);
        Assert.True(captured!.UseShellExecute);
        Assert.Equal("runas", captured.Verb);
        Assert.False(captured.CreateNoWindow);
        Assert.Equal(ProcessWindowStyle.Normal, captured.WindowStyle);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("HID\\VID_1\"\\2")]
    [InlineData("HID\\VID_1\\2\n3")]
    [InlineData("HID\\VID_1\\2\r3")]
    [InlineData("HID\\VID_1\\2\0" + "3")]
    public void Remove_InvalidInstanceId_IsRejectedWithoutStartingProcess(string instanceId)
    {
        var started = false;
        var executor = new PnpUtilDeviceRemovalExecutor(
            isElevated: () => true,
            processRunner: _ =>
            {
                started = true;
                return new DeviceRemovalProcessResult(0);
            });

        var result = executor.Remove(Entry(instanceId));

        Assert.False(result.Success);
        Assert.False(started);
        Assert.Contains("invalid", result.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Remove_ProcessCancelled_ReturnsCancelledResult()
    {
        var executor = new PnpUtilDeviceRemovalExecutor(
            isElevated: () => false,
            processRunner: _ => new DeviceRemovalProcessResult(-1, Cancelled: true, Error: "UAC cancelled."));

        var result = executor.Remove(Entry(@"HID\VID_046D&PID_C31C\1"));

        Assert.False(result.Success);
        Assert.True(result.Cancelled);
        Assert.Equal("UAC cancelled.", result.Error);
    }

    [Fact]
    public void Remove_NonZeroExitCode_ReturnsFailureWithErrorOrExitCode()
    {
        var withError = new PnpUtilDeviceRemovalExecutor(
            isElevated: () => true,
            processRunner: _ => new DeviceRemovalProcessResult(5, Error: "Access is denied."));
        var withoutError = new PnpUtilDeviceRemovalExecutor(
            isElevated: () => true,
            processRunner: _ => new DeviceRemovalProcessResult(5));

        var failed = withError.Remove(Entry(@"HID\VID_046D&PID_C31C\1"));
        var coded = withoutError.Remove(Entry(@"HID\VID_046D&PID_C31C\1"));

        Assert.False(failed.Success);
        Assert.Equal("Access is denied.", failed.Error);
        Assert.False(coded.Success);
        Assert.Contains("exit code 5", coded.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Remove_ProcessRunnerThrows_ReturnsFailure()
    {
        var executor = new PnpUtilDeviceRemovalExecutor(
            isElevated: () => true,
            processRunner: _ => throw new InvalidOperationException("process failure"));

        var result = executor.Remove(Entry(@"HID\VID_046D&PID_C31C\1"));

        Assert.False(result.Success);
        Assert.Contains("process failure", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void Remove_ElevationCheckThrows_ReturnsFailure()
    {
        var executor = new PnpUtilDeviceRemovalExecutor(
            isElevated: () => throw new InvalidOperationException("identity failed"),
            processRunner: _ => new DeviceRemovalProcessResult(0));

        var result = executor.Remove(Entry(@"HID\VID_046D&PID_C31C\1"));

        Assert.False(result.Success);
        Assert.Contains("identity failed", result.Error, StringComparison.Ordinal);
    }

    // ---- real Windows inventory scan -------------------------------------------------------

    [Fact]
    public void WindowsDeviceInventoryProvider_Scan_ReturnsConsistentClassification()
    {
        var provider = new WindowsDeviceInventoryProvider();

        var snapshot = provider.Scan();

        Assert.Equal(snapshot.Entries.Count, snapshot.PresentDevices.Count + snapshot.GhostDevices.Count);
        Assert.All(snapshot.Entries, entry =>
        {
            Assert.False(string.IsNullOrWhiteSpace(entry.InstanceId));
            Assert.False(string.IsNullOrWhiteSpace(entry.DisplayName));
            Assert.False(string.IsNullOrWhiteSpace(entry.HardwareId));
        });
        Assert.All(snapshot.GhostDevices, entry => Assert.False(entry.IsPresent));
        Assert.All(snapshot.ActiveDuplicates, entry =>
        {
            Assert.True(entry.IsPresent);
            Assert.True(entry.IsActiveDuplicate);
        });
    }
}
