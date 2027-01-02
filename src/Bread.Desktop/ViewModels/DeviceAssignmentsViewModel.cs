namespace Bread.Desktop.ViewModels;

using System.Collections.ObjectModel;
using Bread.Application;
using Bread.Core.Common;
using Bread.Core.Emulation;
using Bread.Core.Input;
using Bread.Desktop.Commands;

/// <summary>One selectable mapping profile for a device-specific layer.</summary>
public sealed record LayerProfileOption(string? ProfileId, string DisplayName);

/// <summary>One known physical keyboard or mouse offered in the assignment pickers.</summary>
public sealed class DeviceOptionViewModel : ObservableObject
{
    private bool _isSelected;

    public DeviceOptionViewModel(string key, string name, InputDeviceKind kind)
    {
        Key = key;
        Name = name;
        Kind = kind;
    }

    public string Key { get; }

    public string Name { get; }

    public InputDeviceKind Kind { get; }

    public string KindText => Kind == InputDeviceKind.Keyboard ? "Keyboard" : "Mouse";

    public string DisplayName => $"{Name} ({KindText})";

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }
}

/// <summary>One device binding row for a slot with enable, share, layer and remove controls.</summary>
public sealed class DeviceBindingViewModel : ObservableObject
{
    private readonly DeviceAssignmentsViewModel _owner;
    private readonly IReadOnlyList<LayerProfileOption> _layerOptions;
    private bool _enabled;
    private bool _shared;
    private LayerProfileOption _selectedLayer;

    public DeviceBindingViewModel(
        DeviceAssignmentsViewModel owner,
        uint slotNumber,
        DeviceAssignment binding,
        IReadOnlyList<LayerProfileOption> layerOptions,
        int slotsUsing)
    {
        _owner = owner;
        _layerOptions = layerOptions;
        SlotNumber = slotNumber;
        DeviceKey = binding.DeviceKey;
        DeviceName = string.IsNullOrWhiteSpace(binding.DeviceName) ? binding.DeviceKey : binding.DeviceName;
        Kind = binding.Kind;
        _enabled = binding.Enabled;
        _shared = binding.Shared;
        SlotsUsing = slotsUsing;
        _selectedLayer = layerOptions.FirstOrDefault(option =>
                string.Equals(option.ProfileId, binding.MappingProfileId, StringComparison.OrdinalIgnoreCase))
            ?? layerOptions[0];
        RemoveCommand = new RelayCommand(Remove);
    }

    public RelayCommand RemoveCommand { get; }

    private void Remove()
    {
        var result = _owner.Host.RemoveDeviceFromSlot(SlotNumber, DeviceKey);
        _owner.ReportMutation(result, $"{DeviceName} removed from slot {SlotNumber}.");
        _owner.RefreshFromHost();
    }

    public uint SlotNumber { get; }

    public string DeviceKey { get; }

    public string DeviceName { get; }

    public InputDeviceKind Kind { get; }

    public string KindText => Kind == InputDeviceKind.Keyboard ? "Keyboard" : "Mouse";

    public int SlotsUsing { get; }

    public IReadOnlyList<LayerProfileOption> LayerOptions => _layerOptions;

    public bool Enabled
    {
        get => _enabled;
        set
        {
            if (_enabled == value)
            {
                return;
            }

            var result = _owner.Host.SetDeviceAssignmentEnabled(SlotNumber, DeviceKey, value);
            _enabled = value;
            OnPropertyChanged();
            _owner.ReportMutation(result, $"{DeviceName} {(value ? "enabled" : "disabled")} for slot {SlotNumber}.");
            _owner.RefreshFromHost();
        }
    }

    public bool Shared
    {
        get => _shared;
        set
        {
            if (_shared == value)
            {
                return;
            }

            var result = _owner.Host.SetDeviceAssignmentShared(SlotNumber, DeviceKey, value);
            if (!result.Success)
            {
                OnPropertyChanged();
            }

            _owner.ReportMutation(
                result,
                value
                    ? $"{DeviceName} marked shareable for slot {SlotNumber}."
                    : $"{DeviceName} marked exclusive to slot {SlotNumber}.");
            _owner.RefreshFromHost();
        }
    }

    public LayerProfileOption SelectedLayer
    {
        get => _selectedLayer;
        set
        {
            if (value is null || ReferenceEquals(_selectedLayer, value))
            {
                return;
            }

            var result = _owner.Host.SetDeviceAssignmentLayer(SlotNumber, DeviceKey, value.ProfileId);
            _selectedLayer = value;
            OnPropertyChanged();
            _owner.ReportMutation(
                result,
                value.ProfileId is null
                    ? $"{DeviceName} layer cleared for slot {SlotNumber}."
                    : $"{DeviceName} layer set to '{value.DisplayName}' for slot {SlotNumber}.");
            _owner.RefreshFromHost();
        }
    }

    /// <summary>Distinguishes actually-shared bindings from bindings that are merely shareable.</summary>
    public string SharingStateText => SlotsUsing > 1
        ? $"Shared across {SlotsUsing} slots"
        : Shared ? "Shareable (exclusive now)" : "Exclusive";

    public bool IsSharedNow => SlotsUsing > 1;

    public string LayerSummary => SelectedLayer.ProfileId is null
        ? "No device layer"
        : $"Layer: {SelectedLayer.DisplayName}";
}

/// <summary>One slot card listing every device binding it owns.</summary>
public sealed class SlotDeviceAssignmentsViewModel : ObservableObject
{
    public SlotDeviceAssignmentsViewModel(uint slotNumber, IEnumerable<DeviceBindingViewModel> bindings)
    {
        SlotNumber = slotNumber;
        Bindings = new ObservableCollection<DeviceBindingViewModel>(bindings);
    }

    public uint SlotNumber { get; }

    public string SlotTitle => $"Slot #{SlotNumber}";

    public ObservableCollection<DeviceBindingViewModel> Bindings { get; }

    public bool HasBindings => Bindings.Count > 0;

    public string Summary => Bindings.Count == 0
        ? "No devices assigned"
        : $"{Bindings.Count} device(s): {string.Join(", ", Bindings.Select(binding => binding.DeviceName))}";
}

/// <summary>Saved reusable device group row.</summary>
public sealed class DeviceGroupItemViewModel
{
    public DeviceGroupItemViewModel(DeviceGroup group)
    {
        Id = group.Id;
        Name = group.Name;
        DeviceSummary = group.Devices.Count == 0
            ? "Empty group"
            : string.Join(", ", group.Devices.Select(device =>
                device.Shared ? $"{device.DeviceName} (shared)" : device.DeviceName));
    }

    public string Id { get; }

    public string Name { get; }

    public string DeviceSummary { get; }
}

/// <summary>Saved reusable assignment configuration row.</summary>
public sealed class DeviceConfigurationItemViewModel
{
    public DeviceConfigurationItemViewModel(DeviceAssignmentConfiguration configuration)
    {
        Id = configuration.Id;
        Name = configuration.Name;
        Summary = configuration.Slots.Count == 0
            ? "Empty configuration"
            : string.Join("; ", configuration.Slots.Select(slot =>
                $"Slot {slot.SlotNumber}: {(slot.Devices.Count == 0 ? "none" : string.Join(", ", slot.Devices.Select(device => device.DeviceName)))}"));
    }

    public string Id { get; }

    public string Name { get; }

    public string Summary { get; }
}

/// <summary>Slot checkbox used when capturing a reusable assignment configuration.</summary>
public sealed class ConfigurationSlotOptionViewModel : ObservableObject
{
    private bool _isSelected;

    public ConfigurationSlotOptionViewModel(uint slotNumber, bool isSelected)
    {
        SlotNumber = slotNumber;
        _isSelected = isSelected;
    }

    public uint SlotNumber { get; }

    public string Label => $"Slot {SlotNumber}";

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }
}

/// <summary>One ghost/offline or active duplicate device offered for cleanup.</summary>
public sealed class DeviceCleanupEntryViewModel : ObservableObject
{
    private readonly DeviceAssignmentsViewModel _owner;
    private bool _isConfirmed;

    public DeviceCleanupEntryViewModel(
        DeviceAssignmentsViewModel owner,
        DeviceInventoryEntry entry,
        bool requiresConfirmation)
    {
        _owner = owner ?? throw new ArgumentNullException(nameof(owner));
        Entry = entry ?? throw new ArgumentNullException(nameof(entry));
        RequiresConfirmation = requiresConfirmation;
        _isConfirmed = !requiresConfirmation;
        RemoveCommand = new RelayCommand(Remove, () => !RequiresConfirmation || IsConfirmed);
    }

    public DeviceInventoryEntry Entry { get; }

    public string InstanceId => Entry.InstanceId;

    public string DisplayName => string.IsNullOrWhiteSpace(Entry.DisplayName) ? Entry.InstanceId : Entry.DisplayName;

    public string HardwareId => Entry.HardwareId;

    public InputDeviceKind Kind => Entry.Kind;

    public string KindText => Kind == InputDeviceKind.Keyboard ? "Keyboard" : "Mouse";

    public string DisplayNameWithKind => $"{DisplayName} ({KindText})";

    public string DetailText => $"{InstanceId} · {HardwareId}";

    public bool RequiresConfirmation { get; }

    public string ActionText => RequiresConfirmation ? "Remove active duplicate" : "Remove ghost";

    public string ConfirmationText => $"I confirm removing active duplicate {DisplayName}";

    public bool IsConfirmed
    {
        get => _isConfirmed;
        set
        {
            if (SetProperty(ref _isConfirmed, value))
            {
                RemoveCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public RelayCommand RemoveCommand { get; }

    private void Remove() => _owner.RemoveCleanupEntry(this);
}

/// <summary>
/// Multi-device assignment page view model: per-slot device bindings with independent
/// enable/disable and shared/exclusive state, device-layer profile selection, reusable device
/// groups and reusable slot assignment configurations. All mutations go through
/// <see cref="BreadHost"/> so validation, persistence and live routing stay in one place.
/// </summary>
public sealed class DeviceAssignmentsViewModel : ObservableObject, IDisposable
{
    private static readonly LayerProfileOption NoLayer = new(null, "(no device layer)");

    private readonly BreadHost _host;
    private readonly StatusReporter _setStatus;
    private readonly Action<Action> _dispatch;
    private bool _disposed;

    private DeviceOptionViewModel? _selectedAddDevice;
    private uint? _selectedAddSlot;
    private uint _selectedTargetSlot = 1;
    private bool _addDeviceShared;
    private LayerProfileOption _selectedAddLayer = NoLayer;
    private string _newGroupName = string.Empty;
    private string _newConfigurationName = string.Empty;
    private string? _deviceCleanupError;
    private string? _lastDeviceBackupPath;

    public DeviceAssignmentsViewModel(
        BreadHost host,
        StatusReporter setStatus,
        Action<Action>? dispatch = null)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _setStatus = setStatus ?? throw new ArgumentNullException(nameof(setStatus));
        _dispatch = dispatch ?? (action => action());

        AddDeviceCommand = new RelayCommand(AddDevice, () => SelectedAddSlot is not null && SelectedAddDevice is not null);
        SaveGroupCommand = new RelayCommand(SaveGroup, () => !string.IsNullOrWhiteSpace(NewGroupName));
        AssignGroupCommand = new RelayCommand<DeviceGroupItemViewModel>(AssignGroup, _ => SelectedTargetSlot >= 1);
        RemoveGroupCommand = new RelayCommand<DeviceGroupItemViewModel>(RemoveGroup);
        SaveConfigurationCommand = new RelayCommand(SaveConfiguration, () => !string.IsNullOrWhiteSpace(NewConfigurationName));
        ApplyConfigurationCommand = new RelayCommand<DeviceConfigurationItemViewModel>(ApplyConfiguration);
        RemoveConfigurationCommand = new RelayCommand<DeviceConfigurationItemViewModel>(RemoveConfiguration);
        RefreshDeviceCleanupCommand = new RelayCommand(
            () => RefreshDeviceCleanup(reportErrors: true),
            () => !_disposed && _host.DeviceCleanup is not null);

        _host.StateChanged += OnHostChanged;
        _host.DeviceAssignmentsChanged += OnHostChanged;
        _host.ProfilesChanged += OnHostChanged;
        RefreshFromHost();
    }

    public BreadHost Host => _host;

    public ObservableCollection<SlotDeviceAssignmentsViewModel> Slots { get; } = new();

    public ObservableCollection<uint> SlotNumbers { get; } = new();

    public ObservableCollection<DeviceOptionViewModel> KnownDevices { get; } = new();

    public ObservableCollection<DeviceOptionViewModel> GroupDeviceOptions { get; } = new();

    public ObservableCollection<LayerProfileOption> LayerOptions { get; } = new();

    public ObservableCollection<DeviceGroupItemViewModel> Groups { get; } = new();

    public ObservableCollection<DeviceConfigurationItemViewModel> Configurations { get; } = new();

    public ObservableCollection<ConfigurationSlotOptionViewModel> ConfigurationSlotOptions { get; } = new();

    public ObservableCollection<DeviceCleanupEntryViewModel> GhostDevices { get; } = new();

    public ObservableCollection<DeviceCleanupEntryViewModel> DuplicateDevices { get; } = new();

    public ObservableCollection<DeviceCleanupEntryViewModel> ActiveDuplicates => DuplicateDevices;

    public RelayCommand RefreshDeviceCleanupCommand { get; }

    public RelayCommand AddDeviceCommand { get; }

    public RelayCommand SaveGroupCommand { get; }

    public RelayCommand<DeviceGroupItemViewModel> AssignGroupCommand { get; }

    public RelayCommand<DeviceGroupItemViewModel> RemoveGroupCommand { get; }

    public RelayCommand SaveConfigurationCommand { get; }

    public RelayCommand<DeviceConfigurationItemViewModel> ApplyConfigurationCommand { get; }

    public RelayCommand<DeviceConfigurationItemViewModel> RemoveConfigurationCommand { get; }

    public DeviceOptionViewModel? SelectedAddDevice
    {
        get => _selectedAddDevice;
        set
        {
            if (SetProperty(ref _selectedAddDevice, value))
            {
                AddDeviceCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public uint? SelectedAddSlot
    {
        get => _selectedAddSlot;
        set
        {
            if (SetProperty(ref _selectedAddSlot, value))
            {
                AddDeviceCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public uint SelectedTargetSlot
    {
        get => _selectedTargetSlot;
        set
        {
            if (SetProperty(ref _selectedTargetSlot, value))
            {
                AssignGroupCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool AddDeviceShared
    {
        get => _addDeviceShared;
        set => SetProperty(ref _addDeviceShared, value);
    }

    public LayerProfileOption SelectedAddLayer
    {
        get => _selectedAddLayer;
        set
        {
            if (value is not null)
            {
                SetProperty(ref _selectedAddLayer, value);
            }
        }
    }

    public string NewGroupName
    {
        get => _newGroupName;
        set
        {
            if (SetProperty(ref _newGroupName, value ?? string.Empty))
            {
                SaveGroupCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string NewConfigurationName
    {
        get => _newConfigurationName;
        set
        {
            if (SetProperty(ref _newConfigurationName, value ?? string.Empty))
            {
                SaveConfigurationCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool HasGroups => Groups.Count > 0;

    public bool HasConfigurations => Configurations.Count > 0;

    public bool HasKnownDevices => KnownDevices.Count > 0;

    public bool HasDeviceCleanup => _host.DeviceCleanup is not null;

    public bool HasGhostDevices => GhostDevices.Count > 0;

    public bool HasDuplicateDevices => DuplicateDevices.Count > 0;

    public bool HasCleanupCandidates => HasGhostDevices || HasDuplicateDevices;

    public string? DeviceCleanupError => _deviceCleanupError;

    public bool HasDeviceCleanupError => !string.IsNullOrWhiteSpace(_deviceCleanupError);

    public string? LastDeviceBackupPath => _lastDeviceBackupPath;

    public bool HasLastDeviceBackupPath => !string.IsNullOrWhiteSpace(_lastDeviceBackupPath);

    public string GhostDevicesSummary => GhostDevices.Count switch
    {
        0 => "No ghost or offline devices detected.",
        1 => "1 ghost/offline device detected.",
        _ => $"{GhostDevices.Count} ghost/offline devices detected.",
    };

    public string DuplicateDevicesSummary => DuplicateDevices.Count switch
    {
        0 => "No active duplicate devices detected.",
        1 => "1 active duplicate device detected.",
        _ => $"{DuplicateDevices.Count} active duplicate devices detected.",
    };

    /// <summary>Runs on the UI thread after host assignment or profile changes.</summary>
    public void RefreshFromHost()
    {
        if (_disposed)
        {
            return;
        }

        var set = _host.CloneDeviceAssignments();

        RefreshLayerOptions();
        RefreshSlotNumbers();
        RefreshKnownDevices(set);
        RefreshSlots(set);
        RefreshGroups(set);
        RefreshConfigurations(set);
        RefreshConfigurationSlotOptions();
        RefreshDeviceCleanup(reportErrors: false);
        RaiseCommandStates();
    }

    /// <summary>Rescans the device inventory and refreshes ghost/duplicate cleanup lists.</summary>
    public void RefreshDeviceCleanup() => RefreshDeviceCleanup(reportErrors: false);

    internal void RemoveCleanupEntry(DeviceCleanupEntryViewModel entry)
    {
        if (_disposed || entry is null)
        {
            return;
        }

        var service = _host.DeviceCleanup;
        if (service is null)
        {
            _setStatus("Device cleanup is not available in this configuration.", true);
            return;
        }

        DeviceRemovalResult result;
        try
        {
            result = entry.RequiresConfirmation
                ? service.RemoveActiveDuplicate(entry.Entry, entry.IsConfirmed)
                : service.RemoveGhost(entry.Entry);
        }
        catch (Exception exception)
        {
            result = DeviceRemovalResult.Fail($"Device removal failed: {exception.Message}");
        }

        if (!string.IsNullOrWhiteSpace(result.BackupPath))
        {
            _lastDeviceBackupPath = result.BackupPath;
        }

        if (result.Success)
        {
            var message = string.IsNullOrWhiteSpace(result.Message)
                ? $"{entry.DisplayName} removed."
                : result.Message!;
            if (!string.IsNullOrWhiteSpace(result.BackupPath)
                && message.IndexOf(result.BackupPath!, StringComparison.OrdinalIgnoreCase) < 0)
            {
                message = $"{message} Inventory backup: {result.BackupPath}";
            }

            _setStatus(message);
        }
        else
        {
            _setStatus(
                result.Error ?? (result.Cancelled ? "Device removal was cancelled." : "Device removal failed."),
                true);
        }

        RefreshDeviceCleanup(reportErrors: false);
    }

    internal void ReportMutation(DeviceAssignmentResult result, string successMessage)
    {
        if (result.Success)
        {
            _setStatus(successMessage);
        }
        else
        {
            _setStatus(result.Error ?? "The device assignment change was refused.", true);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _host.StateChanged -= OnHostChanged;
        _host.DeviceAssignmentsChanged -= OnHostChanged;
        _host.ProfilesChanged -= OnHostChanged;
        GC.SuppressFinalize(this);
    }

    private void AddDevice()
    {
        if (SelectedAddSlot is not uint slot || SelectedAddDevice is not { } device)
        {
            return;
        }

        var result = _host.AssignDeviceToSlot(
            slot,
            device.Kind,
            device.Key,
            device.Name,
            AddDeviceShared,
            SelectedAddLayer.ProfileId);
        ReportMutation(result, $"{device.DisplayName} assigned to slot {slot}.");
        RefreshFromHost();
    }

    private void SaveGroup()
    {
        var name = NewGroupName.Trim();
        if (name.Length == 0)
        {
            _setStatus("A group name is required.", true);
            return;
        }

        var picks = GroupDeviceOptions.Where(option => option.IsSelected).ToList();
        if (picks.Count == 0)
        {
            _setStatus("Select at least one device for the group.", true);
            return;
        }

        var devices = picks.Select(option => new DeviceAssignment
        {
            DeviceKey = option.Key,
            DeviceName = option.Name,
            Kind = option.Kind,
        }).ToList();
        var result = _host.AddOrUpdateDeviceGroup(BuildId("group", name), name, devices);
        ReportMutation(result, $"Device group '{name}' saved with {devices.Count} device(s).");
        if (result.Success)
        {
            NewGroupName = string.Empty;
            foreach (var option in GroupDeviceOptions)
            {
                option.IsSelected = false;
            }
        }

        RefreshFromHost();
    }

    private void AssignGroup(DeviceGroupItemViewModel? group)
    {
        if (group is null)
        {
            return;
        }

        var result = _host.AssignDeviceGroup(group.Id, SelectedTargetSlot);
        ReportMutation(result, $"Device group '{group.Name}' assigned to slot {SelectedTargetSlot}.");
        RefreshFromHost();
    }

    private void RemoveGroup(DeviceGroupItemViewModel? group)
    {
        if (group is null)
        {
            return;
        }

        var result = _host.RemoveDeviceGroup(group.Id);
        ReportMutation(result, $"Device group '{group.Name}' removed.");
        RefreshFromHost();
    }

    private void SaveConfiguration()
    {
        var name = NewConfigurationName.Trim();
        if (name.Length == 0)
        {
            _setStatus("A configuration name is required.", true);
            return;
        }

        var slots = ConfigurationSlotOptions
            .Where(option => option.IsSelected)
            .Select(option => option.SlotNumber)
            .ToList();
        if (slots.Count == 0)
        {
            _setStatus("Select at least one slot to capture in the configuration.", true);
            return;
        }

        var result = _host.SaveDeviceAssignmentConfiguration(BuildId("config", name), name, slots);
        ReportMutation(result, $"Assignment configuration '{name}' saved for {slots.Count} slot(s).");
        if (result.Success)
        {
            NewConfigurationName = string.Empty;
        }

        RefreshFromHost();
    }

    private void ApplyConfiguration(DeviceConfigurationItemViewModel? configuration)
    {
        if (configuration is null)
        {
            return;
        }

        var result = _host.ApplyDeviceAssignmentConfiguration(configuration.Id);
        ReportMutation(result, $"Assignment configuration '{configuration.Name}' applied.");
        RefreshFromHost();
    }

    private void RemoveConfiguration(DeviceConfigurationItemViewModel? configuration)
    {
        if (configuration is null)
        {
            return;
        }

        var result = _host.RemoveDeviceAssignmentConfiguration(configuration.Id);
        ReportMutation(result, $"Assignment configuration '{configuration.Name}' removed.");
        RefreshFromHost();
    }

    private static string BuildId(string prefix, string name)
    {
        var slug = new string(name
            .Trim()
            .ToLowerInvariant()
            .Select(character => char.IsLetterOrDigit(character) ? character : '-')
            .ToArray());
        while (slug.Contains("--", StringComparison.Ordinal))
        {
            slug = slug.Replace("--", "-", StringComparison.Ordinal);
        }

        slug = slug.Trim('-');
        return $"{prefix}:{(slug.Length == 0 ? "unnamed" : slug)}";
    }

    private void RefreshLayerOptions()
    {
        var options = new List<LayerProfileOption> { NoLayer };
        options.AddRange(_host.MappingProfiles
            .OrderBy(profile => profile.Name, StringComparer.OrdinalIgnoreCase)
            .Select(profile => new LayerProfileOption(profile.ProfileId, $"{profile.Name} ({profile.ProfileId})")));
        Replace(LayerOptions, options);
        var selected = options.FirstOrDefault(option =>
            string.Equals(option.ProfileId, _selectedAddLayer.ProfileId, StringComparison.OrdinalIgnoreCase));
        _selectedAddLayer = selected ?? NoLayer;
        OnPropertyChanged(nameof(SelectedAddLayer));
    }

    private void RefreshSlotNumbers()
    {
        var numbers = _host.EmulationManager.Slots.Select(slot => slot.SlotNumber).ToList();
        Replace(SlotNumbers, numbers);
        if (_selectedAddSlot is null || !numbers.Contains(_selectedAddSlot.Value))
        {
            _selectedAddSlot = numbers.Count > 0 ? numbers[0] : null;
            OnPropertyChanged(nameof(SelectedAddSlot));
        }

        if (!numbers.Contains(_selectedTargetSlot))
        {
            _selectedTargetSlot = numbers.Count > 0 ? numbers[0] : 1;
            OnPropertyChanged(nameof(SelectedTargetSlot));
        }
    }

    private void RefreshKnownDevices(DeviceAssignmentSet set)
    {
        var known = new List<(string Key, string Name, InputDeviceKind Kind)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string key, string name, InputDeviceKind kind)
        {
            if (string.IsNullOrWhiteSpace(key) || !seen.Add(key))
            {
                return;
            }

            known.Add((key, string.IsNullOrWhiteSpace(name) ? key : name, kind));
        }

        foreach (var keyboard in _host.InputManager.Keyboards)
        {
            if (keyboard.DeviceID == 0)
            {
                continue;
            }

            Add(DeviceAssignmentIdentity.GetDeviceKey(keyboard),
                string.IsNullOrWhiteSpace(keyboard.FriendlyName) ? keyboard.StrongName : keyboard.FriendlyName,
                InputDeviceKind.Keyboard);
        }

        foreach (var mouse in _host.InputManager.Mice)
        {
            if (mouse.DeviceID == 0)
            {
                continue;
            }

            Add(DeviceAssignmentIdentity.GetDeviceKey(mouse),
                string.IsNullOrWhiteSpace(mouse.FriendlyName) ? mouse.StrongName : mouse.FriendlyName,
                InputDeviceKind.Mouse);
        }

        foreach (var device in set.Slots.SelectMany(slot => slot.Devices)
                     .Concat(set.Groups.SelectMany(group => group.Devices))
                     .Concat(set.Configurations.SelectMany(configuration => configuration.Slots)
                         .SelectMany(slot => slot.Devices)))
        {
            Add(device.DeviceKey, device.DeviceName, device.Kind);
        }

        var options = known
            .OrderBy(entry => entry.Kind)
            .ThenBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)
            .Select(entry => new DeviceOptionViewModel(entry.Key, entry.Name, entry.Kind))
            .ToList();
        Replace(KnownDevices, options);

        var selected = options.FirstOrDefault(option =>
            string.Equals(option.Key, _selectedAddDevice?.Key, StringComparison.OrdinalIgnoreCase));
        _selectedAddDevice = selected;
        OnPropertyChanged(nameof(SelectedAddDevice));
        OnPropertyChanged(nameof(HasKnownDevices));

        var groupPrevious = GroupDeviceOptions
            .Where(option => option.IsSelected)
            .Select(option => option.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var groupOptions = options
            .Select(option => new DeviceOptionViewModel(option.Key, option.Name, option.Kind)
            {
                IsSelected = groupPrevious.Contains(option.Key),
            })
            .ToList();
        Replace(GroupDeviceOptions, groupOptions);
    }

    private void RefreshSlots(DeviceAssignmentSet set)
    {
        var options = LayerOptions.Count > 0 ? LayerOptions.ToList() : new List<LayerProfileOption> { NoLayer };
        var viewModels = _host.EmulationManager.Slots
            .Select(slot =>
            {
                var bindings = set.GetSlotDevices(slot.SlotNumber)
                    .Select(binding => new DeviceBindingViewModel(
                        this,
                        slot.SlotNumber,
                        binding,
                        options,
                        set.CountSlotsUsing(binding.DeviceKey)))
                    .ToList();
                return new SlotDeviceAssignmentsViewModel(slot.SlotNumber, bindings);
            })
            .ToList();
        Replace(Slots, viewModels);
    }

    private void RefreshGroups(DeviceAssignmentSet set)
    {
        Replace(Groups, set.Groups
            .Select(group => new DeviceGroupItemViewModel(group.Clone()))
            .ToList());
        OnPropertyChanged(nameof(HasGroups));
    }

    private void RefreshConfigurations(DeviceAssignmentSet set)
    {
        Replace(Configurations, set.Configurations
            .Select(configuration => new DeviceConfigurationItemViewModel(configuration.Clone()))
            .ToList());
        OnPropertyChanged(nameof(HasConfigurations));
    }

    private void RefreshDeviceCleanup(bool reportErrors)
    {
        if (_disposed)
        {
            return;
        }

        GhostDevices.Clear();
        DuplicateDevices.Clear();
        _deviceCleanupError = null;
        var service = _host.DeviceCleanup;
        if (service is not null)
        {
            try
            {
                var snapshot = service.Scan();
                foreach (var entry in snapshot.GhostDevices
                             .OrderBy(item => item.DisplayName, StringComparer.OrdinalIgnoreCase)
                             .ThenBy(item => item.InstanceId, StringComparer.OrdinalIgnoreCase))
                {
                    GhostDevices.Add(new DeviceCleanupEntryViewModel(this, entry, requiresConfirmation: false));
                }

                foreach (var entry in snapshot.ActiveDuplicates
                             .OrderBy(item => item.DisplayName, StringComparer.OrdinalIgnoreCase)
                             .ThenBy(item => item.InstanceId, StringComparer.OrdinalIgnoreCase))
                {
                    DuplicateDevices.Add(new DeviceCleanupEntryViewModel(this, entry, requiresConfirmation: true));
                }
            }
            catch (Exception exception)
            {
                _deviceCleanupError = exception.Message;
                if (reportErrors)
                {
                    _setStatus($"Scanning devices for cleanup failed: {exception.Message}", true);
                }
            }
        }

        OnPropertyChanged(nameof(HasDeviceCleanup));
        OnPropertyChanged(nameof(HasGhostDevices));
        OnPropertyChanged(nameof(HasDuplicateDevices));
        OnPropertyChanged(nameof(HasCleanupCandidates));
        OnPropertyChanged(nameof(DeviceCleanupError));
        OnPropertyChanged(nameof(HasDeviceCleanupError));
        OnPropertyChanged(nameof(LastDeviceBackupPath));
        OnPropertyChanged(nameof(HasLastDeviceBackupPath));
        OnPropertyChanged(nameof(GhostDevicesSummary));
        OnPropertyChanged(nameof(DuplicateDevicesSummary));
        RefreshDeviceCleanupCommand.RaiseCanExecuteChanged();
    }

    private void RefreshConfigurationSlotOptions()
    {
        var selected = ConfigurationSlotOptions
            .Where(option => option.IsSelected)
            .Select(option => option.SlotNumber)
            .ToHashSet();
        var options = SlotNumbers
            .Select(number => new ConfigurationSlotOptionViewModel(number, selected.Contains(number)))
            .ToList();
        Replace(ConfigurationSlotOptions, options);
    }

    private void RaiseCommandStates()
    {
        AddDeviceCommand.RaiseCanExecuteChanged();
        SaveGroupCommand.RaiseCanExecuteChanged();
        AssignGroupCommand.RaiseCanExecuteChanged();
        SaveConfigurationCommand.RaiseCanExecuteChanged();
    }

    private static void Replace<T>(ObservableCollection<T> target, IReadOnlyList<T> items)
    {
        target.Clear();
        foreach (var item in items)
        {
            target.Add(item);
        }
    }

    private void OnHostChanged(object? sender, EventArgs e) =>
        _dispatch(() =>
        {
            if (!_disposed)
            {
                RefreshFromHost();
            }
        });
}
