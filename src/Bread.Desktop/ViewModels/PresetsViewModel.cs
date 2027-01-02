namespace Bread.Desktop.ViewModels;

using System.Collections.ObjectModel;
using System.IO;
using Bread.Application;
using Bread.Core.Analog;
using Bread.Core.Common;
using Bread.Core.Domain;
using Bread.Core.Input;
using Bread.Core.Preset;
using Bread.Desktop.Commands;
using Bread.Desktop.Services;

/// <summary>
/// One row in the presets list; wraps the model so name edits and summaries update live.
/// </summary>
public sealed class PresetItemViewModel : ObservableObject
{
    private readonly PresetsViewModel _owner;

    public PresetItemViewModel(PresetsViewModel owner, Preset model)
    {
        _owner = owner ?? throw new ArgumentNullException(nameof(owner));
        Model = model ?? throw new ArgumentNullException(nameof(model));
    }

    public Preset Model { get; }

    public bool IsProtected => _owner.IsProtected(Model);

    public string BadgeText => "Editable";

    public string DisplayName => string.IsNullOrWhiteSpace(Model.Name) ? "(unnamed preset)" : Model.Name;

    public string Name
    {
        get => Model.Name;
        set
        {
            var next = (value ?? string.Empty).Trim();
            if (next.Length == 0)
            {
                OnPropertyChanged();
                _owner.Report("A preset name cannot be blank.", true);
                return;
            }

            if (!string.Equals(Model.Name, next, StringComparison.Ordinal))
            {
                if (_owner.IsNameTaken(next, Model))
                {
                    OnPropertyChanged();
                    _owner.Report($"Another preset is already named '{next}'.", true);
                    return;
                }

                Model.Name = next;
                _owner.NotifyPresetEdited();
                _owner.NotifyPresetsChanged();
            }

            OnPropertyChanged();
            OnPropertyChanged(nameof(DisplayName));
            OnPropertyChanged(nameof(Summary));
        }
    }

    public string Summary => PresetFormatting.Summary(Model);

    public string DetailSummary => PresetFormatting.DetailSummary(Model);

    public void Refresh()
    {
        OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(DisplayName));
        OnPropertyChanged(nameof(IsProtected));
        OnPropertyChanged(nameof(BadgeText));
        OnPropertyChanged(nameof(Summary));
        OnPropertyChanged(nameof(DetailSummary));
    }
}

/// <summary>
/// One editable button entry of the selected preset. Each row owns its remove command so
/// the list template does not depend on finding the window data context from inside a row.
/// </summary>
public sealed class PresetButtonBindingViewModel
{
    public PresetButtonBindingViewModel(PresetButton model, Action<PresetButtonBindingViewModel>? remove = null)
    {
        Model = model ?? throw new ArgumentNullException(nameof(model));
        if (remove is not null)
        {
            RemoveCommand = new RelayCommand(() => remove(this));
        }
    }

    public PresetButton Model { get; }

    public string ButtonName => PresetFormatting.FormatButton(Model.Button);

    public string KeyName => PresetFormatting.FormatKey(Model.Key);

    public string Description => $"{ButtonName}  \u2190  {KeyName}  ({Model.Key})";

    /// <summary>Removes this row from the selected preset.</summary>
    public RelayCommand? RemoveCommand { get; }

    public bool CanRemove => RemoveCommand is not null;
}

/// <summary>
/// One mapping in a category other than single-key button bindings (triggers, axes, D-pad,
/// custom functions, chords, toggles and macros). Every loaded preset can remove these rows.
/// </summary>
public sealed class PresetOtherBindingViewModel
{
    public PresetOtherBindingViewModel(
        string category,
        string description,
        Action<PresetOtherBindingViewModel>? remove = null)
    {
        Category = category ?? throw new ArgumentNullException(nameof(category));
        Description = description ?? throw new ArgumentNullException(nameof(description));
        if (remove is not null)
        {
            RemoveCommand = new RelayCommand(() => remove(this));
        }
    }

    public string Category { get; }

    public string Description { get; }

    /// <summary>Removes this row from the selected preset.</summary>
    public RelayCommand? RemoveCommand { get; }

    public bool CanRemove => RemoveCommand is not null;
}

/// <summary>
/// View model for the Presets tab: browsing, renaming, duplicating, deleting and
/// editing button bindings (plus SOCD mode and persistence) of the loaded presets.
/// The selected controller slot and mapping profile are always shown, and bindings can be
/// copied between presets and mapping profiles.
/// </summary>
public sealed class PresetsViewModel : ObservableObject, IDisposable
{
    private readonly BreadHost _host;
    private readonly StatusReporter _setStatus;
    private readonly Func<string, bool> _confirmDiscard;
    private readonly Func<bool> _isPointerOverAppUi;
    private PresetItemViewModel? _selectedItem;
    private bool _disposed;
    private string _newPresetName = string.Empty;
    private XboxButton _newButton = XboxButton.A;
    private InputKey _newKey = InputKey.Space;
    private XboxDpadDirection _newDpadDirection = XboxDpadDirection.Up;
    private XboxAxis _newStickAxis = XboxAxis.X;
    private XboxAxisPosition _newAxisDirection = XboxAxisPosition.Max;
    private string? _presetClipboardJson;
    private string _exchangePath;
    private bool _hasUnsavedChanges;
    private bool _isSwitchingTarget;
    private uint _lastObservedSlot;
    private SlotTargetOption? _selectedSlotOption;
    private MappingProfileOption? _selectedMappingProfileOption;
    private bool _isCapturingKey;

    public PresetsViewModel(
        BreadHost host,
        StatusReporter setStatus,
        PresetCircularMotionViewModel? circular = null,
        Func<string, bool>? confirmDiscard = null,
        Func<bool>? isPointerOverAppUi = null)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _setStatus = setStatus ?? throw new ArgumentNullException(nameof(setStatus));
        _confirmDiscard = confirmDiscard ?? (_ => true);
        _isPointerOverAppUi = isPointerOverAppUi ?? AppUiPointer.IsOverOwnProcessWindow;
        _lastObservedSlot = host.SelectedSlot;
        Circular = circular ?? new PresetCircularMotionViewModel(host);
        Circular.PresetSelectionChanged += OnCircularPresetSelectionChanged;
        Circular.Edited += OnCircularEdited;
        _host.InputManager.InputActivity += OnInputActivity;
        _exchangePath = Path.Combine(
            Path.GetDirectoryName(Path.GetFullPath(host.PresetManager.PresetsFilePath)) ?? string.Empty,
            "preset-export.breadctrl");

        AddPresetCommand = new RelayCommand(AddPreset, () => !string.IsNullOrWhiteSpace(NewPresetName));
        DuplicatePresetCommand = new RelayCommand(DuplicatePreset, () => SelectedPresetItem is not null);
        DeletePresetCommand = new RelayCommand(DeletePreset, () => CanEditSelectedPreset);
        AddButtonBindingCommand = new RelayCommand(AddButtonBinding, () => CanAddButtonBinding);
        RemoveButtonBindingCommand = new RelayCommand<PresetButtonBindingViewModel>(
            RemoveButtonBinding,
            binding => binding is not null && CanEditSelectedPreset);
        AddDpadBindingCommand = new RelayCommand(AddDpadBinding, () => CanAddDpadBinding);
        AddAxisBindingCommand = new RelayCommand(AddAxisBinding, () => CanAddAxisBinding);
        ToggleKeyCaptureCommand = new RelayCommand(ToggleKeyCapture, () => CanEditSelectedPreset);
        SavePresetsCommand = new RelayCommand(SavePresets);
        ReloadPresetsCommand = new RelayCommand(ReloadPresets);
        AssignPresetToSlotCommand = new RelayCommand(AssignPresetToSlot, () => SelectedPresetItem is not null);
        CopyPresetBindingsCommand = new RelayCommand(CopyPresetBindings, () => SelectedPresetItem is not null);
        PastePresetBindingsCommand = new RelayCommand(PastePresetBindings, () => _presetClipboardJson is not null);
        CopyPresetToProfileCommand = new RelayCommand(
            CopyPresetToProfile,
            () => SelectedPresetItem is not null && _selectedMappingProfileOption is not null);
        CopyProfileToPresetCommand = new RelayCommand(
            CopyProfileToPreset,
            () => CanEditSelectedPreset && _selectedMappingProfileOption is not null);
        ResetPresetCommand = new RelayCommand(ResetPreset, () => CanResetSelectedPreset);
        ExportPresetJsonCommand = new RelayCommand(ExportPresetJson, () => SelectedPresetItem is not null);
        ImportPresetJsonCommand = new RelayCommand(ImportPresetJson);

        RefreshFromHost();
        RefreshTargetOptions();
    }

    /// <summary>
    /// Raised after a preset is created, renamed, duplicated, deleted or reloaded so the
    /// rest of the window can refresh preset option lists without a host round-trip.
    /// </summary>
    public event EventHandler? PresetsChanged;

    /// <summary>Raised after preset bindings are copied into a mapping profile and saved.</summary>
    public event EventHandler? MappingProfileCopied;

    public ObservableCollection<PresetItemViewModel> PresetItems { get; } = new();

    /// <summary>
    /// Shared circular-motion and full-rotation editor. In the running application this is the
    /// same instance used by the Visual Mapper tab, so both tabs edit one saved preset setting.
    /// </summary>
    public PresetCircularMotionViewModel Circular { get; }

    public ObservableCollection<PresetButtonBindingViewModel> ButtonBindings { get; } = new();

    public ObservableCollection<PresetOtherBindingViewModel> OtherBindings { get; } = new();

    public ObservableCollection<SlotTargetOption> SlotOptions { get; } = new();

    public ObservableCollection<MappingProfileOption> MappingProfileOptions { get; } = new();

    /// <summary>Blocking validation errors for the selected preset.</summary>
    public ObservableCollection<string> ValidationErrors { get; } = new();

    /// <summary>Non-blocking validation warnings (for example unused mappings).</summary>
    public ObservableCollection<string> ValidationWarnings { get; } = new();

    /// <summary>Differences between the selected preset and its saved file copy.</summary>
    public ObservableCollection<string> ChangeDetails { get; } = new();

    public IReadOnlyList<SocdMode> SocdModes { get; } = Enum.GetValues<SocdMode>();

    public IReadOnlyList<XboxButton> XboxButtons { get; } = Enum.GetValues<XboxButton>();

    public IReadOnlyList<InputKey> InputKeys { get; } = Enum.GetValues<InputKey>();

    public IReadOnlyList<XboxDpadDirection> DpadDirections { get; } =
    [
        XboxDpadDirection.Up,
        XboxDpadDirection.Down,
        XboxDpadDirection.Left,
        XboxDpadDirection.Right,
    ];

    public IReadOnlyList<XboxAxis> StickAxes { get; } =
    [
        XboxAxis.X,
        XboxAxis.Y,
        XboxAxis.Rx,
        XboxAxis.Ry,
    ];

    public IReadOnlyList<XboxAxisPosition> AxisDirections { get; } =
    [
        XboxAxisPosition.Min,
        XboxAxisPosition.Max,
    ];

    public string PresetsFilePath => _host.PresetManager.PresetsFilePath;

    public RelayCommand AddPresetCommand { get; }

    public RelayCommand DuplicatePresetCommand { get; }

    public RelayCommand DeletePresetCommand { get; }

    public RelayCommand AddButtonBindingCommand { get; }

    public RelayCommand<PresetButtonBindingViewModel> RemoveButtonBindingCommand { get; }

    /// <summary>Adds a D-pad directional binding using the selected direction and key.</summary>
    public RelayCommand AddDpadBindingCommand { get; }

    /// <summary>Adds a stick axis directional binding using the selected axis, direction and key.</summary>
    public RelayCommand AddAxisBindingCommand { get; }

    /// <summary>Turns physical key/mouse capture on or off for the Add binding key picker.</summary>
    public RelayCommand ToggleKeyCaptureCommand { get; }

    public RelayCommand SavePresetsCommand { get; }

    public RelayCommand ReloadPresetsCommand { get; }

    public RelayCommand AssignPresetToSlotCommand { get; }

    public RelayCommand CopyPresetBindingsCommand { get; }

    public RelayCommand PastePresetBindingsCommand { get; }

    public RelayCommand CopyPresetToProfileCommand { get; }

    public RelayCommand CopyProfileToPresetCommand { get; }

    public RelayCommand ResetPresetCommand { get; }

    public RelayCommand ExportPresetJsonCommand { get; }

    public RelayCommand ImportPresetJsonCommand { get; }

    /// <summary>True when the selected preset has edits not yet written to the presets file.</summary>
    public bool HasUnsavedChanges => _hasUnsavedChanges;

    public string SaveStateText => _hasUnsavedChanges ? "Unsaved changes" : "No unsaved changes";

    public bool HasValidationErrors => ValidationErrors.Count > 0;

    public bool HasValidationWarnings => ValidationWarnings.Count > 0;

    public bool HasChangeDetails => ChangeDetails.Count > 0;

    public bool CanResetSelectedPreset =>
        CanEditSelectedPreset
        && SelectedPreset is { } preset
        && _host.PresetManager.CompareWithSaved(preset) is { HasChanges: true };

    public string ChangeSummary { get; private set; } = "Select a preset to inspect its validation and changes.";

    public string ExchangePath
    {
        get => _exchangePath;
        set
        {
            if (SetProperty(ref _exchangePath, value ?? string.Empty))
            {
                RaiseCommandStates();
            }
        }
    }

    public bool HasClipboard => _presetClipboardJson is not null;

    /// <summary>True while the Add binding key picker is listening for a physical key press.</summary>
    public bool IsCapturingKey => _isCapturingKey;

    public string CaptureButtonText => _isCapturingKey ? "Cancel key capture" : "Press a key to capture";

    public string CaptureHint => _isCapturingKey
        ? "Press any keyboard key now, or click outside Bread with a mouse button..."
        : "Select a key from the list, or capture it by pressing a key (click outside Bread for mouse buttons).";

    public SlotTargetOption? SelectedSlotOption
    {
        get => _selectedSlotOption;
        set
        {
            if (value is null || ReferenceEquals(_selectedSlotOption, value) || _isSwitchingTarget)
            {
                return;
            }

            var currentSlot = _selectedSlotOption?.SlotNumber ?? _host.SelectedSlot;
            if (value.SlotNumber == currentSlot)
            {
                return;
            }

            if (HasUnsavedChanges
                && !_confirmDiscard($"Discard unsaved changes to preset '{SelectedPreset?.Name ?? _selectedItem?.DisplayName ?? "(none)"}' before switching controllers?"))
            {
                OnPropertyChanged();
                return;
            }

            var previous = _selectedSlotOption;
            bool switched;
            _isSwitchingTarget = true;
            try
            {
                switched = _host.SetSelectedSlot(value.SlotNumber);
            }
            finally
            {
                _isSwitchingTarget = false;
            }

            if (!switched)
            {
                _selectedSlotOption = previous;
                OnPropertyChanged();
                return;
            }

            _selectedSlotOption = SlotOptions.FirstOrDefault(option => option.SlotNumber == value.SlotNumber) ?? value;
            _lastObservedSlot = value.SlotNumber;
            // Capture targets the previous controller context even when both slots use the same
            // preset; always disarm it after a successful slot switch.
            StopKeyCapture();
            ClearDirty();
            var slotPreset = _host.SelectedPreset;
            if (slotPreset is not null)
            {
                var item = FindItem(slotPreset);
                if (item is not null)
                {
                    SetSelectionInternal(item);
                }
            }

            RefreshTargetOptions();
            _setStatus($"Editing Controller {value.SlotNumber} · preset '{SelectedPreset?.Name ?? "(none)"}'.");
        }
    }

    public MappingProfileOption? SelectedMappingProfileOption
    {
        get => _selectedMappingProfileOption;
        set
        {
            if (value is null || ReferenceEquals(_selectedMappingProfileOption, value) || _isSwitchingTarget)
            {
                return;
            }

            var currentId = _selectedMappingProfileOption?.ProfileId
                ?? _host.GetMappingProfileForSlot(_host.SelectedSlot).ProfileId;
            if (string.Equals(value.ProfileId, currentId, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            var previous = _selectedMappingProfileOption;
            var slotNumber = _host.SelectedSlot;
            bool assigned;
            _isSwitchingTarget = true;
            try
            {
                assigned = _host.AssignMappingProfileToSlot(slotNumber, value.ProfileId);
            }
            finally
            {
                _isSwitchingTarget = false;
            }

            if (!assigned)
            {
                _selectedMappingProfileOption = previous;
                OnPropertyChanged();
                return;
            }

            StopKeyCapture();
            RefreshTargetOptions();
            _setStatus($"Mapping profile '{value.Name}' assigned to Controller {slotNumber}.");
        }
    }

    public uint SelectedSlotNumber => _selectedSlotOption?.SlotNumber ?? _host.SelectedSlot;

    public string SelectedSlotDisplay => $"Controller {(int)SelectedSlotNumber}";

    public string SelectedSlotPresetName => _host.SelectedPreset?.Name ?? "(none)";

    /// <summary>Always-visible summary of the active editing target: controller, slot preset, profile.</summary>
    public string TargetSummary =>
        $"Controller {(int)SelectedSlotNumber} · slot preset '{SelectedSlotPresetName}' · profile '{_host.GetMappingProfileForSlot(SelectedSlotNumber).Name}'";

    public PresetItemViewModel? SelectedPresetItem
    {
        get => _selectedItem;
        set
        {
            if (ReferenceEquals(_selectedItem, value))
            {
                return;
            }

            if (_hasUnsavedChanges
                && !_confirmDiscard($"Discard unsaved changes to preset '{SelectedPreset?.Name ?? _selectedItem?.DisplayName ?? "(none)"}' before switching presets?"))
            {
                OnPropertyChanged();
                return;
            }

            SetSelectionInternal(value);
            ClearDirty();
        }
    }

    public Preset? SelectedPreset => _selectedItem?.Model;

    public bool HasSelectedPreset => _selectedItem is not null;

    public bool CanEditSelectedPreset => _selectedItem is not null;

    public bool CanAddButtonBinding => CanEditSelectedPreset && NewKey != InputKey.None;

    public bool CanAddDpadBinding =>
        CanEditSelectedPreset && NewKey != InputKey.None && NewDpadDirection != XboxDpadDirection.Off;

    public bool CanAddAxisBinding =>
        CanEditSelectedPreset && NewKey != InputKey.None && Enum.IsDefined(_newStickAxis) && Enum.IsDefined(_newAxisDirection);

    public SocdMode SelectedPresetSocd
    {
        get => _selectedItem?.Model.SocdMode ?? SocdMode.None;
        set
        {
            if (_selectedItem is null)
            {
                OnPropertyChanged();
                return;
            }

            if (_selectedItem.Model.SocdMode == value)
            {
                return;
            }

            _selectedItem.Model.SocdMode = value;
            OnPropertyChanged();
            _selectedItem.Refresh();
            MarkDirty();
            RefreshDiagnostics();
        }
    }

    public string NewPresetName
    {
        get => _newPresetName;
        set
        {
            if (SetProperty(ref _newPresetName, value ?? string.Empty))
            {
                AddPresetCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public XboxButton NewButton
    {
        get => _newButton;
        set
        {
            if (SetProperty(ref _newButton, value))
            {
                AddButtonBindingCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public InputKey NewKey
    {
        get => _newKey;
        set
        {
            if (SetProperty(ref _newKey, value))
            {
                OnPropertyChanged(nameof(CanAddButtonBinding));
                OnPropertyChanged(nameof(CanAddDpadBinding));
                OnPropertyChanged(nameof(CanAddAxisBinding));
                AddButtonBindingCommand.RaiseCanExecuteChanged();
                AddDpadBindingCommand.RaiseCanExecuteChanged();
                AddAxisBindingCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public XboxDpadDirection NewDpadDirection
    {
        get => _newDpadDirection;
        set
        {
            if (SetProperty(ref _newDpadDirection, value))
            {
                OnPropertyChanged(nameof(CanAddDpadBinding));
                AddDpadBindingCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public XboxAxis NewStickAxis
    {
        get => _newStickAxis;
        set
        {
            if (SetProperty(ref _newStickAxis, value))
            {
                OnPropertyChanged(nameof(CanAddAxisBinding));
                AddAxisBindingCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public XboxAxisPosition NewAxisDirection
    {
        get => _newAxisDirection;
        set
        {
            if (SetProperty(ref _newAxisDirection, value))
            {
                OnPropertyChanged(nameof(CanAddAxisBinding));
                AddAxisBindingCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool HasOtherBindings => OtherBindings.Count > 0;

    internal bool IsProtected(Preset preset) => _host.PresetManager.IsProtectedPreset(preset.Name);

    internal bool IsNameTaken(string name, Preset except) =>
        _host.Presets.Any(other => !ReferenceEquals(other, except)
            && string.Equals(other.Name, name, StringComparison.OrdinalIgnoreCase));

    internal void Report(string message, bool isError) => _setStatus(message, isError);

    internal void NotifyPresetsChanged() => PresetsChanged?.Invoke(this, EventArgs.Empty);

    internal void NotifyPresetEdited() => MarkDirty();

    private PresetItemViewModel? FindItem(Preset preset) =>
        PresetItems.FirstOrDefault(item => ReferenceEquals(item.Model, preset));

    private void SetSelectionInternal(PresetItemViewModel? value)
    {
        if (ReferenceEquals(_selectedItem, value))
        {
            return;
        }

        _selectedItem = value;
        StopKeyCapture();
        OnPropertyChanged(nameof(SelectedPresetItem));
        OnPropertyChanged(nameof(SelectedPreset));
        OnPropertyChanged(nameof(HasSelectedPreset));
        OnPropertyChanged(nameof(CanEditSelectedPreset));
        OnPropertyChanged(nameof(SelectedPresetSocd));
        RefreshDetails();
        Circular.Attach(SelectedPreset);
        RaiseCommandStates();
    }

    private void MarkDirty()
    {
        if (!_hasUnsavedChanges)
        {
            _hasUnsavedChanges = true;
            OnPropertyChanged(nameof(HasUnsavedChanges));
            OnPropertyChanged(nameof(SaveStateText));
        }

        RefreshDiagnostics();
    }

    private void ClearDirty()
    {
        if (_hasUnsavedChanges)
        {
            _hasUnsavedChanges = false;
            OnPropertyChanged(nameof(HasUnsavedChanges));
            OnPropertyChanged(nameof(SaveStateText));
        }

        RefreshDiagnostics();
    }

    private void OnCircularPresetSelectionChanged(object? sender, EventArgs e)
    {
        // The Visual Mapper may have attached a different preset to the shared editor.
        if (Circular.Preset is not { } preset)
        {
            return;
        }

        var matching = FindItem(preset);
        if (matching is not null && !ReferenceEquals(matching, SelectedPresetItem))
        {
            SetSelectionInternal(matching);
            ClearDirty();
        }
    }

    private void OnCircularEdited(object? sender, EventArgs e)
    {
        SelectedPresetItem?.Refresh();
        if (Circular.IsEditable)
        {
            MarkDirty();
        }
    }

    private void ToggleKeyCapture()
    {
        if (_disposed)
        {
            return;
        }

        if (_isCapturingKey)
        {
            CancelKeyCapture();
            return;
        }

        if (!CanEditSelectedPreset)
        {
            _setStatus("Select a preset before capturing a key.", true);
            return;
        }

        _isCapturingKey = true;
        NotifyCaptureProperties();
        _setStatus("Press any keyboard key, or click outside Bread with a mouse button, to capture it for the new binding.");
    }

    /// <summary>
    /// Cancels an armed capture without changing the selected key, e.g. when the Presets page is
    /// left or the editing target changes.
    /// </summary>
    public void CancelKeyCapture()
    {
        if (!_isCapturingKey)
        {
            return;
        }

        StopKeyCapture();
        _setStatus("Key capture cancelled.");
    }

    private void StopKeyCapture()
    {
        if (!_isCapturingKey)
        {
            return;
        }

        _isCapturingKey = false;
        NotifyCaptureProperties();
    }

    private void NotifyCaptureProperties()
    {
        OnPropertyChanged(nameof(IsCapturingKey));
        OnPropertyChanged(nameof(CaptureButtonText));
        OnPropertyChanged(nameof(CaptureHint));
    }

    private void OnInputActivity(object? sender, InputEventArgs e)
    {
        if (_disposed
            || !_isCapturingKey
            || !e.IsDown
            || !IsCapturableBindingKey(e.Key)
            || IsUiMouseInput(e.Key))
        {
            return;
        }

        // Input events arrive on the monitor callback thread; marshal captured keys back to
        // the UI thread so bindings update on the same thread that owns the selector.
        RunOnUiThread(() =>
        {
            if (_disposed || !_isCapturingKey || !IsCapturableBindingKey(e.Key))
            {
                return;
            }

            NewKey = e.Key;
            _isCapturingKey = false;
            NotifyCaptureProperties();
            _setStatus($"Captured {PresetFormatting.FormatKey(e.Key)}. Choose a controller button and press Add binding.");
        });
    }

    /// <summary>
    /// Mouse clicks on Bread's own UI belong to buttons, selectors and lists; capturing them would
    /// both overwrite the key and re-arm capture when the click lands on "Cancel key capture".
    /// Keyboard keys and mouse buttons pressed outside Bread's windows are still captured.
    /// </summary>
    private bool IsUiMouseInput(InputKey key) =>
        (KeysHelper.IsMouseClickKey(key) || KeysHelper.IsMouseWheelKey(key))
        && _isPointerOverAppUi();

    private static bool IsCapturableBindingKey(InputKey key) =>
        key != InputKey.None
        && key != InputKey.Unknown
        && Enum.IsDefined(key)
        && !KeysHelper.IsMouseMoveKey(key);

    private static void RunOnUiThread(Action action) => UiThread.InvokeOrPost(action);

    /// <summary>
    /// Detaches from the host's input stream and the shared circular-motion editor. Called by
    /// <see cref="MainViewModel.Dispose"/> when the shell shuts down.
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _isCapturingKey = false;
        _host.InputManager.InputActivity -= OnInputActivity;
        Circular.PresetSelectionChanged -= OnCircularPresetSelectionChanged;
        Circular.Edited -= OnCircularEdited;
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Rebuilds the list from the host's presets and selects <paramref name="select"/> when
    /// supplied, otherwise the previously selected preset when it still exists.
    /// </summary>
    public void RefreshFromHost(Preset? select = null)
    {
        var previousModel = select ?? _selectedItem?.Model;
        var previousName = previousModel?.Name ?? _selectedItem?.Name;

        PresetItems.Clear();
        foreach (var preset in _host.Presets)
        {
            PresetItems.Add(new PresetItemViewModel(this, preset));
        }

        var next = select is not null
            ? PresetItems.FirstOrDefault(item => ReferenceEquals(item.Model, select))
            : null;
        next ??= previousModel is not null
            ? PresetItems.FirstOrDefault(item => ReferenceEquals(item.Model, previousModel))
            : null;
        next ??= previousName is not null
            ? PresetItems.FirstOrDefault(item => string.Equals(item.Model.Name, previousName, StringComparison.OrdinalIgnoreCase))
            : null;

        SetSelectionInternal(next ?? PresetItems.FirstOrDefault());
        ClearDirty();
        RaiseCommandStates();
    }

    /// <summary>Rebuilds the controller and mapping profile pickers without prompting.</summary>
    public void RefreshTargetOptions()
    {
        var slots = _host.EmulationManager.Slots
            .Select(slot => new SlotTargetOption(slot.SlotNumber))
            .ToList();
        if (!SlotOptions.SequenceEqual(slots))
        {
            SlotOptions.Clear();
            foreach (var slot in slots)
            {
                SlotOptions.Add(slot);
            }
        }

        var hostSlot = _host.SelectedSlot;
        var slotOption = SlotOptions.FirstOrDefault(option => option.SlotNumber == hostSlot);
        if (!ReferenceEquals(_selectedSlotOption, slotOption))
        {
            _selectedSlotOption = slotOption;
            OnPropertyChanged(nameof(SelectedSlotOption));
        }

        var profileOptions = _host.MappingProfiles
            .Select(profile => new MappingProfileOption(profile.ProfileId, profile.Name))
            .ToList();
        if (!MappingProfileOptions.SequenceEqual(profileOptions))
        {
            MappingProfileOptions.Clear();
            foreach (var option in profileOptions)
            {
                MappingProfileOptions.Add(option);
            }
        }

        var assignedProfile = _host.GetMappingProfileForSlot(hostSlot);
        var profileOption = MappingProfileOptions.FirstOrDefault(option =>
            string.Equals(option.ProfileId, assignedProfile.ProfileId, StringComparison.OrdinalIgnoreCase));
        if (!ReferenceEquals(_selectedMappingProfileOption, profileOption))
        {
            _selectedMappingProfileOption = profileOption;
            OnPropertyChanged(nameof(SelectedMappingProfileOption));
        }

        _lastObservedSlot = hostSlot;
        NotifyTargetProperties();
    }

    /// <summary>
    /// Reconciles the target pickers after a host-side slot or profile change. Never prompts
    /// and preserves unsaved edits; when a slot change arrives outside a prompt and the
    /// selected preset is clean, it adopts the slot's active preset.
    /// </summary>
    public void RefreshTargetsFromHost()
    {
        if (_isSwitchingTarget)
        {
            return;
        }

        var hostSlot = _host.SelectedSlot;
        var slotChangedBefore = hostSlot != _lastObservedSlot;
        RefreshTargetOptions();

        if (slotChangedBefore)
        {
            StopKeyCapture();
        }

        if (slotChangedBefore && !_hasUnsavedChanges)
        {
            var slotPreset = _host.SelectedPreset;
            if (slotPreset is not null)
            {
                var item = FindItem(slotPreset);
                if (item is not null)
                {
                    SetSelectionInternal(item);
                }
            }
        }

        NotifyTargetProperties();
        RaiseCommandStates();
    }

    private void NotifyTargetProperties()
    {
        OnPropertyChanged(nameof(SelectedSlotNumber));
        OnPropertyChanged(nameof(SelectedSlotDisplay));
        OnPropertyChanged(nameof(SelectedSlotPresetName));
        OnPropertyChanged(nameof(TargetSummary));
        RaiseCommandStates();
    }

    private void RefreshDetails()
    {
        ButtonBindings.Clear();
        OtherBindings.Clear();

        if (SelectedPreset is { } preset)
        {
            var editable = CanEditSelectedPreset;

            foreach (var button in preset.Buttons)
            {
                ButtonBindings.Add(new PresetButtonBindingViewModel(
                    button,
                    editable ? RemoveButtonBinding : null));
            }

            void AddOther(string category, string description, Func<bool> remove)
            {
                OtherBindings.Add(new PresetOtherBindingViewModel(
                    category,
                    description,
                    editable
                        ? entry =>
                        {
                            if (!remove())
                            {
                                return;
                            }

                            SelectedPresetItem?.Refresh();
                            RefreshDetails();
                            MarkDirty();
                            _setStatus($"Removed {entry.Category.ToLowerInvariant()} mapping ({entry.Description}) from '{preset.Name}'.");
                        }
                        : null));
            }

            foreach (var trigger in preset.Triggers)
            {
                AddOther(
                    "Trigger",
                    $"{PresetFormatting.FormatTrigger(trigger.Trigger)}  \u2190  {PresetFormatting.FormatKey(trigger.Key)}",
                    () => preset.Triggers.Remove(trigger));
            }

            foreach (var axis in preset.Axes)
            {
                AddOther(
                    "Axis",
                    $"{PresetFormatting.FormatAxis(axis.Axis, axis.Value)}  \u2190  {PresetFormatting.FormatKey(axis.Key)}",
                    () => preset.Axes.Remove(axis));
            }

            foreach (var dpad in preset.Dpads)
            {
                AddOther(
                    "D-pad",
                    $"{PresetFormatting.FormatDpad(dpad.Direction)}  \u2190  {PresetFormatting.FormatKey(dpad.Key)}",
                    () => preset.Dpads.Remove(dpad));
            }

            foreach (var custom in preset.CustomFunctions)
            {
                AddOther(
                    "Custom",
                    $"{PresetFormatting.FormatCustom(custom.Function)}  \u2190  {PresetFormatting.FormatKey(custom.Key)}",
                    () => preset.CustomFunctions.Remove(custom));
            }

            foreach (var chord in preset.Chords)
            {
                var keys = chord.GetKeys().Select(PresetFormatting.FormatKey).ToArray();
                var chordKeys = keys.Length > 0 ? string.Join(" + ", keys) : chord.Keys;
                AddOther(
                    "Chord",
                    $"{PresetFormatting.FormatButton(chord.Button)}  \u2190  {chordKeys}",
                    () => preset.Chords.Remove(chord));
            }

            foreach (var toggle in preset.Toggles)
            {
                AddOther(
                    "Toggle",
                    $"{PresetFormatting.FormatButton(toggle.Button)}  on  {PresetFormatting.FormatKey(toggle.Key)}",
                    () => preset.Toggles.Remove(toggle));
            }

            foreach (var macro in preset.Macros)
            {
                var steps = string.Join(", ", macro.Steps.Take(4).Select(step =>
                    $"{PresetFormatting.FormatCustom((uint)step.Function)} {step.HoldMilliseconds}ms"));
                if (macro.Steps.Count > 4)
                {
                    steps += ", \u2026";
                }

                var toggle = macro.IsToggle ? " (toggle)" : string.Empty;
                AddOther(
                    "Macro",
                    $"{PresetFormatting.FormatKey(macro.Key)}  \u2192  {steps}{toggle}",
                    () => preset.Macros.Remove(macro));
            }
        }

        OnPropertyChanged(nameof(HasOtherBindings));
        OnPropertyChanged(nameof(SelectedPresetSocd));
        OnPropertyChanged(nameof(CanAddButtonBinding));
        OnPropertyChanged(nameof(CanAddDpadBinding));
        OnPropertyChanged(nameof(CanAddAxisBinding));
        OnPropertyChanged(nameof(TargetSummary));
        AddButtonBindingCommand.RaiseCanExecuteChanged();
        AddDpadBindingCommand.RaiseCanExecuteChanged();
        AddAxisBindingCommand.RaiseCanExecuteChanged();
        RefreshDiagnostics();
    }

    private void RefreshDiagnostics()
    {
        ValidationErrors.Clear();
        ValidationWarnings.Clear();
        ChangeDetails.Clear();

        string changeSummary;
        if (SelectedPreset is not { } preset)
        {
            changeSummary = "Select a preset to inspect its validation and changes.";
        }
        else
        {
            var validation = PresetValidator.ValidateDetailed(preset);
            foreach (var error in validation.Errors)
            {
                ValidationErrors.Add(error);
            }

            foreach (var warning in validation.Warnings)
            {
                ValidationWarnings.Add(warning);
            }

            var comparison = _host.PresetManager.CompareWithSaved(preset);
            if (comparison is null)
            {
                changeSummary = "Not saved to the presets file yet.";
            }
            else if (comparison.HasChanges)
            {
                foreach (var difference in comparison.Differences)
                {
                    ChangeDetails.Add(difference);
                }

                changeSummary = $"{comparison.Differences.Count} unsaved change(s) relative to the saved file.";
            }
            else
            {
                changeSummary = "Matches the saved presets file.";
            }
        }

        ChangeSummary = changeSummary;
        OnPropertyChanged(nameof(ChangeSummary));
        OnPropertyChanged(nameof(HasValidationErrors));
        OnPropertyChanged(nameof(HasValidationWarnings));
        OnPropertyChanged(nameof(HasChangeDetails));
        OnPropertyChanged(nameof(CanResetSelectedPreset));
    }

    private void AddPreset()
    {
        var name = NewPresetName.Trim();
        if (name.Length == 0)
        {
            _setStatus("Enter a name for the new preset.", true);
            return;
        }

        if (_host.PresetManager.FindPreset(name) is not null)
        {
            _setStatus($"A preset named '{name}' already exists.", true);
            return;
        }

        try
        {
            var preset = new Preset { Name = name, SocdMode = SocdMode.None };
            _host.PresetManager.AddPreset(preset);
            NewPresetName = string.Empty;
            RefreshFromHost(preset);
            NotifyPresetsChanged();
            MarkDirty();
            _setStatus($"Preset '{name}' created. Add button bindings and save the presets file.");
        }
        catch (Exception exception)
        {
            _setStatus($"Creating the preset failed: {exception.Message}", true);
        }
    }

    private void DuplicatePreset()
    {
        if (SelectedPresetItem is not { } item)
        {
            return;
        }

        try
        {
            var source = item.Model;
            var copy = PresetJsonSerializer.FromJson(PresetJsonSerializer.ToJson(source));
            var baseName = string.IsNullOrWhiteSpace(source.Name) ? "preset" : source.Name;
            copy.Name = MakeUniqueName($"{baseName} copy");
            copy.SocdMode = source.SocdMode;
            _host.PresetManager.AddPreset(copy);
            RefreshFromHost(copy);
            NotifyPresetsChanged();
            MarkDirty();
            _setStatus($"Preset '{source.Name}' duplicated as '{copy.Name}'.");
        }
        catch (Exception exception)
        {
            _setStatus($"Duplicating the preset failed: {exception.Message}", true);
        }
    }

    private void DeletePreset()
    {
        if (SelectedPresetItem is not { } item)
        {
            return;
        }

        try
        {
            if (!_host.PresetManager.DeletePreset(item.Model))
            {
                _setStatus($"Preset '{item.Model.Name}' could not be deleted.", true);
                return;
            }

            RefreshFromHost();
            NotifyPresetsChanged();
            MarkDirty();
            _setStatus($"Preset '{item.Model.Name}' deleted. Save presets to persist the change.");
        }
        catch (Exception exception)
        {
            _setStatus($"Deleting the preset failed: {exception.Message}", true);
        }
    }

    private void AddButtonBinding()
    {
        if (SelectedPresetItem is not { } item || !CanAddButtonBinding)
        {
            return;
        }

        try
        {
            var binding = new PresetButton((uint)NewButton, NewKey);
            item.Model.Buttons.Add(binding);
            StopKeyCapture();
            item.Refresh();
            RefreshDetails();
            MarkDirty();
            _setStatus($"Bound {PresetFormatting.FormatButton(binding.Button)} to {PresetFormatting.FormatKey(binding.Key)} in '{item.Model.Name}'.");
        }
        catch (Exception exception)
        {
            _setStatus($"Adding the button binding failed: {exception.Message}", true);
        }
    }

    private void AddDpadBinding()
    {
        if (SelectedPresetItem is not { } item || !CanAddDpadBinding)
        {
            return;
        }

        try
        {
            var binding = new PresetDpad((int)NewDpadDirection, NewKey);
            item.Model.Dpads.Add(binding);
            StopKeyCapture();
            item.Refresh();
            RefreshDetails();
            MarkDirty();
            _setStatus(
                $"Bound D-pad {PresetFormatting.FormatDpad(binding.Direction)} to {PresetFormatting.FormatKey(binding.Key)} in '{item.Model.Name}'.");
        }
        catch (Exception exception)
        {
            _setStatus($"Adding the D-pad binding failed: {exception.Message}", true);
        }
    }

    private void AddAxisBinding()
    {
        if (SelectedPresetItem is not { } item || !CanAddAxisBinding)
        {
            return;
        }

        try
        {
            var binding = new PresetAxis((uint)NewStickAxis, (short)NewAxisDirection, NewKey);
            item.Model.Axes.Add(binding);
            StopKeyCapture();
            item.Refresh();
            RefreshDetails();
            MarkDirty();
            _setStatus(
                $"Bound stick axis {PresetFormatting.FormatAxis(binding.Axis, binding.Value)} to {PresetFormatting.FormatKey(binding.Key)} in '{item.Model.Name}'.");
        }
        catch (Exception exception)
        {
            _setStatus($"Adding the stick axis binding failed: {exception.Message}", true);
        }
    }

    private void RemoveButtonBinding(PresetButtonBindingViewModel? binding)
    {
        if (binding is null || SelectedPresetItem is not { } item || !CanEditSelectedPreset)
        {
            return;
        }

        try
        {
            if (item.Model.Buttons.Remove(binding.Model))
            {
                item.Refresh();
                RefreshDetails();
                MarkDirty();
                _setStatus($"Removed {binding.Description} from '{item.Model.Name}'.");
            }
        }
        catch (Exception exception)
        {
            _setStatus($"Removing the button binding failed: {exception.Message}", true);
        }
    }

    private void SavePresets()
    {
        try
        {
            _host.SavePresets();
            ClearDirty();
            RefreshDiagnostics();
            _setStatus($"Presets saved to {PresetsFilePath}.");
        }
        catch (Exception exception)
        {
            _setStatus($"Saving presets failed: {exception.Message}", true);
        }
    }

    private void ResetPreset()
    {
        if (SelectedPresetItem is not { } item || !CanEditSelectedPreset)
        {
            return;
        }

        if (!_host.PresetManager.ResetPreset(item.Model, out var error))
        {
            _setStatus(error ?? $"Preset '{item.Model.Name}' could not be reset.", true);
            return;
        }

        try
        {
            item.Refresh();
            RefreshDetails();
            Circular.RefreshFromModel();
            ClearDirty();
            NotifyPresetsChanged();
            _setStatus($"Preset '{item.Model.Name}' reset to the saved copy.");
        }
        catch (Exception exception)
        {
            _setStatus($"Resetting the preset failed: {exception.Message}", true);
        }
    }

    private void ExportPresetJson()
    {
        if (SelectedPreset is not { } preset)
        {
            return;
        }

        var path = ExchangePath.Trim();
        if (path.Length == 0)
        {
            _setStatus("Enter an export file path first.", true);
            return;
        }

        try
        {
            PresetExchange.ExportFile(preset, path);
            _setStatus($"Exported preset '{preset.Name}' to {path}.");
        }
        catch (Exception exception)
        {
            _setStatus($"Exporting preset failed: {exception.Message}", true);
        }
    }

    private void ImportPresetJson()
    {
        var path = ExchangePath.Trim();
        if (path.Length == 0)
        {
            _setStatus("Enter an import file path first.", true);
            return;
        }

        try
        {
            var imported = PresetExchange.ImportFile(path);
            if (imported.Presets.Count == 0)
            {
                _setStatus($"No presets found in {path}.", true);
                return;
            }

            var rejected = new List<string>();
            var accepted = new List<Preset>();
            foreach (var preset in imported.Presets)
            {
                var validation = PresetValidator.ValidateDetailed(preset);
                if (!validation.IsValid)
                {
                    rejected.Add($"'{preset.Name}': {string.Join("; ", validation.Errors)}");
                    continue;
                }

                var baseName = string.IsNullOrWhiteSpace(preset.Name) ? "Imported preset" : preset.Name.Trim();
                if (_host.PresetManager.FindPreset(baseName) is not null)
                {
                    baseName = MakeUniqueName($"{baseName} copy");
                }

                preset.Name = baseName;
                accepted.Add(preset);
            }

            if (accepted.Count == 0)
            {
                _setStatus($"Import rejected: {string.Join(" | ", rejected)}", true);
                return;
            }

            foreach (var preset in accepted)
            {
                _host.PresetManager.AddPreset(preset);
            }

            RefreshFromHost(accepted[0]);
            NotifyPresetsChanged();
            MarkDirty();
            RefreshDetails();
            OnPropertyChanged(nameof(SelectedPresetSocd));
            Circular.RefreshFromModel();
            var suffix = rejected.Count > 0 ? $" Skipped {rejected.Count} invalid preset(s): {string.Join(" | ", rejected)}" : string.Empty;
            _setStatus($"Imported {accepted.Count} preset(s) from {path} ({imported.Format}).{suffix}", rejected.Count > 0);
        }
        catch (Exception exception)
        {
            _setStatus($"Importing preset failed: {exception.Message}", true);
        }
    }

    private void ReloadPresets()
    {
        if (_hasUnsavedChanges
            && !_confirmDiscard("Discard unsaved changes before reloading presets from disk?"))
        {
            return;
        }

        try
        {
            if (_host.ReloadPresets())
            {
                RefreshFromHost();
                NotifyPresetsChanged();
                _setStatus($"Presets reloaded from {PresetsFilePath}.");
            }
            else
            {
                RefreshFromHost();
                NotifyPresetsChanged();
                _setStatus(
                    _host.LastPresetError ?? "The presets file could not be read; the default preset was restored.",
                    true);
            }
        }
        catch (Exception exception)
        {
            _setStatus($"Reloading presets failed: {exception.Message}", true);
        }
    }

    private void AssignPresetToSlot()
    {
        if (SelectedPresetItem is not { } item)
        {
            return;
        }

        var slotNumber = _host.SelectedSlot;
        try
        {
            if (!_host.SelectPresetForSlot(slotNumber, item.Model))
            {
                _setStatus($"Preset '{item.Model.Name}' could not be assigned to Controller {slotNumber}.", true);
                return;
            }

            RefreshTargetOptions();
            _setStatus($"Preset '{item.Model.Name}' assigned to Controller {slotNumber}.");
        }
        catch (Exception exception)
        {
            _setStatus($"Assigning the preset to the controller failed: {exception.Message}", true);
        }
    }

    private void CopyPresetBindings()
    {
        if (SelectedPreset is not { } preset)
        {
            return;
        }

        try
        {
            _presetClipboardJson = PresetJsonSerializer.ToJson(preset);
            OnPropertyChanged(nameof(HasClipboard));
            RaiseCommandStates();
            _setStatus($"Copied preset '{preset.Name}'.");
        }
        catch (Exception exception)
        {
            _setStatus($"Copying preset bindings failed: {exception.Message}", true);
        }
    }

    private void PastePresetBindings()
    {
        if (_presetClipboardJson is null)
        {
            return;
        }

        Preset clipboard;
        try
        {
            clipboard = PresetJsonSerializer.FromJson(_presetClipboardJson);
        }
        catch (Exception exception)
        {
            _setStatus($"Pasting preset bindings failed: {exception.Message}", true);
            return;
        }

        if (SelectedPresetItem is { } item)
        {
            if (_hasUnsavedChanges
                && !_confirmDiscard($"Discard unsaved changes to preset '{item.Model.Name}' before pasting bindings?"))
            {
                return;
            }

            try
            {
                ApplyPresetContentInPlace(item.Model, clipboard);
                item.Refresh();
                RefreshDetails();
                Circular.RefreshFromModel();
                MarkDirty();
                _setStatus($"Pasted bindings from '{clipboard.Name}' into preset '{item.Model.Name}'.");
            }
            catch (Exception exception)
            {
                _setStatus($"Pasting preset bindings failed: {exception.Message}", true);
            }

            return;
        }

        try
        {
            var name = string.IsNullOrWhiteSpace(clipboard.Name) ? "Pasted preset" : clipboard.Name.Trim();
            if (_host.PresetManager.FindPreset(name) is not null)
            {
                name = MakeUniqueName($"{name} copy");
            }

            clipboard.Name = name;
            _host.PresetManager.AddPreset(clipboard);
            RefreshFromHost(clipboard);
            NotifyPresetsChanged();
            MarkDirty();
            _setStatus($"Pasted preset '{clipboard.Name}' as a new preset.");
        }
        catch (Exception exception)
        {
            _setStatus($"Pasting preset bindings failed: {exception.Message}", true);
        }
    }

    private static void ApplyPresetContentInPlace(Preset target, Preset source)
    {
        // Keep the target object identity and its name so references held by the
        // Visual Mapper and slot presets remain valid after pasting.
        target.SocdMode = source.SocdMode;
        target.Buttons = new ObservableCollection<PresetButton>(source.Buttons);
        target.Triggers = new ObservableCollection<PresetTrigger>(source.Triggers);
        target.Axes = new ObservableCollection<PresetAxis>(source.Axes);
        target.Dpads = new ObservableCollection<PresetDpad>(source.Dpads);
        target.CustomFunctions = new ObservableCollection<PresetCustom>(source.CustomFunctions);
        target.Chords = new ObservableCollection<PresetChord>(source.Chords);
        target.Toggles = new ObservableCollection<PresetToggle>(source.Toggles);
        target.Macros = new ObservableCollection<PresetMacro>(source.Macros);
        target.CircularMotion = source.CircularMotion ?? new AnalogCircularMotionProfile();
        target.FullRotations = new ObservableCollection<PresetFullRotation>(source.FullRotations);
    }

    private void CopyPresetToProfile()
    {
        if (SelectedPreset is not { } preset)
        {
            return;
        }

        if (FindSelectedMappingProfile() is not { } profile)
        {
            _setStatus("Select a mapping profile to copy the preset bindings to.", true);
            return;
        }

        try
        {
            var clone = CloneProfile(profile);
            var imported = PresetMappingAdapter.ApplyPresetToProfile(preset, clone);
            var errors = clone.Validate();
            if (errors.Count > 0)
            {
                _setStatus($"Copying preset bindings failed: {string.Join("; ", errors)}", true);
                return;
            }

            PresetMappingAdapter.ApplyPresetToProfile(preset, profile);
            _host.SaveMappingProfile(profile);
            RefreshTargetOptions();
            MappingProfileCopied?.Invoke(this, EventArgs.Empty);
            _setStatus($"Copied {imported} binding(s) from preset '{preset.Name}' to mapping profile '{profile.Name}'.");
        }
        catch (Exception exception)
        {
            _setStatus($"Copying preset bindings to the mapping profile failed: {exception.Message}", true);
        }
    }

    private void CopyProfileToPreset()
    {
        if (SelectedPresetItem is not { } item)
        {
            _setStatus("Select a preset before copying profile bindings.", true);
            return;
        }

        if (FindSelectedMappingProfile() is not { } profile)
        {
            _setStatus("Select a mapping profile to copy bindings from.", true);
            return;
        }

        if (_hasUnsavedChanges
            && !_confirmDiscard($"Discard unsaved changes to preset '{item.Model.Name}' before copying bindings from mapping profile '{profile.Name}'?"))
        {
            return;
        }

        try
        {
            var count = PresetMappingAdapter.ApplyProfileToPreset(profile, item.Model);
            item.Refresh();
            RefreshDetails();
            Circular.RefreshFromModel();
            MarkDirty();
            NotifyPresetsChanged();
            _setStatus($"Copied {count} binding(s) from mapping profile '{profile.Name}' into preset '{item.Model.Name}'.");
        }
        catch (Exception exception)
        {
            _setStatus($"Copying profile bindings into the preset failed: {exception.Message}", true);
        }
    }

    private MappingProfile? FindSelectedMappingProfile()
    {
        if (_selectedMappingProfileOption is not { } option)
        {
            return null;
        }

        return _host.MappingProfiles.FirstOrDefault(profile =>
            string.Equals(profile.ProfileId, option.ProfileId, StringComparison.OrdinalIgnoreCase));
    }

    private static MappingProfile CloneProfile(MappingProfile profile)
    {
        var documentJson = MappingProfileStore.ToJson(new[] { profile });
        return MappingProfileStore.FromJson(documentJson).Single();
    }

    private string MakeUniqueName(string baseName)
    {
        var candidate = baseName;
        for (var suffix = 2; _host.PresetManager.FindPreset(candidate) is not null; suffix++)
        {
            candidate = $"{baseName} {suffix}";
        }

        return candidate;
    }

    private void RaiseCommandStates()
    {
        DuplicatePresetCommand.RaiseCanExecuteChanged();
        DeletePresetCommand.RaiseCanExecuteChanged();
        AddButtonBindingCommand.RaiseCanExecuteChanged();
        AddDpadBindingCommand.RaiseCanExecuteChanged();
        AddAxisBindingCommand.RaiseCanExecuteChanged();
        RemoveButtonBindingCommand.RaiseCanExecuteChanged();
        ToggleKeyCaptureCommand?.RaiseCanExecuteChanged();
        AssignPresetToSlotCommand?.RaiseCanExecuteChanged();
        CopyPresetBindingsCommand?.RaiseCanExecuteChanged();
        PastePresetBindingsCommand?.RaiseCanExecuteChanged();
        CopyPresetToProfileCommand?.RaiseCanExecuteChanged();
        CopyProfileToPresetCommand?.RaiseCanExecuteChanged();
        ResetPresetCommand?.RaiseCanExecuteChanged();
        ExportPresetJsonCommand?.RaiseCanExecuteChanged();
        ImportPresetJsonCommand?.RaiseCanExecuteChanged();
    }
}
