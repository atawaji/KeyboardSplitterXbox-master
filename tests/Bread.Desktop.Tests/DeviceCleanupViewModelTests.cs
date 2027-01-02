namespace Bread.Desktop.Tests;

using Bread.Application;
using Bread.Application.Tests;
using Bread.Core.Emulation;
using Bread.Core.Input;
using Bread.Desktop.ViewModels;

public class DeviceCleanupViewModelTests
{
    private static BreadHostOptions TwoSlotOptions(HostFixture fixture) => new()
    {
        PresetsFilePath = fixture.Options.PresetsFilePath,
        GameProfilesFilePath = fixture.Options.GameProfilesFilePath,
        MappingProfilesFilePath = fixture.Options.MappingProfilesFilePath,
        TrajectoriesFilePath = fixture.Options.TrajectoriesFilePath,
        MacrosFilePath = fixture.Options.MacrosFilePath,
        GameProfilePollInterval = fixture.Options.GameProfilePollInterval,
        InitialSlotCount = 2,
        EmulationManagerOptions = new EmulationManagerOptions
        {
            SuggestInputDevicesForNewSlots = false,
            MinimumStartStopInterval = TimeSpan.Zero,
        },
    };

    private static DeviceInventoryEntry Entry(
        string instanceId,
        bool present,
        string displayName,
        InputDeviceKind kind = InputDeviceKind.Mouse,
        string hardwareId = @"HID\VID_046D&PID_C31C") =>
        new(instanceId, displayName, kind, hardwareId, present);

    private static DeviceInventorySnapshot DuplicateScenario(out DeviceInventoryEntry first, out DeviceInventoryEntry second)
    {
        first = Entry(@"HID\VID_046D&PID_C31C\1", present: true, "Mouse One");
        second = Entry(@"HID\VID_046D&PID_C31C\2", present: true, "Mouse Two");
        return DeviceInventorySnapshot.Classify(new[] { first, second });
    }

    [Fact]
    public void Constructor_ScansCleanup_AndExposesGhostAndDuplicateRows()
    {
        using var fixture = new HostFixture();
        var ghost = Entry(@"HID\VID_046D&PID_C31C\ghost", present: false, "Ghost Mouse");
        fixture.DeviceCleanup.Inventory = DuplicateScenario(out _, out _);
        fixture.DeviceCleanup.Inventory = DeviceInventorySnapshot.Classify(
            fixture.DeviceCleanup.Inventory.Entries.Append(ghost));
        using var host = fixture.CreateHost(TwoSlotOptions(fixture));
        var status = new StatusRecorder();
        using var vm = new DeviceAssignmentsViewModel(host, status.Report);

        Assert.True(vm.HasDeviceCleanup);
        Assert.True(vm.HasGhostDevices);
        Assert.True(vm.HasDuplicateDevices);
        Assert.True(vm.HasCleanupCandidates);
        Assert.Null(vm.DeviceCleanupError);
        Assert.False(vm.HasDeviceCleanupError);
        Assert.Null(vm.LastDeviceBackupPath);
        Assert.False(vm.HasLastDeviceBackupPath);
        Assert.Equal("1 ghost/offline device detected.", vm.GhostDevicesSummary);
        Assert.Equal("2 active duplicate devices detected.", vm.DuplicateDevicesSummary);
        Assert.True(fixture.DeviceCleanup.ScanCount >= 1);

        var ghostRow = Assert.Single(vm.GhostDevices);
        Assert.False(ghostRow.RequiresConfirmation);
        Assert.True(ghostRow.IsConfirmed);
        Assert.True(ghostRow.RemoveCommand.CanExecute(null));
        Assert.Equal("Ghost Mouse", ghostRow.DisplayName);
        Assert.Equal("Mouse", ghostRow.KindText);
        Assert.Equal("Ghost Mouse (Mouse)", ghostRow.DisplayNameWithKind);
        Assert.Contains(@"HID\VID_046D&PID_C31C", ghostRow.DetailText);
        Assert.Equal("Remove ghost", ghostRow.ActionText);

        Assert.Equal(2, vm.DuplicateDevices.Count);
        Assert.Same(vm.DuplicateDevices, vm.ActiveDuplicates);
        foreach (var row in vm.DuplicateDevices)
        {
            Assert.True(row.RequiresConfirmation);
            Assert.False(row.IsConfirmed);
            Assert.False(row.RemoveCommand.CanExecute(null));
            Assert.Equal("Remove active duplicate", row.ActionText);
            Assert.Contains("I confirm removing active duplicate", row.ConfirmationText);
        }
    }

    [Fact]
    public void ActiveDuplicate_RequiresConfirmation_ThenRemovesWithBackupPath()
    {
        using var fixture = new HostFixture();
        fixture.DeviceCleanup.Inventory = DuplicateScenario(out _, out _);
        fixture.DeviceCleanup.DuplicateBackupPath = @"C:\Temp\bread-backups\device-inventory.json";
        using var host = fixture.CreateHost(TwoSlotOptions(fixture));
        var status = new StatusRecorder();
        using var vm = new DeviceAssignmentsViewModel(host, status.Report);

        var row = vm.DuplicateDevices[0];
        Assert.False(row.RemoveCommand.CanExecute(null));
        row.RemoveCommand.Execute(null);
        Assert.Empty(fixture.DeviceCleanup.RemovedDuplicates);

        row.IsConfirmed = true;
        Assert.True(row.RemoveCommand.CanExecute(null));
        row.RemoveCommand.Execute(null);

        var removal = Assert.Single(fixture.DeviceCleanup.RemovedDuplicates);
        Assert.Equal(row.InstanceId, removal.Entry.InstanceId);
        Assert.True(removal.Confirmed);
        Assert.False(status.Last.IsError);
        Assert.Contains("Removed active duplicate", status.Last.Message, StringComparison.Ordinal);
        Assert.Contains(fixture.DeviceCleanup.DuplicateBackupPath, status.Last.Message, StringComparison.Ordinal);
        Assert.Equal(fixture.DeviceCleanup.DuplicateBackupPath, vm.LastDeviceBackupPath);
        Assert.True(vm.HasLastDeviceBackupPath);
        Assert.Empty(vm.DuplicateDevices);
        Assert.False(vm.HasDuplicateDevices);
    }

    [Fact]
    public void ActiveDuplicate_Cancelled_KeepsBackupPathAndReportsError()
    {
        using var fixture = new HostFixture();
        fixture.DeviceCleanup.Inventory = DuplicateScenario(out _, out _);
        fixture.DeviceCleanup.DuplicateResult =
            DeviceRemovalResult.Cancel("UAC prompt cancelled.") with
            {
                BackupPath = @"C:\Temp\bread-backups\device-inventory.json",
            };
        using var host = fixture.CreateHost(TwoSlotOptions(fixture));
        var status = new StatusRecorder();
        using var vm = new DeviceAssignmentsViewModel(host, status.Report);

        var row = vm.DuplicateDevices[0];
        row.IsConfirmed = true;
        row.RemoveCommand.Execute(null);

        var removal = Assert.Single(fixture.DeviceCleanup.RemovedDuplicates);
        Assert.True(removal.Confirmed);
        Assert.True(status.Last.IsError);
        Assert.Equal("UAC prompt cancelled.", status.Last.Message);
        Assert.Equal(@"C:\Temp\bread-backups\device-inventory.json", vm.LastDeviceBackupPath);
        Assert.True(vm.HasLastDeviceBackupPath);
        Assert.Equal(2, vm.DuplicateDevices.Count);
        Assert.True(vm.HasDuplicateDevices);
    }

    [Fact]
    public void GhostDevice_RemovesDirectly_AndRescanPicksUpInventoryChanges()
    {
        using var fixture = new HostFixture();
        var ghost = Entry(
            @"HID\VID_046D&PID_C31C\ghost",
            present: false,
            "Ghost Keyboard",
            InputDeviceKind.Keyboard);
        fixture.DeviceCleanup.Inventory = DeviceInventorySnapshot.Classify(new[] { ghost });
        using var host = fixture.CreateHost(TwoSlotOptions(fixture));
        var status = new StatusRecorder();
        using var vm = new DeviceAssignmentsViewModel(host, status.Report);

        var row = Assert.Single(vm.GhostDevices);
        Assert.Equal("Keyboard", row.KindText);
        Assert.True(row.RemoveCommand.CanExecute(null));
        row.RemoveCommand.Execute(null);

        var removed = Assert.Single(fixture.DeviceCleanup.RemovedGhosts);
        Assert.Equal(ghost.InstanceId, removed.InstanceId);
        Assert.False(status.Last.IsError);
        Assert.Contains("Removed ghost device", status.Last.Message, StringComparison.Ordinal);
        Assert.Empty(vm.GhostDevices);
        Assert.False(vm.HasGhostDevices);
        Assert.False(vm.HasCleanupCandidates);
        Assert.Null(vm.LastDeviceBackupPath);

        var scansBefore = fixture.DeviceCleanup.ScanCount;
        Assert.True(vm.RefreshDeviceCleanupCommand.CanExecute(null));
        var nextGhost = Entry(@"HID\VID_1234&PID_5678\ghost2", present: false, "Another Ghost");
        fixture.DeviceCleanup.Inventory = DeviceInventorySnapshot.Classify(new[] { nextGhost });
        vm.RefreshDeviceCleanupCommand.Execute(null);

        Assert.True(fixture.DeviceCleanup.ScanCount > scansBefore);
        var rescanned = Assert.Single(vm.GhostDevices);
        Assert.Equal("Another Ghost", rescanned.DisplayName);
    }

    [Fact]
    public void RemovalFailureCancelAndException_ReportErrorsAndKeepRows()
    {
        using var fixture = new HostFixture();
        var ghost = Entry(@"HID\VID_046D&PID_C31C\ghost", present: false, "Ghost Mouse");
        fixture.DeviceCleanup.Inventory = DeviceInventorySnapshot.Classify(new[] { ghost });
        using var host = fixture.CreateHost(TwoSlotOptions(fixture));
        var status = new StatusRecorder();
        using var vm = new DeviceAssignmentsViewModel(host, status.Report);

        fixture.DeviceCleanup.GhostResult = DeviceRemovalResult.Fail("pnputil failed.");
        vm.GhostDevices[0].RemoveCommand.Execute(null);
        Assert.True(status.Last.IsError);
        Assert.Equal("pnputil failed.", status.Last.Message);
        Assert.Single(vm.GhostDevices);
        Assert.Null(vm.LastDeviceBackupPath);

        fixture.DeviceCleanup.GhostResult = DeviceRemovalResult.Cancel("UAC prompt cancelled.");
        vm.GhostDevices[0].RemoveCommand.Execute(null);
        Assert.True(status.Last.IsError);
        Assert.Equal("UAC prompt cancelled.", status.Last.Message);
        Assert.Single(vm.GhostDevices);

        fixture.DeviceCleanup.GhostResult = null;
        fixture.DeviceCleanup.RemovalException = new InvalidOperationException("boom");
        vm.GhostDevices[0].RemoveCommand.Execute(null);
        Assert.True(status.Last.IsError);
        Assert.Contains("Device removal failed: boom", status.Last.Message, StringComparison.Ordinal);
        Assert.Single(vm.GhostDevices);
    }

    [Fact]
    public void RescanFailure_ReportsErrorAndClearsRows_ThenRecovers()
    {
        using var fixture = new HostFixture();
        var ghost = Entry(@"HID\VID_046D&PID_C31C\ghost", present: false, "Ghost Mouse");
        fixture.DeviceCleanup.Inventory = DeviceInventorySnapshot.Classify(new[] { ghost });
        using var host = fixture.CreateHost(TwoSlotOptions(fixture));
        var status = new StatusRecorder();
        using var vm = new DeviceAssignmentsViewModel(host, status.Report);
        Assert.Single(vm.GhostDevices);

        fixture.DeviceCleanup.ScanException = new InvalidOperationException("scan exploded");
        vm.RefreshDeviceCleanupCommand.Execute(null);
        Assert.True(status.Last.IsError);
        Assert.Contains("scan exploded", status.Last.Message, StringComparison.Ordinal);
        Assert.Equal("scan exploded", vm.DeviceCleanupError);
        Assert.True(vm.HasDeviceCleanupError);
        Assert.Empty(vm.GhostDevices);
        Assert.False(vm.HasCleanupCandidates);

        fixture.DeviceCleanup.ScanException = null;
        fixture.DeviceCleanup.Inventory = DeviceInventorySnapshot.Classify(new[] { ghost });
        vm.RefreshDeviceCleanupCommand.Execute(null);
        Assert.Null(vm.DeviceCleanupError);
        Assert.False(vm.HasDeviceCleanupError);
        Assert.Single(vm.GhostDevices);
    }

    [Fact]
    public void WithoutCleanupService_HidesCleanupUiAndDisablesRescan()
    {
        using var fixture = new HostFixture();
        using var host = fixture.CreateHost(TwoSlotOptions(fixture), includeDeviceCleanup: false);
        Assert.Null(host.DeviceCleanup);
        var status = new StatusRecorder();
        using var vm = new DeviceAssignmentsViewModel(host, status.Report);

        Assert.False(vm.HasDeviceCleanup);
        Assert.False(vm.HasGhostDevices);
        Assert.False(vm.HasDuplicateDevices);
        Assert.False(vm.HasCleanupCandidates);
        Assert.False(vm.RefreshDeviceCleanupCommand.CanExecute(null));
        Assert.Equal(0, fixture.DeviceCleanup.ScanCount);
        Assert.Empty(vm.GhostDevices);
        Assert.Empty(vm.DuplicateDevices);
    }
}
