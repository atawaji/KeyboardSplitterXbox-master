namespace Bread.Desktop.ViewModels;

using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using Bread.Application;
using Bread.Core.Common;
using Bread.Core.Domain;
using Bread.Core.Input;
using Bread.Core.Preset;
using Bread.Desktop.Commands;
using Bread.Desktop.Rendering;
using Bread.Desktop.Services;
using Bread.Desktop.Visualization;

/// <summary>Which stick axis a mapper click targets when a stick control is selected.</summary>
public enum StickAxisTarget
{
    X,
    Y,
}

/// <summary>Filter applied to the binding list below the visual models.</summary>
public enum BindingFilterMode
{
    All,
    Assigned,
    Unassigned,
}

/// <summary>Selectable controller slot shown in the mapper target selector.</summary>
public sealed record SlotTargetOption(uint SlotNumber)
{
    public string DisplayName => $"Controller {SlotNumber}";
}

/// <summary>Selectable mapping profile shown in the mapper target selector.</summary>
public sealed record MappingProfileOption(string ProfileId, string Name)
{
    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? ProfileId : Name;
}

/// <summary>Selectable physical mouse for live highlighting and mapping identity.</summary>
public sealed record MouseDeviceOption(string DeviceId, string DeviceKey, string DisplayName, bool IsAny);

/// <summary>A mesh file that can be assigned to a mouse control in the correction UI.</summary>
public sealed record ModelPartOption(string FileName)
{
    public string DisplayLabel => string.IsNullOrEmpty(FileName) ? "(none)" : FileName;
}

/// <summary>A searchable binding-list filter entry.</summary>
public sealed record BindingFilterOption(string Label, BindingFilterMode Mode);

/// <summary>
/// View model for the three-model visual mapper workspace (keyboard, mouse and controller).
/// Drives the real 3D models, exposes per-control visual states, live mouse movement feedback,
/// the click-to-map workflow in all directions, layout correction, undo/redo and binding tools.
/// </summary>
public sealed class VisualMapperViewModel : ObservableObject, IControllerVisualSource, IDisposable
{
    private const int MaxUndoDepth = 100;

    private readonly BreadHost _host;
    private readonly StatusReporter _setStatus;
    private readonly InputStateStore _inputStateStore;
    private readonly VisualLayoutRegistry _layoutRegistry;
    private readonly PresetCircularMotionViewModel _circular;
    private readonly Func<string, bool> _confirmDiscard;

    private MappingProfile _profile;
    private MappingEditorState _editor;

    private readonly ObservableCollection<VisualKeyState> _keyStates = new();
    private readonly ObservableCollection<VisualControlState> _controlStates = new();
    private readonly ObservableCollection<VisualMouseState> _mouseStates = new();
    private readonly ObservableCollection<VisualMouseState> _visibleMouseControls = new();
    private readonly ObservableCollection<MouseLayoutRowViewModel> _mouseLayoutRows = new();
    private readonly ObservableCollection<BindingRowViewModel> _bindingRows = new();
    private readonly ObservableCollection<string> _conflictPreview = new();
    private readonly Dictionary<InputKey, VisualKeyState> _keysByInputKey = new();
    private readonly Dictionary<string, VisualControlState> _controlsById = new();
    private readonly Dictionary<string, VisualMouseState> _mouseByControlId = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<VisualKeyState> _extraKeyStates = new();
    private readonly List<InputMapping> _clipboard = new();
    private readonly Stack<ProfileSnapshot> _undoStack = new();
    private readonly Stack<ProfileSnapshot> _redoStack = new();
    private readonly List<ModelPartOption> _partFileOptions = new();

    private VisualKeyState? _selectedKey;
    private VisualControlState? _selectedControl;
    private VisualMouseState? _selectedMouseControl;
    private string _searchText = string.Empty;
    private string _statusMessage = "Ready.";
    private string _rendererStatusText = RenderDiagnostics.CurrentStatusText;
    private bool _isDetecting;
    private string _detectPrompt = "Select a control to begin mapping.";
    private StickAxisTarget _selectedStickAxis = StickAxisTarget.X;
    private bool _showAllMouseControls;
    private int _mouseLayoutRevision;
    private string _savedSignature = string.Empty;
    private ProfileDiscardState? _discardState;
    private bool _disposed;

    // Mouse device selection
    private MouseDeviceOption? _selectedMouseOption;
    private string _selectedMouseDeviceId = MouseControls.DeviceId;
    private bool _suppressDeviceStatus;

    // Live mouse movement feedback
    private int _lastMouseDeltaX;
    private int _lastMouseDeltaY;
    private double _mouseVectorX;
    private double _mouseVectorY;
    private bool _isMouseMoving;
    private CancellationTokenSource? _movementCts;

    // Targets
    private bool _isSwitchingTarget;
    private SlotTargetOption? _selectedSlotOption;
    private MappingProfileOption? _selectedMappingProfileOption;

    // Binding list
    private BindingFilterMode _bindingFilter = BindingFilterMode.All;
    private string _bindingSearchText = string.Empty;
    private BindingRowViewModel? _selectedBindingRow;
    private bool _suppressBindingSelection;

    // Mapping contexts (layers inside the active profile)
    private readonly ObservableCollection<MappingContextRowViewModel> _contexts = new();
    private readonly ObservableCollection<string> _effectiveMappingRows = new();
    private readonly ObservableCollection<string> _contextDiagnostics = new();
    private MappingContextRowViewModel? _selectedContext;
    private InputKey? _selectedContextSourceKey;
    private ContextTargetOption? _selectedContextTargetOption;

    public VisualMapperViewModel(
        BreadHost host,
        StatusReporter setStatus,
        InputStateStore inputStateStore,
        VisualLayoutRegistry layoutRegistry,
        MappingProfile profile,
        PresetCircularMotionViewModel? circular = null,
        Func<string, bool>? confirmDiscard = null)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _setStatus = setStatus ?? throw new ArgumentNullException(nameof(setStatus));
        _inputStateStore = inputStateStore ?? throw new ArgumentNullException(nameof(inputStateStore));
        _layoutRegistry = layoutRegistry ?? throw new ArgumentNullException(nameof(layoutRegistry));
        _profile = profile ?? throw new ArgumentNullException(nameof(profile));
        _confirmDiscard = confirmDiscard ?? (_ => true);
        _circular = circular ?? new PresetCircularMotionViewModel(host);
        _circular.PresetSelectionChanged += OnCircularPresetSelectionChanged;

        _editor = new MappingEditorState(_profile, _layoutRegistry);

        // Initialize layouts
        _layoutRegistry.Register(AnsiKeyboardLayout.Create());
        _layoutRegistry.Register(IsoKeyboardLayout.Create());
        _layoutRegistry.Register(XboxControllerLayout.Create());
        _layoutRegistry.Register(DualSenseControllerLayout.Create());

        InitializeMouseStates();
        InitializePartFileOptions();

        _selectedKeyboardLayout = _layoutRegistry.GetKeyboardLayout(_profile.KeyboardLayoutId)
            ?? _layoutRegistry.GetKeyboardLayout(AnsiKeyboardLayout.LayoutId)!;
        _selectedControllerLayout = _layoutRegistry.GetControllerLayout(_profile.ControllerVisualLayoutId)
            ?? _layoutRegistry.GetControllerLayout(XboxControllerLayout.LayoutId)!;

        // Commands
        SelectKeyCommand = new RelayCommand<InputKey>(key => SelectKey(key));
        SelectControlCommand = new RelayCommand<string>(id => SelectControl(id));
        SelectMouseControlCommand = new RelayCommand<string>(id => SelectMouseControl(id));
        DetectInputCommand = new RelayCommand(() => StartDetect(), () => !_isDetecting);
        CancelCommand = new RelayCommand(CancelMapping);
        ClearMappingCommand = new RelayCommand<InputKey>(key => ClearKeyMapping(key),
            key => _selectedKey is not null);
        ClearSelectedMappingCommand = new RelayCommand(() => ClearSelectedMapping(),
            () => _selectedKey is not null || _selectedControl is not null || _selectedMouseControl is not null);
        ClearSelectedMappingWithConfirmCommand = new RelayCommand(ClearSelectedMappingWithConfirm,
            () => _selectedKey is not null || _selectedControl is not null || _selectedMouseControl is not null);
        ClearAllMappingsCommand = new RelayCommand(() => ClearAllMappings(recordUndo: true), () => _profile.Mappings.Count > 0);
        ClearAllMappingsWithConfirmCommand = new RelayCommand(ClearAllMappingsWithConfirm, () => _profile.Mappings.Count > 0);
        SaveProfileCommand = new RelayCommand(SaveProfile);
        StartKeyboardToGamepadCommand = new RelayCommand(() => StartMapping(MappingDirection.KeyboardToGamepad));
        StartGamepadToKeyboardCommand = new RelayCommand(() => StartMapping(MappingDirection.GamepadToKeyboard));
        StartMouseToGamepadCommand = new RelayCommand(() => StartMapping(MappingDirection.MouseToGamepad));
        ApplyPresetBindingsCommand = new RelayCommand(ApplyPresetBindings);
        UndoCommand = new RelayCommand(Undo, () => _undoStack.Count > 0);
        RedoCommand = new RelayCommand(Redo, () => _redoStack.Count > 0);
        CopyBindingsCommand = new RelayCommand(CopyBindings);
        PasteBindingsCommand = new RelayCommand(PasteBindings, () => _clipboard.Count > 0);
        ResetMouseLayoutCommand = new RelayCommand(ResetMouseLayout);
        SelectBindingRowCommand = new RelayCommand<BindingRowViewModel>(row => SelectBindingRow(row));
        AddContextCommand = new RelayCommand(AddContext);
        RemoveContextCommand = new RelayCommand(RemoveSelectedContext, () => _selectedContext is not null);
        AddContextMappingCommand = new RelayCommand(AddContextMapping, CanAddContextMapping);
        CancelContextCommand = new RelayCommand(CancelActiveContext);
        _selectedContextSourceKey = ContextSourceKeyOptions.FirstOrDefault(key => key == InputKey.A);
        if (_selectedContextSourceKey is null || _selectedContextSourceKey == InputKey.None)
        {
            _selectedContextSourceKey = ContextSourceKeyOptions.FirstOrDefault();
        }

        Composition = new MappingCompositionViewModel(
            _host,
            _setStatus,
            () => _profile,
            OnCompositionProfileEdited,
            OnCompositionProfileSaved,
            ContextSourceKeyOptions,
            () => ContextTargetOptions.ToList());

        // Subscribe to live input
        _host.InputManager.InputActivity += OnInputActivity;
        _host.InputManager.InputDeviceChanged += OnInputDeviceChanged;
        _host.MouseMovementObserved += OnMouseMovementObserved;
        _host.PropertyChanged += OnHostPropertyChanged;
        _inputStateStore.StateChanged += OnInputStateChanged;
        RenderDiagnostics.Changed += OnRenderDiagnosticsChanged;

        // Collections feeding the views
        FillMouseDevices(suppressStatus: true);
        RebuildKeyboardKeys();
        RebuildControllerControls();
        ApplyHiddenMouseStatesFromProfile();
        RebuildVisibleMouseControls();
        BuildMouseLayoutRows();
        RefreshTargetOptions();
        RefreshAfterProfileMutation(rebuildLayoutRows: false);
        RebuildContexts();
        RefreshHostContextState();
        Composition.RefreshFromHost();
        RefreshCircularPresets();
        _savedSignature = ComputeProfileSignature();
        _discardState = CaptureDiscardState();
        OnPropertyChanged(nameof(HasUnsavedChanges));
        OnPropertyChanged(nameof(SelectedPresetName));
        OnPropertyChanged(nameof(TargetSummary));
        StatusMessage = "Ready.";
    }

    /// <summary>
    /// Shared circular-motion and full-rotation editor for the selected preset. In the running
    /// application this is the same instance as <see cref="PresetsViewModel.Circular"/>.
    /// </summary>
    public PresetCircularMotionViewModel Circular => _circular;

    public ObservableCollection<Preset> CircularPresets { get; } = new();

    /// <summary>Raised after the mapper saves and synchronises preset bindings.</summary>
    public event EventHandler? PresetsChanged;

    /// <summary>
    /// Preset being edited by the circular-motion panel in the Visual Mapper. This is the same
    /// canonical <see cref="Preset"/> instance stored by the host, so edits persist and appear
    /// in the Presets tab editor too.
    /// </summary>
    public Preset? SelectedCircularPreset
    {
        get => _circular.Preset;
        set
        {
            if (value is null || ReferenceEquals(_circular.Preset, value))
            {
                return;
            }

            _circular.Attach(value);
            OnPropertyChanged();
            if (_host.Presets.Any(preset => ReferenceEquals(preset, value)))
            {
                _host.SelectPresetForSlot(_host.SelectedSlot, value);
            }

            OnPropertyChanged(nameof(SelectedPresetName));
            OnPropertyChanged(nameof(TargetSummary));
        }
    }

    /// <summary>
    /// Rebuilds the circular-motion preset selector from the host's presets while keeping the
    /// current selection (or rematching it by name after a reload).
    /// </summary>
    public void RefreshCircularPresets()
    {
        var current = _circular.Preset;
        var presets = _host.Presets;
        Preset? selected = current is not null
            ? presets.FirstOrDefault(preset => ReferenceEquals(preset, current))
                ?? presets.FirstOrDefault(preset => string.Equals(preset.Name, current.Name, StringComparison.OrdinalIgnoreCase))
            : null;
        selected ??= presets.FirstOrDefault();

        if (CircularPresets.Count != presets.Count
            || presets.Where((preset, index) => !ReferenceEquals(CircularPresets[index], preset)).Any())
        {
            CircularPresets.Clear();
            foreach (var preset in presets)
            {
                CircularPresets.Add(preset);
            }
        }

        if (selected is not null && !ReferenceEquals(_circular.Preset, selected))
        {
            _circular.Attach(selected);
        }

        OnPropertyChanged(nameof(SelectedCircularPreset));
    }

    private void OnCircularPresetSelectionChanged(object? sender, EventArgs e) =>
        OnPropertyChanged(nameof(SelectedCircularPreset));

    // Layouts
    private KeyboardLayoutDefinition? _selectedKeyboardLayout;
    public KeyboardLayoutDefinition SelectedKeyboardLayout
    {
        get => _selectedKeyboardLayout!;
        set
        {
            if (value is null || ReferenceEquals(_selectedKeyboardLayout, value))
            {
                return;
            }

            if (_disposed)
            {
                return;
            }

            var before = CaptureSnapshot();
            if (SetProperty(ref _selectedKeyboardLayout, value))
            {
                _profile.KeyboardLayoutId = value.LayoutId;
                RebuildKeyboardKeys();
                RebuildBindingRows();
                RecordUndo(before);
                MarkProfileChanged();
                StatusMessage = $"Keyboard layout: {value.DisplayName}";
            }
        }
    }

    private ControllerLayoutDefinition? _selectedControllerLayout;
    public ControllerLayoutDefinition SelectedControllerLayout
    {
        get => _selectedControllerLayout!;
        set
        {
            if (value is null || ReferenceEquals(_selectedControllerLayout, value))
            {
                return;
            }

            if (_disposed)
            {
                return;
            }

            var before = CaptureSnapshot();
            if (SetProperty(ref _selectedControllerLayout, value))
            {
                _profile.ControllerVisualLayoutId = value.LayoutId;
                RebuildControllerControls();
                RebuildBindingRows();
                RecordUndo(before);
                MarkProfileChanged();
                StatusMessage = $"Controller layout: {value.DisplayName}";
            }
        }
    }

    public IReadOnlyList<KeyboardLayoutDefinition> KeyboardLayouts =>
        _layoutRegistry.KeyboardLayouts;

    public IReadOnlyList<ControllerLayoutDefinition> ControllerLayouts =>
        _layoutRegistry.ControllerLayouts;

    /// <summary>Compact label for the bundled keyboard model (no numpad on the 3D model).</summary>
    public string CurrentKeyboardModelLabel => SelectedKeyboardLayout is null
        ? "Compact keyboard model (no numpad)"
        : $"Compact keyboard model · {SelectedKeyboardLayout.DisplayName} (no numpad)";

    /// <summary>
    /// Human-readable renderer state: whether the dedicated-GPU preference is active, which
    /// adapter Avalonia selected and whether Skia produced a GPU or software context.
    /// </summary>
    public string RendererStatusText => _rendererStatusText;

    // Source model visibility: the controller model is always shown; the keyboard/mouse switch
    // picks which source model sits beside it on narrow windows, and wide windows show all
    // three models at once.
    private bool _isWideLayout;
    private bool _showMouseSourceModel;

    public bool IsWideLayout => _isWideLayout;

    public bool ShowKeyboardSourceSwitch => !_isWideLayout;

    public bool ShowKeyboardModel => _isWideLayout || !_showMouseSourceModel;

    public bool ShowMouseModel => _isWideLayout || _showMouseSourceModel;

    public bool IsKeyboardSourceModelSelected
    {
        get => !_showMouseSourceModel;
        set
        {
            if (value)
            {
                SetSourceModel(showMouse: false);
            }
        }
    }

    public bool IsMouseSourceModelSelected
    {
        get => _showMouseSourceModel;
        set
        {
            if (value)
            {
                SetSourceModel(showMouse: true);
            }
        }
    }

    private void SetSourceModel(bool showMouse)
    {
        if (_showMouseSourceModel == showMouse)
        {
            return;
        }

        _showMouseSourceModel = showMouse;
        OnPropertyChanged(nameof(IsKeyboardSourceModelSelected));
        OnPropertyChanged(nameof(IsMouseSourceModelSelected));
        OnPropertyChanged(nameof(ShowKeyboardModel));
        OnPropertyChanged(nameof(ShowMouseModel));
    }

    /// <summary>Called by the page when its available width crosses the three-model threshold.</summary>
    public void SetWideLayout(bool wide)
    {
        if (_isWideLayout == wide)
        {
            return;
        }

        _isWideLayout = wide;
        OnPropertyChanged(nameof(IsWideLayout));
        OnPropertyChanged(nameof(ShowKeyboardSourceSwitch));
        OnPropertyChanged(nameof(ShowKeyboardModel));
        OnPropertyChanged(nameof(ShowMouseModel));
    }

    // Visual states
    public ObservableCollection<VisualKeyState> KeyStates => _keyStates;
    public ObservableCollection<VisualControlState> ControlStates => _controlStates;
    public ObservableCollection<VisualMouseState> MouseStates => _mouseStates;

    /// <summary>Mouse controls currently represented on screen; unavailable/hidden controls are excluded.</summary>
    public ObservableCollection<VisualMouseState> VisibleMouseControls => _visibleMouseControls;

    public ObservableCollection<MouseLayoutRowViewModel> MouseLayoutRows => _mouseLayoutRows;

    public IReadOnlyList<ModelPartOption> PartFileOptions => _partFileOptions;

    public bool ShowAllMouseControls
    {
        get => _showAllMouseControls;
        set
        {
            if (SetProperty(ref _showAllMouseControls, value))
            {
                foreach (var state in _mouseStates)
                {
                    state.SetShowAll(value);
                }

                RebuildVisibleMouseControls();
            }
        }
    }

    public MouseLayoutProfile MouseLayout => _profile.MouseLayout;

    public int MouseLayoutRevision
    {
        get => _mouseLayoutRevision;
        private set => SetProperty(ref _mouseLayoutRevision, value);
    }

    // Selection
    public VisualKeyState? SelectedKey
    {
        get => _selectedKey;
        set
        {
            if (SetProperty(ref _selectedKey, value))
            {
                ClearMappingCommand?.RaiseCanExecuteChanged();
                ClearSelectedMappingCommand?.RaiseCanExecuteChanged();
                ClearSelectedMappingWithConfirmCommand?.RaiseCanExecuteChanged();
                UpdateMappingHighlights();
                OnPropertyChanged(nameof(SelectionSummary));
            }
        }
    }

    public VisualControlState? SelectedControl
    {
        get => _selectedControl;
        set
        {
            if (SetProperty(ref _selectedControl, value))
            {
                ClearSelectedMappingCommand?.RaiseCanExecuteChanged();
                ClearSelectedMappingWithConfirmCommand?.RaiseCanExecuteChanged();
                UpdateMappingHighlights();
                OnPropertyChanged(nameof(SelectionSummary));
            }
        }
    }

    public VisualMouseState? SelectedMouseControl
    {
        get => _selectedMouseControl;
        set
        {
            if (SetProperty(ref _selectedMouseControl, value))
            {
                ClearSelectedMappingCommand?.RaiseCanExecuteChanged();
                ClearSelectedMappingWithConfirmCommand?.RaiseCanExecuteChanged();
                UpdateMappingHighlights();
                OnPropertyChanged(nameof(SelectionSummary));
            }
        }
    }

    /// <summary>Human readable summary of the currently selected key or controller control.</summary>
    public string SelectionSummary
    {
        get
        {
            if (_selectedKey is not null)
            {
                return $"Keyboard key: {_selectedKey.Label}";
            }

            if (_selectedControl is not null)
            {
                return _selectedControl.Definition.ControlType == ControllerControlType.Stick
                    ? $"Controller control: {_selectedControl.Label} ({GetSelectedAxisLabel(_selectedControl.Definition)})"
                    : $"Controller control: {_selectedControl.Label}";
            }

            if (_selectedMouseControl is not null)
            {
                return $"Mouse control: {_selectedMouseControl.Label}";
            }

            return "Nothing selected - click a key or controller control to inspect it.";
        }
    }

    /// <summary>
    /// Chooses which axis of a stick control a keyboard-to-gamepad mapping targets.
    /// Applies to subsequent stick target selections; existing mappings are not rewritten.
    /// </summary>
    public StickAxisTarget SelectedStickAxis
    {
        get => _selectedStickAxis;
        set
        {
            if (SetProperty(ref _selectedStickAxis, value))
            {
                OnPropertyChanged(nameof(SelectedStickAxisIndex));
                OnPropertyChanged(nameof(SelectionSummary));
                UpdateMappingHighlights();
                StatusMessage = $"Stick target axis: {(value == StickAxisTarget.Y ? "Y" : "X")}";
            }
        }
    }

    /// <summary>Two-way index adapter for the mapper axis selector (0 = X, 1 = Y).</summary>
    public int SelectedStickAxisIndex
    {
        get => _selectedStickAxis == StickAxisTarget.Y ? 1 : 0;
        set => SelectedStickAxis = value == 1 ? StickAxisTarget.Y : StickAxisTarget.X;
    }

    // Editor state
    public MappingEditorMode EditorMode => _editor.Mode;

    public bool IsCapturing => _isDetecting;

    public string StatusMessage
    {
        get => _statusMessage;
        private set => SetProperty(ref _statusMessage, value);
    }

    public string DetectPrompt
    {
        get => _detectPrompt;
        private set => SetProperty(ref _detectPrompt, value);
    }

    public string SearchText
    {
        get => _searchText;
        set
        {
            if (SetProperty(ref _searchText, value))
            {
                ApplySearchFilter();
            }
        }
    }

    public IReadOnlyList<InputMapping> Mappings => _editor.Mappings;

    /// <summary>Human readable mapping count for the mapper inspector.</summary>
    public string MappingSummary => _profile.Mappings.Count == 1
        ? "1 mapping"
        : $"{_profile.Mappings.Count} mappings";

    // Targets
    public ObservableCollection<SlotTargetOption> SlotOptions { get; } = new();
    public ObservableCollection<MappingProfileOption> MappingProfileOptions { get; } = new();

    public SlotTargetOption? SelectedSlotOption
    {
        get => _selectedSlotOption;
        set
        {
            if (value is null || ReferenceEquals(_selectedSlotOption, value) || _isSwitchingTarget)
            {
                return;
            }

            if (value.SlotNumber == (_selectedSlotOption?.SlotNumber ?? _host.SelectedSlot))
            {
                return;
            }

            if (HasUnsavedChanges)
            {
                if (!_confirmDiscard($"Discard unsaved changes to mapping profile '{_profile.Name}' before switching controller?"))
                {
                    OnPropertyChanged();
                    return;
                }

                DiscardUnsavedEdits();
            }

            var previous = _selectedSlotOption;
            _isSwitchingTarget = true;
            bool switched;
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

            _selectedSlotOption = value;
            OnPropertyChanged();
            AdoptHostActiveProfileIfNeeded();
            RefreshTargetOptions();
            StatusMessage = $"Editing Controller {value.SlotNumber} · {_profile.Name}.";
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

            if (string.Equals(value.ProfileId, _profile.ProfileId, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (HasUnsavedChanges)
            {
                if (!_confirmDiscard($"Discard unsaved changes to mapping profile '{_profile.Name}' before switching profile?"))
                {
                    OnPropertyChanged();
                    return;
                }

                DiscardUnsavedEdits();
            }

            var previous = _selectedMappingProfileOption;
            _isSwitchingTarget = true;
            bool assigned;
            try
            {
                assigned = _host.AssignMappingProfileToSlot(_host.SelectedSlot, value.ProfileId);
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

            AdoptHostActiveProfileIfNeeded();
            RefreshTargetOptions();
            StatusMessage = $"Mapping profile: {_profile.Name}.";
        }
    }

    public string SelectedSlotDisplay => $"Controller {(int)(_selectedSlotOption?.SlotNumber ?? _host.SelectedSlot)}";

    public string SelectedPresetName => _host.SelectedPreset?.Name ?? "(none)";

    public string TargetSummary =>
        $"Editing Controller {(int)(_selectedSlotOption?.SlotNumber ?? _host.SelectedSlot)} · profile '{_profile.Name}' · preset '{SelectedPresetName}'";

    // Mouse devices and live feedback
    public ObservableCollection<MouseDeviceOption> MouseDeviceOptions { get; } = new();

    public MouseDeviceOption? SelectedMouseOption
    {
        get => _selectedMouseOption;
        set
        {
            if (value is null || _selectedMouseOption is not null
                && string.Equals(_selectedMouseOption.DeviceId, value.DeviceId, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            _selectedMouseOption = value;
            _selectedMouseDeviceId = value.DeviceId;
            OnPropertyChanged();
            OnPropertyChanged(nameof(SelectedMouseDeviceId));
            OnPropertyChanged(nameof(SelectedMouseDeviceLabel));
            OnPropertyChanged(nameof(IsAnyMouseSelected));
            ResetMouseLiveStates();
            if (!_suppressDeviceStatus)
            {
                StatusMessage = $"Mouse device: {value.DisplayName}";
            }
        }
    }

    public string SelectedMouseDeviceId => _selectedMouseDeviceId;

    public string SelectedMouseDeviceLabel => _selectedMouseOption?.DisplayName ?? "Any mouse";

    public bool IsAnyMouseSelected => _selectedMouseOption?.IsAny ?? true;

    public int LastMouseDeltaX
    {
        get => _lastMouseDeltaX;
        private set
        {
            if (SetProperty(ref _lastMouseDeltaX, value))
            {
                OnPropertyChanged(nameof(MouseVectorReadout));
            }
        }
    }

    public int LastMouseDeltaY
    {
        get => _lastMouseDeltaY;
        private set
        {
            if (SetProperty(ref _lastMouseDeltaY, value))
            {
                OnPropertyChanged(nameof(MouseVectorReadout));
            }
        }
    }

    public double MouseVectorX
    {
        get => _mouseVectorX;
        private set
        {
            if (SetProperty(ref _mouseVectorX, value))
            {
                OnPropertyChanged(nameof(MouseVectorEndX));
                OnPropertyChanged(nameof(MouseVectorEndPoint));
                OnPropertyChanged(nameof(MouseVectorReadout));
            }
        }
    }

    public double MouseVectorY
    {
        get => _mouseVectorY;
        private set
        {
            if (SetProperty(ref _mouseVectorY, value))
            {
                OnPropertyChanged(nameof(MouseVectorEndY));
                OnPropertyChanged(nameof(MouseVectorEndPoint));
                OnPropertyChanged(nameof(MouseVectorReadout));
            }
        }
    }

    public double MouseVectorEndX => 80.0 + (MouseVectorX * 58.0);
    public double MouseVectorEndY => 80.0 + (MouseVectorY * 58.0);
    public Avalonia.Point MouseVectorEndPoint => new(MouseVectorEndX, MouseVectorEndY);

    public bool IsMouseMoving
    {
        get => _isMouseMoving;
        private set => SetProperty(ref _isMouseMoving, value);
    }

    public string MouseDirectionLabel
    {
        get
        {
            var dx = MouseVectorX;
            var dy = MouseVectorY;
            if (Math.Abs(dx) < 0.05 && Math.Abs(dy) < 0.05)
            {
                return "Idle";
            }

            if (Math.Abs(dx) < 0.2)
            {
                return dy < 0 ? "Up" : "Down";
            }

            if (Math.Abs(dy) < 0.2)
            {
                return dx < 0 ? "Left" : "Right";
            }

            return (dy < 0 ? "Up" : "Down") + (dx < 0 ? "-Left" : "-Right");
        }
    }

    public string MouseVectorReadout =>
        $"{LastMouseDeltaX:+#;-#;0}, {LastMouseDeltaY:+#;-#;0} · {MouseDirectionLabel}";

    // Undo / redo and dirty state
    public bool HasUnsavedChanges => !string.Equals(ComputeProfileSignature(), _savedSignature, StringComparison.Ordinal);

    public bool CanUndo => _undoStack.Count > 0;
    public bool CanRedo => _redoStack.Count > 0;

    // Conflicts
    public ObservableCollection<string> ConflictPreview => _conflictPreview;
    public bool HasConflicts => _conflictPreview.Count > 0;
    public string ConflictSummary => _conflictPreview.Count == 0
        ? "No conflicts"
        : _conflictPreview.Count == 1 ? "1 conflict" : $"{_conflictPreview.Count} conflicts";

    // Binding list
    public ObservableCollection<BindingRowViewModel> BindingRows => _bindingRows;
    public IReadOnlyList<BindingFilterOption> BindingFilterOptions { get; } = new[]
    {
        new BindingFilterOption("All", BindingFilterMode.All),
        new BindingFilterOption("Assigned", BindingFilterMode.Assigned),
        new BindingFilterOption("Unassigned", BindingFilterMode.Unassigned),
    };

    public BindingFilterMode BindingFilter
    {
        get => _bindingFilter;
        set
        {
            if (SetProperty(ref _bindingFilter, value))
            {
                OnPropertyChanged(nameof(BindingFilterIndex));
                RebuildBindingRows();
            }
        }
    }

    public int BindingFilterIndex
    {
        get => (int)_bindingFilter;
        set => BindingFilter = (BindingFilterMode)Math.Clamp(value, 0, 2);
    }

    public string BindingSearchText
    {
        get => _bindingSearchText;
        set
        {
            if (SetProperty(ref _bindingSearchText, value))
            {
                RebuildBindingRows();
            }
        }
    }

    public BindingRowViewModel? SelectedBindingRow
    {
        get => _selectedBindingRow;
        set
        {
            if (SetProperty(ref _selectedBindingRow, value))
            {
                foreach (var row in _bindingRows)
                {
                    row.IsSelected = ReferenceEquals(row, value);
                }

                if (!_suppressBindingSelection && value is not null)
                {
                    SelectBindingRow(value);
                }
            }
        }
    }

    public string BindingRowCountText => _bindingRows.Count == 1 ? "1 row" : $"{_bindingRows.Count} rows";

    public bool CanPaste => _clipboard.Count > 0;

    // Mapping contexts
    public ObservableCollection<MappingContextRowViewModel> Contexts => _contexts;

    public MappingContextRowViewModel? SelectedContext
    {
        get => _selectedContext;
        set
        {
            if (SetProperty(ref _selectedContext, value))
            {
                RaiseContextCommandStates();
            }
        }
    }

    public IReadOnlyList<InputKey> ContextSourceKeyOptions { get; } =
        Enum.GetValues<InputKey>().Where(key => key != InputKey.None && Enum.IsDefined(key)).Distinct().ToList();

    public IReadOnlyList<ContextActivationOption> ContextActivationOptions { get; } = new[]
    {
        new ContextActivationOption("Hold modifiers", MappingContextActivationKind.ModifiersHeld),
        new ContextActivationOption("Toggle on chord", MappingContextActivationKind.Toggle),
        new ContextActivationOption("Application state", MappingContextActivationKind.ApplicationState),
    };

    public ObservableCollection<ContextTargetOption> ContextTargetOptions { get; } = new();

    public InputKey? SelectedContextSourceKey
    {
        get => _selectedContextSourceKey;
        set
        {
            if (SetProperty(ref _selectedContextSourceKey, value))
            {
                AddContextMappingCommand?.RaiseCanExecuteChanged();
            }
        }
    }

    public ContextTargetOption? SelectedContextTargetOption
    {
        get => _selectedContextTargetOption;
        set
        {
            if (SetProperty(ref _selectedContextTargetOption, value))
            {
                AddContextMappingCommand?.RaiseCanExecuteChanged();
            }
        }
    }

    public ObservableCollection<string> EffectiveMappingRows => _effectiveMappingRows;

    public ObservableCollection<string> ContextDiagnostics => _contextDiagnostics;

    /// <summary>
    /// Reusable groups, analogue configurations, profile inheritance and composition file
    /// exchange. Backed by the same host and active profile as the rest of the mapper.
    /// </summary>
    public MappingCompositionViewModel Composition { get; }

    public bool IsContextLayerActive => !_host.ActiveMappingContext.IsBaseContext;

    public string ActiveContextLabel
    {
        get
        {
            var resolution = _host.ActiveMappingContext;
            return resolution.IsBaseContext
                ? "Base"
                : $"{resolution.ActiveContextName} ({string.Join(" + ", resolution.ActiveContextIds)})";
        }
    }

    public string EffectiveMappingSummary => _host.EffectiveMappings.Count switch
    {
        0 => "0 effective mappings",
        1 => "1 effective mapping",
        var count => $"{count} effective mappings",
    };

    public string ContextsSummary => _contexts.Count switch
    {
        0 => "No contexts",
        1 => "1 context",
        var count => $"{count} contexts",
    };

    public bool HasContextDiagnostics => _contextDiagnostics.Count > 0;

    // Commands
    public RelayCommand<InputKey> SelectKeyCommand { get; }
    public RelayCommand<string> SelectControlCommand { get; }
    public RelayCommand<string> SelectMouseControlCommand { get; }
    public RelayCommand DetectInputCommand { get; }
    public RelayCommand CancelCommand { get; }
    public RelayCommand<InputKey> ClearMappingCommand { get; }
    public RelayCommand ClearSelectedMappingCommand { get; }
    public RelayCommand ClearSelectedMappingWithConfirmCommand { get; }
    public RelayCommand ClearAllMappingsCommand { get; }
    public RelayCommand ClearAllMappingsWithConfirmCommand { get; }
    public RelayCommand SaveProfileCommand { get; }
    public RelayCommand StartKeyboardToGamepadCommand { get; }
    public RelayCommand StartGamepadToKeyboardCommand { get; }
    public RelayCommand StartMouseToGamepadCommand { get; }
    public RelayCommand ApplyPresetBindingsCommand { get; }
    public RelayCommand UndoCommand { get; }
    public RelayCommand RedoCommand { get; }
    public RelayCommand CopyBindingsCommand { get; }
    public RelayCommand PasteBindingsCommand { get; }
    public RelayCommand ResetMouseLayoutCommand { get; }
    public RelayCommand<BindingRowViewModel> SelectBindingRowCommand { get; }
    public RelayCommand AddContextCommand { get; }
    public RelayCommand RemoveContextCommand { get; }
    public RelayCommand AddContextMappingCommand { get; }
    public RelayCommand CancelContextCommand { get; }

    // Layout selection
    public void SelectKeyboardLayout(KeyboardLayoutDefinition layout)
    {
        SelectedKeyboardLayout = layout;
        _setStatus($"Keyboard layout: {layout.DisplayName}");
    }

    public void SelectControllerLayout(ControllerLayoutDefinition layout)
    {
        SelectedControllerLayout = layout;
        _setStatus($"Controller layout: {layout.DisplayName}");
    }

    // Key selection (click-to-map source or target)
    public void SelectKey(InputKey key)
    {
        if (!TryGetKeyState(key, out var keyState))
        {
            return;
        }

        if (_editor.Mode == MappingEditorMode.SelectingSource)
        {
            if (_editor.PendingDirection != MappingDirection.KeyboardToGamepad)
            {
                StatusMessage = "Select a controller control as the source.";
                return;
            }

            SelectedControl = null;
            SelectedMouseControl = null;
            SelectedKey = keyState;
            var physicalId = keyState.Definition.ToPhysicalInputId("keyboard");
            var result = _editor.SelectSource(physicalId);
            if (result.IsValid)
            {
                StatusMessage = $"Source: {keyState.Label}. Choose a controller control as target.";
                keyState.IsSelected = true;
            }
            else
            {
                StatusMessage = result.ErrorMessage ?? "Invalid source.";
            }

            return;
        }

        if (_editor.Mode == MappingEditorMode.SelectingTarget && _editor.SelectedSource is { } source)
        {
            if (_editor.PendingDirection != MappingDirection.GamepadToKeyboard)
            {
                StatusMessage = "Choose a controller control as the target.";
                return;
            }

            var before = CaptureSnapshot();
            SelectedControl = null;
            SelectedMouseControl = null;
            SelectedKey = keyState;
            var targetPhysicalId = keyState.Definition.ToPhysicalInputId("keyboard");
            var targetAction = new TargetAction(TargetActionType.KeyboardKey, (uint)key, keyState.Label);
            var result = _editor.SelectTarget(targetPhysicalId, targetAction);
            if (result.IsValid)
            {
                RecordUndo(before);
                FinishMapping($"Mapped: {DescribeSource(source)} → {keyState.Label}");
            }
            else
            {
                StatusMessage = result.ErrorMessage ?? "Failed to create mapping.";
            }

            return;
        }

        // Idle mode - just select for inspection
        SelectedControl = null;
        SelectedMouseControl = null;
        SelectedKey = keyState;
        StatusMessage = $"Selected: {keyState.Label}";
        UpdateMappingHighlights();
    }

    // Control selection (click-to-map source or target)
    public void SelectControl(string controlId)
    {
        if (!_controlsById.TryGetValue(controlId, out var controlState))
        {
            return;
        }

        if (_editor.Mode == MappingEditorMode.SelectingSource)
        {
            if (_editor.PendingDirection != MappingDirection.GamepadToKeyboard)
            {
                StatusMessage = _editor.PendingDirection == MappingDirection.MouseToGamepad
                    ? "Select a mouse control as the source."
                    : "Select a keyboard key as the source.";
                return;
            }

            SelectedKey = null;
            SelectedMouseControl = null;
            SelectedControl = controlState;
            var physicalId = controlState.Definition.ToButtonInputId(
                "controller",
                unchecked((int)ComputeControlCode(controlId)));
            var result = _editor.SelectSource(physicalId);
            if (result.IsValid)
            {
                StatusMessage = $"Source: {controlState.Label}. Choose a keyboard key as target.";
                controlState.IsSelected = true;
            }
            else
            {
                StatusMessage = result.ErrorMessage ?? "Invalid source.";
            }

            return;
        }

        if (_editor.Mode == MappingEditorMode.SelectingTarget && _editor.SelectedSource is { } source)
        {
            if (_editor.PendingDirection == MappingDirection.MouseToGamepad)
            {
                CompleteMouseTarget(source, controlState);
                return;
            }

            if (_editor.PendingDirection != MappingDirection.KeyboardToGamepad)
            {
                StatusMessage = "Choose a keyboard key as the target.";
                return;
            }

            var before = CaptureSnapshot();
            SelectedKey = null;
            SelectedMouseControl = null;
            SelectedControl = controlState;
            var (targetPhysicalId, targetAction) = BuildControllerTarget(controlState.Definition);
            var result = _editor.SelectTarget(targetPhysicalId, targetAction);
            if (result.IsValid)
            {
                RecordUndo(before);
                FinishMapping($"Mapped: {DescribeSource(source)} → {controlState.Label}");
            }
            else
            {
                StatusMessage = result.ErrorMessage ?? "Failed to create mapping.";
            }

            return;
        }

        // Idle mode - just select for inspection
        SelectedKey = null;
        SelectedMouseControl = null;
        SelectedControl = controlState;
        StatusMessage = $"Selected: {controlState.Label}";
        UpdateMappingHighlights();
    }

    private (PhysicalInputId PhysicalId, TargetAction Action) BuildControllerTarget(
        ControllerVisualControlDefinition definition,
        bool forceAxis = false)
    {
        var isStick = definition.ControlType == ControllerControlType.Stick;
        var axisControl = ResolveSelectedAxis(definition);
        var useAxis = (isStick || forceAxis) && axisControl is not null;
        var targetControlId = useAxis
            ? ComputeControlCode(axisControl!.ControlId)
            : ComputeControlCode(definition.ControlId);
        var targetLabel = useAxis ? axisControl!.DisplayLabel : definition.DisplayLabel;
        var targetSemanticId = useAxis ? axisControl!.SemanticId : definition.SemanticId;
        var targetPhysicalId = definition.ToButtonInputId("controller", unchecked((int)targetControlId));
        var actionType = useAxis ? TargetActionType.VirtualGamepadAxis : GetTargetActionType(definition);
        var action = new TargetAction(actionType, targetControlId, targetLabel)
        {
            SemanticId = targetSemanticId,
        };
        return (targetPhysicalId, action);
    }

    private void CompleteMouseTarget(PhysicalInputId source, VisualControlState controlState)
    {
        var before = CaptureSnapshot();
        if (MouseControls.IsMovementSource(source))
        {
            if (controlState.ControlType != ControllerControlType.Stick)
            {
                StatusMessage = "Mouse movement can only be mapped to a controller stick axis.";
                return;
            }

            var xAxis = controlState.Definition.GetAxisControl(false);
            var yAxis = controlState.Definition.GetAxisControl(true);
            if (xAxis is null || yAxis is null
                || !MouseControls.TryGet(MouseControls.MoveX, out var moveXDef)
                || !MouseControls.TryGet(MouseControls.MoveY, out var moveYDef))
            {
                StatusMessage = "Mouse movement can only be mapped to a controller stick axis.";
                return;
            }

            var deviceId = string.IsNullOrWhiteSpace(source.DeviceId) ? MouseControls.DeviceId : source.DeviceId;
            var sourceX = MouseControls.ToPhysicalInputId(moveXDef, deviceId);
            var sourceY = MouseControls.ToPhysicalInputId(moveYDef, deviceId);
            var existingX = _profile.FindBySource(sourceX);
            var existingY = _profile.FindBySource(sourceY);
            _profile.AddOrUpdate(CreateMovementMapping(existingX, sourceX, xAxis));
            _profile.AddOrUpdate(CreateMovementMapping(existingY, sourceY, yAxis));

            var errors = _profile.Validate();
            if (errors.Count > 0)
            {
                RestoreMovement(existingX, sourceX);
                RestoreMovement(existingY, sourceY);
                StatusMessage = string.Join("; ", errors);
                return;
            }

            RecordUndo(before);
            SelectedKey = null;
            SelectedMouseControl = null;
            SelectedControl = null;
            FinishMapping($"Mapped: Movement → {controlState.Label}");
            return;
        }

        SelectedKey = null;
        SelectedControl = controlState;
        var (targetPhysicalId, targetAction) = BuildControllerTarget(controlState.Definition);
        var result = _editor.SelectTarget(targetPhysicalId, targetAction);
        if (result.IsValid)
        {
            RecordUndo(before);
            FinishMapping($"Mapped: {DescribeSource(source)} → {controlState.Label}");
        }
        else
        {
            StatusMessage = result.ErrorMessage ?? "Failed to create mapping.";
        }
    }

    private static InputMapping CreateMovementMapping(
        InputMapping? existing,
        PhysicalInputId source,
        ControllerControl axis)
    {
        return new InputMapping(
            existing?.MappingId ?? Guid.NewGuid().ToString("N"),
            source,
            new TargetAction(
                TargetActionType.VirtualGamepadAxis,
                ComputeControlCode(axis.ControlId),
                axis.DisplayLabel)
            {
                SemanticId = axis.SemanticId,
            },
            MappingDirection.MouseToGamepad,
            enabled: true,
            priority: existing?.Priority ?? 0);
    }

    private void RestoreMovement(InputMapping? existing, PhysicalInputId source)
    {
        if (existing is not null)
        {
            _profile.AddOrUpdate(existing);
        }
        else
        {
            var added = _profile.FindBySource(source);
            if (added is not null)
            {
                _profile.Remove(added.MappingId);
            }
        }
    }

    // Mouse selection (source or inspection)
    public void SelectMouseControl(string controlId)
    {
        if (!_mouseByControlId.TryGetValue(controlId, out var mouseState))
        {
            return;
        }

        if (mouseState.IsHiddenByLayout)
        {
            return;
        }

        if (_editor.Mode == MappingEditorMode.SelectingSource)
        {
            if (_editor.PendingDirection != MappingDirection.MouseToGamepad)
            {
                StatusMessage = "Select a mouse control as the source.";
                return;
            }

            SelectedKey = null;
            SelectedControl = null;
            SelectedMouseControl = mouseState;
            var definition = mouseState.IsPseudoMovement
                ? MouseControls.TryGet(MouseControls.MoveX, out var moveX) ? moveX : null
                : mouseState.Definition;
            if (definition is null)
            {
                StatusMessage = "Invalid mouse control.";
                return;
            }

            var physicalId = MouseControls.ToPhysicalInputId(definition, SelectedMouseDeviceId);
            var result = _editor.SelectSource(physicalId);
            if (result.IsValid)
            {
                StatusMessage = $"Source: {mouseState.Label}. Choose a controller control as target.";
                mouseState.IsSelected = true;
            }
            else
            {
                StatusMessage = result.ErrorMessage ?? "Invalid source.";
            }

            return;
        }

        if (_editor.Mode == MappingEditorMode.SelectingTarget)
        {
            StatusMessage = "Choose a controller control as the target.";
            return;
        }

        SelectedKey = null;
        SelectedControl = null;
        SelectedMouseControl = mouseState;
        StatusMessage = $"Selected: {mouseState.Label}";
        UpdateMappingHighlights();
    }

    /// <summary>Clears the current inspection selection when no mapping operation is in progress.</summary>
    public void ClearSelection()
    {
        if (_editor.Mode != MappingEditorMode.Idle
            || (_selectedKey is null && _selectedControl is null && _selectedMouseControl is null))
        {
            return;
        }

        SelectedKey = null;
        SelectedControl = null;
        SelectedMouseControl = null;
        StatusMessage = "Selection cleared.";
        UpdateMappingHighlights();
    }

    public void StartMapping(MappingDirection direction)
    {
        _editor.StartSelectingSource(direction);
        SelectedKey = null;
        SelectedControl = null;
        SelectedMouseControl = null;
        StatusMessage = direction switch
        {
            MappingDirection.KeyboardToGamepad => "Select a keyboard key as source.",
            MappingDirection.MouseToGamepad => "Select a mouse control as source.",
            _ => "Select a controller control as source.",
        };
        OnPropertyChanged(nameof(EditorMode));
    }

    private void StartDetect()
    {
        _isDetecting = true;
        _editor.StartDetecting(null);
        _detectPrompt = "Press any physical key or controller button to detect it.";
        StatusMessage = "Detect mode: waiting for physical input...";
        OnPropertyChanged(nameof(IsCapturing));
    }

    private static TargetActionType GetTargetActionType(ControllerVisualControlDefinition definition) =>
        definition.ControlType switch
        {
            ControllerControlType.DpadDirection => TargetActionType.VirtualGamepadDpad,
            ControllerControlType.Trigger => TargetActionType.VirtualGamepadTrigger,
            ControllerControlType.Stick => TargetActionType.VirtualGamepadAxis,
            _ => TargetActionType.VirtualGamepadButton,
        };

    private ControllerControl? ResolveSelectedAxis(ControllerVisualControlDefinition definition) =>
        definition.GetAxisControl(_selectedStickAxis == StickAxisTarget.Y);

    private string GetSelectedAxisLabel(ControllerVisualControlDefinition definition)
    {
        var axis = ResolveSelectedAxis(definition);
        return axis?.SemanticId switch
        {
            "Pad.LeftStickX" or "Pad.RightStickX" => "X axis",
            "Pad.LeftStickY" or "Pad.RightStickY" => "Y axis",
            _ => "X axis",
        };
    }

    private void FinishMapping(string message)
    {
        _editor.Cancel();
        _isDetecting = false;
        SelectedKey = null;
        SelectedControl = null;
        SelectedMouseControl = null;
        RefreshAfterProfileMutation(rebuildLayoutRows: false);
        OnPropertyChanged(nameof(IsCapturing));
        OnPropertyChanged(nameof(EditorMode));
        StatusMessage = message;
    }

    private void NotifyMappingsChanged()
    {
        RefreshAfterProfileMutation(rebuildLayoutRows: false);
    }

    private void CancelMapping()
    {
        FinishMapping("Mapping cancelled.");
        _detectPrompt = "Select a control to begin mapping.";
    }

    private void ClearKeyMapping(InputKey key)
    {
        if (!TryGetKeyState(key, out var keyState))
        {
            return;
        }

        var before = CaptureSnapshot();
        var physicalId = keyState.Definition.ToPhysicalInputId("keyboard");
        if (_editor.ClearMapping(physicalId))
        {
            RecordUndo(before);
            RefreshAfterProfileMutation(rebuildLayoutRows: false);
            StatusMessage = $"Cleared mapping for {keyState.Label}";
        }
    }

    private void ClearSelectedMappingWithConfirm()
    {
        var label = _selectedKey?.Label ?? _selectedMouseControl?.Label ?? _selectedControl?.Label;
        if (label is null)
        {
            return;
        }

        if (!_confirmDiscard($"Clear mapping for {label}?"))
        {
            return;
        }

        ClearSelectedMapping();
    }

    private void ClearSelectedMapping()
    {
        InputMapping? toRemove = null;
        List<InputMapping>? toRemoveMany = null;
        string? label = null;

        if (_selectedKey is { } keyState)
        {
            var physicalId = keyState.Definition.ToPhysicalInputId("keyboard");
            label = keyState.Label;
            toRemove = _profile.Mappings.FirstOrDefault(mapping =>
                mapping.SourceInputId.Equals(physicalId)
                || (mapping.TargetAction.Type == TargetActionType.KeyboardKey
                    && mapping.TargetAction.ControlId == (uint)keyState.InputKey));
        }
        else if (_selectedMouseControl is { } mouseState)
        {
            label = mouseState.Label;
            if (mouseState.IsPseudoMovement)
            {
                toRemoveMany = _profile.Mappings
                    .Where(mapping => MouseControls.IsMovementSource(mapping.SourceInputId))
                    .ToList();
            }
            else
            {
                var semantic = mouseState.SemanticId;
                toRemove = _profile.Mappings.FirstOrDefault(mapping =>
                    MouseControls.IsMouseDevice(mapping.SourceInputId.DeviceId)
                    && string.Equals(mapping.SourceInputId.SemanticId, semantic, StringComparison.OrdinalIgnoreCase));
            }
        }
        else if (_selectedControl is { } controlState)
        {
            label = controlState.Label;
            var selectedAxis = ResolveSelectedAxis(controlState.Definition);
            var targetCode = selectedAxis is not null
                ? ComputeControlCode(selectedAxis.ControlId)
                : ComputeControlCode(controlState.ControlId);
            var targetSemantic = selectedAxis?.SemanticId ?? controlState.SemanticId;
            var sourceSemantics = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                controlState.SemanticId,
            };
            foreach (var axisSemantic in controlState.Definition.GetOwnedTargetSemanticIds())
            {
                sourceSemantics.Add(axisSemantic);
            }

            toRemove = _profile.Mappings.FirstOrDefault(mapping =>
                (!string.IsNullOrEmpty(mapping.SourceInputId.SemanticId)
                    && sourceSemantics.Contains(mapping.SourceInputId.SemanticId))
                || mapping.TargetAction.ControlId == targetCode
                || string.Equals(mapping.TargetAction.SemanticId, targetSemantic, StringComparison.OrdinalIgnoreCase));
        }

        if (toRemove is null && (toRemoveMany is null || toRemoveMany.Count == 0))
        {
            StatusMessage = "No mapping found for the selection.";
            return;
        }

        var before = CaptureSnapshot();
        if (toRemoveMany is not null)
        {
            foreach (var mapping in toRemoveMany)
            {
                _profile.Remove(mapping.MappingId);
            }
        }
        else
        {
            _profile.Remove(toRemove!.MappingId);
        }

        RecordUndo(before);
        RefreshAfterProfileMutation(rebuildLayoutRows: false);
        StatusMessage = $"Cleared mapping for {label}.";
    }

    private void ClearAllMappingsWithConfirm()
    {
        if (_profile.Mappings.Count == 0)
        {
            return;
        }

        if (!_confirmDiscard($"Clear all {_profile.Mappings.Count} mapping(s) from '{_profile.Name}'?"))
        {
            return;
        }

        ClearAllMappings(recordUndo: true);
    }

    private void ClearAllMappings(bool recordUndo)
    {
        if (_profile.Mappings.Count == 0)
        {
            return;
        }

        var before = recordUndo ? CaptureSnapshot() : null;
        _profile.Clear();
        if (before is not null)
        {
            RecordUndo(before);
        }

        RefreshAfterProfileMutation(rebuildLayoutRows: false);
        StatusMessage = "All mappings cleared.";
    }

    private void ApplyPresetBindings()
    {
        var preset = _circular.Preset ?? _host.SelectedPreset;
        if (preset is null)
        {
            StatusMessage = "No preset selected.";
            return;
        }

        var before = CaptureSnapshot();
        var count = PresetMappingAdapter.ApplyPresetToProfile(preset, _profile);
        var errors = _profile.Validate();
        if (errors.Count > 0)
        {
            RestoreSnapshot(before);
            StatusMessage = $"Applying preset failed: {string.Join("; ", errors)}";
            return;
        }

        RecordUndo(before);
        RefreshAfterProfileMutation(rebuildLayoutRows: false);
        StatusMessage = $"Applied {count} binding(s) from preset '{preset.Name}'.";
    }

    private void SaveProfile()
    {
        var errors = _profile.Validate();
        if (errors.Count > 0)
        {
            StatusMessage = $"Save failed: {string.Join("; ", errors)}";
            return;
        }

        try
        {
            _profile.KeyboardLayoutId = SelectedKeyboardLayout.LayoutId;
            _profile.ControllerVisualLayoutId = SelectedControllerLayout.LayoutId;
            _host.SaveMappingProfile(_profile);
            var presetSynced = false;
            var selectedPreset = _host.SelectedPreset;
            if (selectedPreset is not null)
            {
                PresetMappingAdapter.ApplyProfileToPreset(_profile, selectedPreset);
                _host.SavePresets();
                presetSynced = true;
            }

            _savedSignature = ComputeProfileSignature();
            _discardState = CaptureDiscardState();
            RefreshTargetOptions();
            RefreshAfterProfileMutation(rebuildLayoutRows: false);
            Composition.RefreshFromHost(rebuildLibraries: false);
            StatusMessage = $"Profile '{_profile.Name}' saved.";
            _setStatus($"Mapping profile '{_profile.Name}' saved.");
            if (presetSynced)
            {
                PresetsChanged?.Invoke(this, EventArgs.Empty);
            }
        }
        catch (Exception exception)
        {
            StatusMessage = $"Save failed: {exception.Message}";
            _setStatus($"Saving mapping profile failed: {exception.Message}", true);
        }
    }

    // Targets and host synchronisation
    public void RefreshTargetOptions()
    {
        var slots = _host.EmulationManager.Slots
            .Select(slot => new SlotTargetOption(slot.SlotNumber))
            .ToList();
        if (SlotOptions.Count != slots.Count
            || slots.Where((slot, index) => SlotOptions[index].SlotNumber != slot.SlotNumber).Any())
        {
            SlotOptions.Clear();
            foreach (var slot in slots)
            {
                SlotOptions.Add(slot);
            }
        }

        var currentSlot = _host.SelectedSlot;
        var slotOption = SlotOptions.FirstOrDefault(option => option.SlotNumber == currentSlot);
        if (!ReferenceEquals(_selectedSlotOption, slotOption))
        {
            _selectedSlotOption = slotOption;
            OnPropertyChanged(nameof(SelectedSlotOption));
        }

        var profiles = _host.MappingProfiles.ToList();
        if (!profiles.Any(candidate => ReferenceEquals(candidate, _profile)))
        {
            profiles.Add(_profile);
        }

        var profileOptions = profiles
            .Select(profile => new MappingProfileOption(profile.ProfileId, profile.Name))
            .ToList();
        if (MappingProfileOptions.Count != profileOptions.Count
            || profileOptions.Where((option, index) =>
                !string.Equals(MappingProfileOptions[index].ProfileId, option.ProfileId, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(MappingProfileOptions[index].Name, option.Name, StringComparison.Ordinal)).Any())
        {
            MappingProfileOptions.Clear();
            foreach (var option in profileOptions)
            {
                MappingProfileOptions.Add(option);
            }
        }

        var profileOption = MappingProfileOptions.FirstOrDefault(option =>
            string.Equals(option.ProfileId, _profile.ProfileId, StringComparison.OrdinalIgnoreCase));
        if (!ReferenceEquals(_selectedMappingProfileOption, profileOption))
        {
            _selectedMappingProfileOption = profileOption;
            OnPropertyChanged(nameof(SelectedMappingProfileOption));
        }

        OnPropertyChanged(nameof(SelectedSlotDisplay));
        OnPropertyChanged(nameof(SelectedPresetName));
        OnPropertyChanged(nameof(TargetSummary));
    }

    public void RefreshTargetsFromHost()
    {
        if (_disposed || _isSwitchingTarget)
        {
            return;
        }

        AdoptHostActiveProfileIfNeeded();
        RefreshTargetOptions();
    }

    private void AdoptHostActiveProfileIfNeeded()
    {
        var active = _host.ActiveMappingProfile;
        if (ReferenceEquals(active, _profile))
        {
            return;
        }

        var registered = _host.MappingProfiles.Any(candidate => ReferenceEquals(candidate, active));
        if (!registered)
        {
            return;
        }

        if (HasUnsavedChanges)
        {
            if (!_confirmDiscard($"Discard unsaved changes to mapping profile '{_profile.Name}' before switching to '{active.Name}'?"))
            {
                RefreshTargetOptions();
                return;
            }

            DiscardUnsavedEdits();
        }

        AdoptProfile(active);
    }

    private sealed record ProfileDiscardState(
        IReadOnlyList<InputMapping> Mappings,
        IReadOnlyList<MappingContext> Contexts,
        MouseLayoutProfile MouseLayout,
        string KeyboardLayoutId,
        string ControllerVisualLayoutId,
        string? ParentProfileId,
        IReadOnlyList<string> MappingGroupIds,
        string? AnalogConfigId);

    private ProfileDiscardState CaptureDiscardState() => new(
        _profile.Mappings,
        _profile.Contexts.Select(CloneContext).ToList(),
        _profile.MouseLayout.Clone(),
        _profile.KeyboardLayoutId,
        _profile.ControllerVisualLayoutId,
        _profile.ParentProfileId,
        _profile.MappingGroupIds.ToList(),
        _profile.AnalogConfigId);

    /// <summary>
    /// Restores the profile object to its last saved contents after the user confirmed a
    /// discard. The mapper edits the host's active profile instance in place, so without
    /// this rollback the discarded edits would survive in memory on the old target.
    /// </summary>
    private void DiscardUnsavedEdits()
    {
        if (_discardState is not { } saved)
        {
            return;
        }

        foreach (var existing in _profile.Mappings)
        {
            _profile.Remove(existing.MappingId);
        }

        foreach (var mapping in saved.Mappings)
        {
            _profile.AddOrUpdate(mapping);
        }

        _profile.Contexts.Clear();
        _profile.Contexts.AddRange(saved.Contexts.Select(CloneContext));

        _profile.MouseLayout = saved.MouseLayout.Clone();
        _profile.KeyboardLayoutId = saved.KeyboardLayoutId;
        _profile.ControllerVisualLayoutId = saved.ControllerVisualLayoutId;
        _profile.ParentProfileId = saved.ParentProfileId;
        _profile.MappingGroupIds = saved.MappingGroupIds.ToList();
        _profile.AnalogConfigId = saved.AnalogConfigId;
        ResetProfileState();
    }

    private void AdoptProfile(MappingProfile profile)
    {
        if (ReferenceEquals(profile, _profile))
        {
            return;
        }

        _profile = profile;
        ResetProfileState();
    }

    /// <summary>
    /// Rebuilds the mapper from the current host mapping profile after another view (the
    /// Presets tab's copy-to-profile action) rewrote the same profile object in place.
    /// </summary>
    public void RefreshAfterExternalProfileUpdate()
    {
        if (_disposed || _isSwitchingTarget)
        {
            return;
        }

        if (!ReferenceEquals(_profile, _host.ActiveMappingProfile))
        {
            return;
        }

        ResetProfileState();
    }

    private void ResetProfileState()
    {
        _editor.Cancel();
        _isDetecting = false;
        _editor = new MappingEditorState(_profile, _layoutRegistry);
        _selectedKey = null;
        _selectedControl = null;
        _selectedMouseControl = null;
        _undoStack.Clear();
        _redoStack.Clear();
        _selectedKeyboardLayout = _layoutRegistry.GetKeyboardLayout(_profile.KeyboardLayoutId)
            ?? _layoutRegistry.GetKeyboardLayout(AnsiKeyboardLayout.LayoutId)!;
        _selectedControllerLayout = _layoutRegistry.GetControllerLayout(_profile.ControllerVisualLayoutId)
            ?? _layoutRegistry.GetControllerLayout(XboxControllerLayout.LayoutId)!;
        RebuildKeyboardKeys();
        RebuildControllerControls();
        ApplyHiddenMouseStatesFromProfile();
        RebuildVisibleMouseControls();
        BuildMouseLayoutRows();
        _savedSignature = ComputeProfileSignature();
        _discardState = CaptureDiscardState();
        RefreshTargetOptions();
        RefreshAfterProfileMutation(rebuildLayoutRows: false);
        RebuildContexts();
        RefreshHostContextState();
        Composition.RefreshFromHost();
        OnPropertyChanged(nameof(SelectedKeyboardLayout));
        OnPropertyChanged(nameof(SelectedControllerLayout));
        OnPropertyChanged(nameof(CurrentKeyboardModelLabel));
        OnPropertyChanged(nameof(Mappings));
        OnPropertyChanged(nameof(MappingSummary));
        OnPropertyChanged(nameof(HasUnsavedChanges));
        OnPropertyChanged(nameof(EditorMode));
        OnPropertyChanged(nameof(IsCapturing));
        OnPropertyChanged(nameof(SelectionSummary));
        OnPropertyChanged(nameof(MouseLayout));
        MouseLayoutRevision++;
    }

    private void OnHostPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        if (e.PropertyName is nameof(BreadHost.ActiveMappingContext)
            or nameof(BreadHost.EffectiveMappings)
            or nameof(BreadHost.ActiveMappingContextId))
        {
            RunOnUiThread(() =>
            {
                if (!_disposed)
                {
                    RefreshHostContextState();
                }
            });
            return;
        }

        if (e.PropertyName is nameof(BreadHost.MappingGroups)
            or nameof(BreadHost.AnalogConfigs)
            or nameof(BreadHost.ActiveMappingComposition))
        {
            RunOnUiThread(() =>
            {
                if (!_disposed)
                {
                    Composition.RefreshFromHost(rebuildLibraries:
                        e.PropertyName is nameof(BreadHost.MappingGroups) or nameof(BreadHost.AnalogConfigs));
                }
            });
            return;
        }

        if (e.PropertyName is not (nameof(BreadHost.SelectedSlot)
            or nameof(BreadHost.ActiveMappingProfile)
            or nameof(BreadHost.SelectedPreset)))
        {
            return;
        }

        RunOnUiThread(() =>
        {
            if (_disposed || _isSwitchingTarget)
            {
                return;
            }

            if (e.PropertyName == nameof(BreadHost.ActiveMappingProfile))
            {
                AdoptHostActiveProfileIfNeeded();
            }

            RefreshTargetOptions();
        });
    }

    // Mouse layout correction
    private void InitializeMouseStates()
    {
        foreach (var definition in MouseControls.All)
        {
            var state = new VisualMouseState(definition);
            _mouseStates.Add(state);
            _mouseByControlId[definition.Id] = state;
        }

        var movement = new VisualMouseState(
            MouseControls.Movement,
            "Mouse movement",
            InputKey.None,
            true,
            true,
            false);
        _mouseStates.Add(movement);
        _mouseByControlId[MouseControls.Movement] = movement;
    }

    private void InitializePartFileOptions()
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var directory = ModelPaths.GetModelDirectory(ModelPaths.Mouse);
            var infoPath = Path.Combine(directory, "info.json");
            if (File.Exists(infoPath))
            {
                foreach (var part in ModelInfo.Load(infoPath).Parts)
                {
                    if (part.Visible && !string.IsNullOrWhiteSpace(part.FileName))
                    {
                        names.Add(part.FileName);
                    }
                }
            }
        }
        catch
        {
            // Fall back to the catalog defaults below if the bundled manifest is unavailable.
        }

        foreach (var definition in MouseControls.All)
        {
            if (!string.IsNullOrWhiteSpace(definition.DefaultPartFileName))
            {
                names.Add(definition.DefaultPartFileName);
            }
        }

        _partFileOptions.AddRange(names.OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .Select(name => new ModelPartOption(name)));
    }

    private void BuildMouseLayoutRows()
    {
        _mouseLayoutRows.Clear();
        foreach (var definition in MouseControls.All)
        {
            _mouseLayoutRows.Add(new MouseLayoutRowViewModel(this, definition, _partFileOptions));
        }
    }

    internal string GetEffectivePartFileName(MouseControlDefinition definition)
    {
        if (_profile.MouseLayout.PartOverrides.TryGetValue(definition.Id, out var overrideName)
            && !string.IsNullOrWhiteSpace(overrideName))
        {
            return overrideName;
        }

        return definition.DefaultPartFileName;
    }

    internal void UpdateMouseLayoutPart(string controlId, string? fileName)
    {
        if (!MouseControls.TryGet(controlId, out var definition))
        {
            return;
        }

        var normalized = fileName ?? string.Empty;
        var isDefault = string.IsNullOrEmpty(normalized)
            || string.Equals(normalized, definition.DefaultPartFileName, StringComparison.OrdinalIgnoreCase);
        var hasOverride = _profile.MouseLayout.PartOverrides.TryGetValue(controlId, out var current);
        if (isDefault && !hasOverride)
        {
            return;
        }

        if (!isDefault && hasOverride && string.Equals(current, normalized, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var before = CaptureSnapshot();
        if (isDefault)
        {
            _profile.MouseLayout.PartOverrides.Remove(controlId);
        }
        else
        {
            _profile.MouseLayout.PartOverrides[controlId] = normalized;
        }

        RecordUndo(before);
        OnMouseLayoutMutated();
    }

    internal void UpdateMouseHidden(string controlId, bool hidden)
    {
        if (!MouseControls.TryGet(controlId, out _))
        {
            return;
        }

        var contains = _profile.MouseLayout.HiddenControls.Contains(controlId);
        if (contains == hidden)
        {
            return;
        }

        var before = CaptureSnapshot();
        if (hidden)
        {
            _profile.MouseLayout.HiddenControls.Add(controlId);
        }
        else
        {
            _profile.MouseLayout.HiddenControls.Remove(controlId);
        }

        RecordUndo(before);
        if (hidden && _selectedMouseControl is not null
            && string.Equals(_selectedMouseControl.ControlId, controlId, StringComparison.OrdinalIgnoreCase))
        {
            SelectedMouseControl = null;
        }

        OnMouseLayoutMutated();
    }

    private void ApplyHiddenMouseStatesFromProfile()
    {
        foreach (var state in _mouseStates)
        {
            state.SetHiddenByLayout(_profile.MouseLayout.HiddenControls.Contains(state.ControlId));
        }
    }

    private void OnMouseLayoutMutated()
    {
        ApplyHiddenMouseStatesFromProfile();
        RebuildVisibleMouseControls();
        foreach (var row in _mouseLayoutRows)
        {
            row.Refresh();
        }

        MouseLayoutRevision++;
        OnPropertyChanged(nameof(MouseLayout));
        RefreshAfterProfileMutation(rebuildLayoutRows: false);
    }

    private void ResetMouseLayout()
    {
        if (_profile.MouseLayout.PartOverrides.Count == 0 && _profile.MouseLayout.HiddenControls.Count == 0)
        {
            StatusMessage = "Mouse layout is already using the bundled model.";
            return;
        }

        var before = CaptureSnapshot();
        _profile.MouseLayout = new MouseLayoutProfile();
        RecordUndo(before);
        foreach (var state in _mouseStates)
        {
            state.SetHiddenByLayout(false);
        }

        BuildMouseLayoutRows();
        RebuildVisibleMouseControls();
        MouseLayoutRevision++;
        OnPropertyChanged(nameof(MouseLayout));
        RefreshAfterProfileMutation(rebuildLayoutRows: false);
        StatusMessage = "Mouse layout reset to the bundled model.";
    }

    // Mouse devices and live movement
    private void FillMouseDevices(bool suppressStatus)
    {
        _suppressDeviceStatus = suppressStatus;
        try
        {
            var previousId = _selectedMouseOption?.DeviceId;
            var options = new List<MouseDeviceOption>
            {
                new(MouseControls.DeviceId, string.Empty, "Any mouse", true),
            };
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { MouseControls.DeviceId };
            foreach (var mouse in _host.InputManager.Mice)
            {
                if (mouse is null || mouse.DeviceID == 0)
                {
                    continue;
                }

                var deviceId = MouseControls.GetStateDeviceId(mouse);
                if (!seen.Add(deviceId))
                {
                    continue;
                }

                var name = string.IsNullOrWhiteSpace(mouse.FriendlyName)
                    ? $"Mouse {mouse.DeviceID}"
                    : mouse.FriendlyName;
                options.Add(new MouseDeviceOption(deviceId, MouseControls.GetDeviceKey(mouse), name, false));
            }

            MouseDeviceOptions.Clear();
            foreach (var option in options)
            {
                MouseDeviceOptions.Add(option);
            }

            var selected = previousId is not null
                ? MouseDeviceOptions.FirstOrDefault(option =>
                    string.Equals(option.DeviceId, previousId, StringComparison.OrdinalIgnoreCase))
                : null;
            selected ??= MouseDeviceOptions.FirstOrDefault(option => !option.IsAny);
            selected ??= MouseDeviceOptions[0];

            _selectedMouseOption = selected;
            _selectedMouseDeviceId = selected.DeviceId;
            OnPropertyChanged(nameof(SelectedMouseOption));
            OnPropertyChanged(nameof(SelectedMouseDeviceId));
            OnPropertyChanged(nameof(SelectedMouseDeviceLabel));
            OnPropertyChanged(nameof(IsAnyMouseSelected));
            ResetMouseLiveStates();
        }
        finally
        {
            _suppressDeviceStatus = false;
        }
    }

    private void ResetMouseLiveStates()
    {
        foreach (var state in _mouseStates)
        {
            state.IsPressed = false;
            state.AnalogValue = 0;
        }
    }

    private void OnInputDeviceChanged(object? sender, InputDeviceChangedEventArgs e)
    {
        if (e.ChangedDevice is not Mouse)
        {
            return;
        }

        RunOnUiThread(() =>
        {
            if (!_disposed)
            {
                FillMouseDevices(suppressStatus: true);
            }
        });
    }

    private void OnMouseMovementObserved(object? sender, MouseMovementObservedEventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        RunOnUiThread(() =>
        {
            if (_disposed)
            {
                return;
            }

            var matchesDevice = _selectedMouseOption is null
                || _selectedMouseOption.IsAny
                || string.Equals(_selectedMouseOption.DeviceKey, e.DeviceKey, StringComparison.OrdinalIgnoreCase);
            if (!matchesDevice)
            {
                return;
            }

            if (_isDetecting && (e.DeltaX != 0 || e.DeltaY != 0))
            {
                CompleteDetectMovement();
                return;
            }

            if (e.DeltaX == 0 && e.DeltaY == 0)
            {
                return;
            }

            LastMouseDeltaX = e.DeltaX;
            LastMouseDeltaY = e.DeltaY;
            MouseVectorX = Math.Clamp((e.DeltaX / 40.0) + (MouseVectorX * 0.35), -1.0, 1.0);
            MouseVectorY = Math.Clamp((e.DeltaY / 40.0) + (MouseVectorY * 0.35), -1.0, 1.0);
            IsMouseMoving = true;
            OnPropertyChanged(nameof(MouseDirectionLabel));
            OnPropertyChanged(nameof(MouseVectorReadout));

            if (_mouseByControlId.TryGetValue(MouseControls.Movement, out var movement))
            {
                movement.IsPressed = true;
                movement.AnalogValue = Math.Clamp(Math.Sqrt((MouseVectorX * MouseVectorX) + (MouseVectorY * MouseVectorY)), 0.0, 1.0);
            }

            ScheduleMovementReset();
        });
    }

    private void ScheduleMovementReset()
    {
        _movementCts?.Cancel();
        _movementCts?.Dispose();
        var cts = new CancellationTokenSource();
        _movementCts = cts;
        _ = Task.Delay(320, cts.Token).ContinueWith(task =>
        {
            if (task.IsCanceled || _disposed)
            {
                return;
            }

            RunOnUiThread(() =>
            {
                if (_disposed || !ReferenceEquals(_movementCts, cts))
                {
                    return;
                }

                IsMouseMoving = false;
                LastMouseDeltaX = 0;
                LastMouseDeltaY = 0;
                MouseVectorX = 0;
                MouseVectorY = 0;
                OnPropertyChanged(nameof(MouseDirectionLabel));
                OnPropertyChanged(nameof(MouseVectorReadout));
                if (_mouseByControlId.TryGetValue(MouseControls.Movement, out var movement))
                {
                    movement.IsPressed = false;
                    movement.AnalogValue = 0;
                }
            });
        }, TaskScheduler.Default);
    }

    // Binding list
    public void RebuildBindingRows()
    {
        var previousKey = _selectedBindingRow?.SelectionKey;
        _suppressBindingSelection = true;
        try
        {
            _bindingRows.Clear();
            var term = (BindingSearchText ?? string.Empty).Trim();
            var mappings = _profile.Mappings
                .OrderBy(mapping => SourceLabelForMapping(mapping), StringComparer.OrdinalIgnoreCase)
                .ThenBy(mapping => mapping.MappingId, StringComparer.Ordinal)
                .ToList();

            if (_bindingFilter is BindingFilterMode.All or BindingFilterMode.Assigned)
            {
                foreach (var mapping in mappings)
                {
                    var row = BindingRowViewModel.FromMapping(this, mapping);
                    if (MatchesSearch(row, term))
                    {
                        _bindingRows.Add(row);
                    }
                }
            }

            if (_bindingFilter is BindingFilterMode.All or BindingFilterMode.Unassigned)
            {
                foreach (var keyState in _keyStates)
                {
                    if (mappings.Any(mapping => IsKeySource(mapping, keyState)))
                    {
                        continue;
                    }

                    var row = BindingRowViewModel.FromKey(this, keyState);
                    if (MatchesSearch(row, term))
                    {
                        _bindingRows.Add(row);
                    }
                }

                foreach (var mouseState in _visibleMouseControls)
                {
                    if (mappings.Any(mapping => IsMouseSource(mapping, mouseState)))
                    {
                        continue;
                    }

                    var row = BindingRowViewModel.FromMouse(this, mouseState);
                    if (MatchesSearch(row, term))
                    {
                        _bindingRows.Add(row);
                    }
                }
            }

            _selectedBindingRow = previousKey is null
                ? null
                : _bindingRows.FirstOrDefault(row => string.Equals(row.SelectionKey, previousKey, StringComparison.Ordinal));
            if (_selectedBindingRow is not null)
            {
                _selectedBindingRow.IsSelected = true;
            }

            OnPropertyChanged(nameof(SelectedBindingRow));
            OnPropertyChanged(nameof(BindingRowCountText));
        }
        finally
        {
            _suppressBindingSelection = false;
        }
    }

    private static bool MatchesSearch(BindingRowViewModel row, string term) =>
        string.IsNullOrEmpty(term)
        || row.SourceLabel.Contains(term, StringComparison.OrdinalIgnoreCase)
        || row.TargetLabel.Contains(term, StringComparison.OrdinalIgnoreCase)
        || row.DirectionLabel.Contains(term, StringComparison.OrdinalIgnoreCase)
        || row.Summary.Contains(term, StringComparison.OrdinalIgnoreCase);

    private static bool IsKeySource(InputMapping mapping, VisualKeyState keyState)
    {
        const string prefix = "Key.";
        if (mapping.SourceInputId.SemanticId is { } semantic
            && semantic.StartsWith(prefix, StringComparison.Ordinal))
        {
            return string.Equals(semantic[prefix.Length..], keyState.InputKey.ToString(), StringComparison.Ordinal);
        }

        return mapping.SourceInputId.InputKind == InputKind.Key
            && mapping.SourceInputId.NativeCode == keyState.Definition.ScanCode;
    }

    private static bool IsMouseSource(InputMapping mapping, VisualMouseState mouseState)
    {
        if (!MouseControls.IsMouseDevice(mapping.SourceInputId.DeviceId))
        {
            return false;
        }

        if (mouseState.IsPseudoMovement)
        {
            return MouseControls.IsMovementSource(mapping.SourceInputId);
        }

        return string.Equals(mapping.SourceInputId.SemanticId, mouseState.SemanticId, StringComparison.OrdinalIgnoreCase);
    }

    private void SelectBindingRow(BindingRowViewModel row)
    {
        if (row.Mapping is { } mapping)
        {
            if (mapping.Direction == MappingDirection.GamepadToKeyboard)
            {
                var control = FindControlForSource(mapping.SourceInputId);
                if (control is not null)
                {
                    SelectControl(control.ControlId);
                }

                return;
            }

            if (mapping.Direction == MappingDirection.MouseToGamepad
                || MouseControls.IsMouseDevice(mapping.SourceInputId.DeviceId))
            {
                if (MouseControls.IsMovementSource(mapping.SourceInputId))
                {
                    SelectMouseControl(MouseControls.Movement);
                }
                else if (mapping.SourceInputId.SemanticId is { } semantic
                    && _mouseByControlId.ContainsKey(semantic))
                {
                    SelectMouseControl(semantic);
                }

                return;
            }

            var key = PresetMappingAdapter.ResolveKeyboardKey(mapping.SourceInputId);
            if (key != InputKey.None)
            {
                SelectKey(key);
            }

            return;
        }

        if (row.KeySource is { } keySource)
        {
            SelectKey(keySource);
        }
        else if (row.MouseControlId is { } mouseControlId)
        {
            SelectMouseControl(mouseControlId);
        }
        else if (row.ControllerControlId is { } controllerControlId)
        {
            SelectControl(controllerControlId);
        }
    }

    private void CopyBindings()
    {
        var selected = new List<InputMapping>();
        if (_selectedBindingRow?.Mapping is { } rowMapping)
        {
            selected.Add(rowMapping);
        }
        else if (_selectedKey is { } keyState)
        {
            selected.AddRange(_profile.Mappings.Where(mapping => IsKeySource(mapping, keyState)));
        }
        else if (_selectedMouseControl is { } mouseState)
        {
            selected.AddRange(_profile.Mappings.Where(mapping => IsMouseSource(mapping, mouseState)));
        }
        else if (_selectedControl is { } controlState)
        {
            selected.AddRange(_profile.Mappings.Where(mapping => MappingTouchesControl(mapping, controlState)));
        }

        if (selected.Count == 0)
        {
            StatusMessage = "Nothing to copy for the selection.";
            return;
        }

        _clipboard.Clear();
        foreach (var mapping in selected.DistinctBy(mapping => mapping.MappingId))
        {
            _clipboard.Add(CloneMapping(mapping));
        }

        OnPropertyChanged(nameof(CanPaste));
        PasteBindingsCommand.RaiseCanExecuteChanged();
        StatusMessage = $"Copied {_clipboard.Count} binding(s).";
    }

    private bool MappingTouchesControl(InputMapping mapping, VisualControlState controlState)
    {
        var selectedAxis = ResolveSelectedAxis(controlState.Definition);
        var targetCode = selectedAxis is not null
            ? ComputeControlCode(selectedAxis.ControlId)
            : ComputeControlCode(controlState.ControlId);
        var targetSemantic = selectedAxis?.SemanticId ?? controlState.SemanticId;
        var sourceSemantics = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { controlState.SemanticId };
        foreach (var axisSemantic in controlState.Definition.GetOwnedTargetSemanticIds())
        {
            sourceSemantics.Add(axisSemantic);
        }

        return (!string.IsNullOrEmpty(mapping.SourceInputId.SemanticId)
                && sourceSemantics.Contains(mapping.SourceInputId.SemanticId))
            || mapping.TargetAction.ControlId == targetCode
            || string.Equals(mapping.TargetAction.SemanticId, targetSemantic, StringComparison.OrdinalIgnoreCase);
    }

    private void PasteBindings()
    {
        if (_clipboard.Count == 0)
        {
            StatusMessage = "Nothing to copy for the selection.";
            return;
        }

        var before = CaptureSnapshot();
        var added = new List<InputMapping>();
        try
        {
            foreach (var clip in _clipboard)
            {
                var existing = _profile.FindBySource(clip.SourceInputId);
                var mapping = new InputMapping(
                    existing?.MappingId ?? Guid.NewGuid().ToString("N"),
                    clip.SourceInputId,
                    clip.TargetAction,
                    clip.Direction,
                    clip.Enabled,
                    clip.Priority);
                if (existing is not null)
                {
                    _profile.AddOrUpdate(mapping);
                }
                else
                {
                    _profile.AddOrUpdate(mapping);
                    added.Add(mapping);
                }
            }

            var errors = _profile.Validate();
            if (errors.Count > 0)
            {
                foreach (var mapping in added)
                {
                    _profile.Remove(mapping.MappingId);
                }

                StatusMessage = $"Paste failed: {string.Join("; ", errors)}";
                return;
            }

            RecordUndo(before);
            RefreshAfterProfileMutation(rebuildLayoutRows: false);
            StatusMessage = $"Pasted {_clipboard.Count} binding(s).";
        }
        catch (Exception exception)
        {
            foreach (var mapping in added)
            {
                _profile.Remove(mapping.MappingId);
            }

            StatusMessage = $"Paste failed: {exception.Message}";
        }
    }

    // Undo / redo
    private ProfileSnapshot CaptureSnapshot() => new(
        _profile.KeyboardLayoutId,
        _profile.ControllerVisualLayoutId,
        _profile.MouseLayout.Clone(),
        _profile.Mappings.Select(CloneMapping).ToList(),
        _profile.Contexts.Select(CloneContext).ToList(),
        _profile.ParentProfileId,
        _profile.MappingGroupIds.ToList(),
        _profile.AnalogConfigId);

    private static InputMapping CloneMapping(InputMapping mapping) => new(
        mapping.MappingId,
        mapping.SourceInputId,
        mapping.TargetAction,
        mapping.Direction,
        mapping.Enabled,
        mapping.Priority);

    private void RecordUndo(ProfileSnapshot before)
    {
        _undoStack.Push(before);
        while (_undoStack.Count > MaxUndoDepth)
        {
            var keep = _undoStack.Reverse().Take(MaxUndoDepth).Reverse().ToList();
            _undoStack.Clear();
            foreach (var snapshot in keep)
            {
                _undoStack.Push(snapshot);
            }
        }

        _redoStack.Clear();
        RaiseHistoryProperties();
    }

    private void Undo()
    {
        if (_undoStack.Count == 0)
        {
            return;
        }

        var current = CaptureSnapshot();
        var target = _undoStack.Pop();
        _redoStack.Push(current);
        RestoreSnapshot(target);
        RaiseHistoryProperties();
        StatusMessage = "Undo.";
    }

    private void Redo()
    {
        if (_redoStack.Count == 0)
        {
            return;
        }

        var current = CaptureSnapshot();
        var target = _redoStack.Pop();
        _undoStack.Push(current);
        RestoreSnapshot(target);
        RaiseHistoryProperties();
        StatusMessage = "Redo.";
    }

    private void RestoreSnapshot(ProfileSnapshot snapshot)
    {
        _editor.Cancel();
        _isDetecting = false;
        _selectedKey = null;
        _selectedControl = null;
        _selectedMouseControl = null;
        _profile.KeyboardLayoutId = snapshot.KeyboardLayoutId;
        _profile.ControllerVisualLayoutId = snapshot.ControllerVisualLayoutId;
        _profile.MouseLayout = snapshot.MouseLayout.Clone();
        _profile.Clear();
        foreach (var mapping in snapshot.Mappings)
        {
            _profile.AddOrUpdate(CloneMapping(mapping));
        }

        _profile.Contexts.Clear();
        _profile.Contexts.AddRange(snapshot.Contexts.Select(CloneContext));
        _profile.ParentProfileId = snapshot.ParentProfileId;
        _profile.MappingGroupIds = snapshot.MappingGroupIds.ToList();
        _profile.AnalogConfigId = snapshot.AnalogConfigId;

        _selectedKeyboardLayout = _layoutRegistry.GetKeyboardLayout(snapshot.KeyboardLayoutId)
            ?? _layoutRegistry.GetKeyboardLayout(AnsiKeyboardLayout.LayoutId)!;
        _selectedControllerLayout = _layoutRegistry.GetControllerLayout(snapshot.ControllerVisualLayoutId)
            ?? _layoutRegistry.GetControllerLayout(XboxControllerLayout.LayoutId)!;
        foreach (var state in _mouseStates)
        {
            state.SetHiddenByLayout(_profile.MouseLayout.HiddenControls.Contains(state.ControlId));
        }

        RebuildKeyboardKeys();
        RebuildControllerControls();
        RebuildVisibleMouseControls();
        BuildMouseLayoutRows();
        MouseLayoutRevision++;
        RefreshAfterProfileMutation(rebuildLayoutRows: false);
        RebuildContexts();
        RefreshHostContextState();
        Composition.RefreshFromHost();
        OnPropertyChanged(nameof(SelectedKeyboardLayout));
        OnPropertyChanged(nameof(SelectedControllerLayout));
        OnPropertyChanged(nameof(CurrentKeyboardModelLabel));
        OnPropertyChanged(nameof(MouseLayout));
        OnPropertyChanged(nameof(EditorMode));
        OnPropertyChanged(nameof(IsCapturing));
        OnPropertyChanged(nameof(SelectionSummary));
    }

    private void RaiseHistoryProperties()
    {
        OnPropertyChanged(nameof(CanUndo));
        OnPropertyChanged(nameof(CanRedo));
        UndoCommand?.RaiseCanExecuteChanged();
        RedoCommand?.RaiseCanExecuteChanged();
    }

    private string ComputeProfileSignature()
    {
        var mappings = _profile.Mappings
            .Select(mapping => string.Join(
                "|",
                mapping.MappingId,
                mapping.SourceInputId.DeviceId,
                mapping.SourceInputId.InputKind,
                mapping.SourceInputId.NativeCode,
                mapping.SourceInputId.SemanticId ?? string.Empty,
                mapping.TargetAction.Type,
                mapping.TargetAction.ControlId,
                mapping.TargetAction.Label ?? string.Empty,
                mapping.TargetAction.SemanticId ?? string.Empty,
                mapping.TargetAction.AxisInversion,
                mapping.Direction,
                mapping.Enabled,
                mapping.Priority))
            .OrderBy(text => text, StringComparer.Ordinal);
        var overrides = _profile.MouseLayout.PartOverrides
            .Select(pair => $"o:{pair.Key.ToLowerInvariant()}={pair.Value}")
            .OrderBy(text => text, StringComparer.Ordinal);
        var hidden = _profile.MouseLayout.HiddenControls
            .Select(id => $"h:{id.ToLowerInvariant()}")
            .OrderBy(text => text, StringComparer.Ordinal);
        var contexts = _profile.Contexts.Select(context => string.Join(
            "|",
            "ctx",
            context.Id,
            context.Name,
            context.Priority,
            context.Enabled,
            context.Activation,
            context.RequiredStates,
            string.Join(",", context.Modifiers),
            string.Join(";", context.Mappings.Select(mapping => string.Join(
                "|",
                mapping.MappingId,
                mapping.SourceInputId.DeviceId,
                mapping.SourceInputId.InputKind,
                mapping.SourceInputId.NativeCode,
                mapping.SourceInputId.SemanticId ?? string.Empty,
                mapping.TargetAction.Type,
                mapping.TargetAction.ControlId,
                mapping.TargetAction.Label ?? string.Empty,
                mapping.TargetAction.SemanticId ?? string.Empty,
                mapping.Direction,
                mapping.Enabled,
                mapping.Priority)))));
        var composition = new[]
        {
            $"parent:{_profile.ParentProfileId ?? string.Empty}",
            $"groups:{string.Join(",", _profile.MappingGroupIds)}",
            $"analog-config:{_profile.AnalogConfigId ?? string.Empty}",
        };
        return string.Join("\n", new[]
        {
            $"layout:{_profile.KeyboardLayoutId}",
            $"controller:{_profile.ControllerVisualLayoutId}",
        }.Concat(overrides).Concat(hidden).Concat(mappings).Concat(contexts).Concat(composition));
    }

    private void MarkProfileChanged()
    {
        OnPropertyChanged(nameof(HasUnsavedChanges));
        OnPropertyChanged(nameof(MappingSummary));
    }

    // Mapping contexts
    private void RebuildContexts()
    {
        var selectedId = _selectedContext?.Id;
        _contexts.Clear();
        foreach (var context in _profile.Contexts)
        {
            _contexts.Add(new MappingContextRowViewModel(this, context));
        }

        _selectedContext = selectedId is null
            ? _contexts.FirstOrDefault()
            : _contexts.FirstOrDefault(row => string.Equals(row.Id, selectedId, StringComparison.OrdinalIgnoreCase)) ?? _contexts.FirstOrDefault();
        OnPropertyChanged(nameof(SelectedContext));
        OnPropertyChanged(nameof(ContextsSummary));
        RaiseContextCommandStates();
    }

    private void RebuildContextTargetOptions()
    {
        var previousLabel = _selectedContextTargetOption?.Label;
        ContextTargetOptions.Clear();
        foreach (var state in _controlsById.Values)
        {
            var definition = state.Definition;
            if (definition.ControlType == ControllerControlType.Stick)
            {
                foreach (var axis in new[] { definition.GetAxisControl(false), definition.GetAxisControl(true) })
                {
                    if (axis is null)
                    {
                        continue;
                    }

                    var code = ComputeControlCode(axis.ControlId);
                    var action = new TargetAction(TargetActionType.VirtualGamepadAxis, code, axis.DisplayLabel)
                    {
                        SemanticId = axis.SemanticId,
                    };
                    ContextTargetOptions.Add(new ContextTargetOption(axis.DisplayLabel, action));
                }

                continue;
            }

            var (_, buttonAction) = BuildControllerTarget(definition);
            ContextTargetOptions.Add(new ContextTargetOption(definition.DisplayLabel, buttonAction));
        }

        _selectedContextTargetOption = ContextTargetOptions.FirstOrDefault(option => option.Label == previousLabel)
            ?? ContextTargetOptions.FirstOrDefault();
        OnPropertyChanged(nameof(SelectedContextTargetOption));
        AddContextMappingCommand?.RaiseCanExecuteChanged();
        if (Composition is not null)
        {
            Composition.RefreshFromHost(rebuildLibraries: false);
        }
    }

    private void OnCompositionProfileEdited(string message)
    {
        RefreshConflicts();
        OnPropertyChanged(nameof(HasUnsavedChanges));
        OnPropertyChanged(nameof(MappingSummary));
        StatusMessage = message;
    }

    private void OnCompositionProfileSaved()
    {
        _profile = _host.ActiveMappingProfile;
        ResetProfileState();
        _savedSignature = ComputeProfileSignature();
        _discardState = CaptureDiscardState();
    }

    private void AddContext()
    {
        var before = CaptureSnapshot();
        var existingIds = new HashSet<string>(_profile.Contexts.Select(context => context.Id), StringComparer.OrdinalIgnoreCase);
        var index = 1;
        string id;
        do
        {
            id = $"context-{index++}";
        }
        while (existingIds.Contains(id));

        var context = new MappingContext
        {
            Id = id,
            Name = $"Context {_profile.Contexts.Count + 1}",
            Priority = 10,
            Activation = MappingContextActivationKind.ModifiersHeld,
            Modifiers = { InputKey.LeftAlt },
        };
        _profile.Contexts.Add(context);
        RecordUndo(before);
        RebuildContexts();
        SelectedContext = _contexts.FirstOrDefault(row => ReferenceEquals(row.Context, context));
        NotifyContextEdited();
        StatusMessage = $"Added mapping context '{context.Name}'.";
    }

    private void RemoveSelectedContext()
    {
        if (_selectedContext is null)
        {
            return;
        }

        var before = CaptureSnapshot();
        var context = _selectedContext.Context;
        _profile.Contexts.Remove(context);
        RecordUndo(before);
        RebuildContexts();
        NotifyContextEdited();
        StatusMessage = $"Removed mapping context '{context.Name}'.";
    }

    private bool CanAddContextMapping() =>
        _selectedContext is not null && _selectedContextSourceKey is not null && _selectedContextTargetOption is not null;

    private void AddContextMapping()
    {
        if (_selectedContext is null || _selectedContextSourceKey is not { } key || _selectedContextTargetOption is null)
        {
            return;
        }

        var context = _selectedContext.Context;
        var source = new PhysicalInputId("keyboard", InputKind.Key, (int)key, $"Key.{key}");
        var existingIndex = context.Mappings.FindIndex(mapping => mapping.SourceInputId.Equals(source));
        var mappingId = existingIndex >= 0 ? context.Mappings[existingIndex].MappingId : Guid.NewGuid().ToString("N");
        var mapping = new InputMapping(
            mappingId,
            source,
            _selectedContextTargetOption.Action,
            MappingDirection.KeyboardToGamepad,
            enabled: true,
            priority: context.Priority);

        var before = CaptureSnapshot();
        if (existingIndex >= 0)
        {
            context.Mappings[existingIndex] = mapping;
        }
        else
        {
            context.Mappings.Add(mapping);
        }

        RecordUndo(before);
        _selectedContext.RefreshMappings();
        NotifyContextEdited();
        StatusMessage = $"Context '{_selectedContext.DisplayName}': mapped {key} -> {_selectedContextTargetOption.Label}.";
    }

    internal void RemoveContextMapping(MappingContext context, InputMapping mapping)
    {
        var before = CaptureSnapshot();
        if (!context.Mappings.Remove(mapping))
        {
            return;
        }

        RecordUndo(before);
        _contexts.FirstOrDefault(row => ReferenceEquals(row.Context, context))?.RefreshMappings();
        NotifyContextEdited();
    }

    /// <summary>Called by context rows after any field or mapping edit.</summary>
    internal void NotifyContextEdited()
    {
        RefreshConflicts();
        OnPropertyChanged(nameof(HasUnsavedChanges));
        OnPropertyChanged(nameof(MappingSummary));
        OnPropertyChanged(nameof(ContextsSummary));
        RaiseContextCommandStates();
    }

    private void CancelActiveContext()
    {
        _host.CancelMappingContext();
        RefreshHostContextState();
        StatusMessage = "Mapping context cancelled; base mappings restored.";
    }

    private void RaiseContextCommandStates()
    {
        RemoveContextCommand?.RaiseCanExecuteChanged();
        AddContextMappingCommand?.RaiseCanExecuteChanged();
        OnPropertyChanged(nameof(ContextsSummary));
    }

    private void RefreshHostContextState()
    {
        var resolution = _host.ActiveMappingContext;
        _effectiveMappingRows.Clear();
        foreach (var mapping in resolution.EffectiveMappings)
        {
            _effectiveMappingRows.Add($"{SourceLabelForMapping(mapping)} -> {TargetLabelForMapping(mapping)}");
        }

        _contextDiagnostics.Clear();
        foreach (var diagnostic in resolution.Diagnostics)
        {
            _contextDiagnostics.Add(diagnostic);
        }

        OnPropertyChanged(nameof(ActiveContextLabel));
        OnPropertyChanged(nameof(IsContextLayerActive));
        OnPropertyChanged(nameof(EffectiveMappingSummary));
        OnPropertyChanged(nameof(HasContextDiagnostics));
        CancelContextCommand?.RaiseCanExecuteChanged();
    }

    private static MappingContext CloneContext(MappingContext context) => new()
    {
        Id = context.Id,
        Name = context.Name,
        Priority = context.Priority,
        Enabled = context.Enabled,
        Activation = context.Activation,
        Modifiers = context.Modifiers.ToList(),
        RequiredStates = context.RequiredStates,
        Mappings = context.Mappings.Select(CloneMapping).ToList(),
    };

    private void RefreshAfterProfileMutation(bool rebuildLayoutRows)
    {
        if (rebuildLayoutRows)
        {
            BuildMouseLayoutRows();
        }

        UpdateMappingHighlights();
        RefreshConflicts();
        RebuildBindingRows();
        if (_selectedBindingRow is not null && _selectedBindingRow.Mapping is not null
            && _profile.Find(_selectedBindingRow.Mapping.MappingId) is null)
        {
            SelectedBindingRow = null;
        }

        if (_selectedKey is not null && !_keyStates.Contains(_selectedKey) && !_extraKeyStates.Contains(_selectedKey))
        {
            SelectedKey = null;
        }

        if (_selectedMouseControl is not null && !_mouseByControlId.ContainsKey(_selectedMouseControl.ControlId))
        {
            SelectedMouseControl = null;
        }

        OnPropertyChanged(nameof(Mappings));
        OnPropertyChanged(nameof(MappingSummary));
        OnPropertyChanged(nameof(HasUnsavedChanges));
        OnPropertyChanged(nameof(TargetSummary));
        ClearAllMappingsCommand?.RaiseCanExecuteChanged();
        ClearAllMappingsWithConfirmCommand?.RaiseCanExecuteChanged();
        ClearSelectedMappingCommand?.RaiseCanExecuteChanged();
        ClearSelectedMappingWithConfirmCommand?.RaiseCanExecuteChanged();
        CopyBindingsCommand?.RaiseCanExecuteChanged();
        PasteBindingsCommand?.RaiseCanExecuteChanged();
        UndoCommand?.RaiseCanExecuteChanged();
        RedoCommand?.RaiseCanExecuteChanged();
    }

    private void RefreshConflicts()
    {
        _conflictPreview.Clear();
        foreach (var error in _profile.Validate())
        {
            _conflictPreview.Add($"Error: {error}");
        }

        var sharedTargets = _profile.Mappings
            .Where(mapping => mapping.Enabled && mapping.Direction != MappingDirection.GamepadToKeyboard)
            .GroupBy(mapping => $"{mapping.TargetAction.Type}|{mapping.TargetAction.SemanticId ?? mapping.TargetAction.ControlId.ToString()}")
            .Where(group => group.Count() > 1);
        foreach (var group in sharedTargets)
        {
            var first = group.First();
            var label = TargetLabelForMapping(first);
            _conflictPreview.Add($"Shared target: {label} is targeted by {group.Count()} inputs.");
        }

        OnPropertyChanged(nameof(HasConflicts));
        OnPropertyChanged(nameof(ConflictSummary));
    }

    private void OnRenderDiagnosticsChanged(object? sender, EventArgs e)
    {
        RunOnUiThread(() =>
        {
            if (_disposed)
            {
                return;
            }

            var text = RenderDiagnostics.CurrentStatusText;
            if (string.Equals(_rendererStatusText, text, StringComparison.Ordinal))
            {
                return;
            }

            _rendererStatusText = text;
            OnPropertyChanged(nameof(RendererStatusText));
        });
    }

    // Input handling
    private static void RunOnUiThread(Action action) => UiThread.InvokeOrPost(action);

    private void OnInputActivity(object? sender, InputEventArgs e)
    {
        RunOnUiThread(() =>
        {
            if (_disposed)
            {
                return;
            }

            if (e.InputDevice is Mouse mouse)
            {
                // With a specific mouse selected, ignore raw events from other devices so a
                // second mouse cannot light the selected model's buttons or trigger detect.
                // "Any mouse" keeps listening to every device.
                var matchesDevice = _selectedMouseOption is null
                    || _selectedMouseOption.IsAny
                    || string.Equals(
                        _selectedMouseOption.DeviceKey,
                        MouseControls.GetDeviceKey(mouse),
                        StringComparison.OrdinalIgnoreCase);
                if (!matchesDevice)
                {
                    return;
                }

                var semantic = MouseControls.SemanticFromInputKey(e.Key);
                if (semantic is not null
                    && _mouseByControlId.TryGetValue(semantic, out var mouseState))
                {
                    mouseState.IsPressed = e.IsDown;
                }

                if (_isDetecting && e.IsDown && semantic is not null
                    && MouseControls.TryGetBySemantic(semantic, out var mouseDefinition))
                {
                    CompleteDetectMouse(mouseDefinition);
                }

                return;
            }

            if (_keysByInputKey.TryGetValue(e.Key, out var keyState))
            {
                keyState.IsPressed = e.IsDown;

                // Handle detect mode
                if (_isDetecting && e.IsDown)
                {
                    var physicalId = keyState.Definition.ToPhysicalInputId("keyboard");
                    CompleteDetectFromInput(physicalId, new TargetAction(TargetActionType.KeyboardKey, (uint)e.Key));
                }
            }
            else if (_isDetecting && e.IsDown && IsMappableSourceKey(e.Key))
            {
                // Keys that are not drawn on the selected visual layout (media keys,
                // navigation keys, numpad operators, OEM keys...) must still be detectable.
                // Use the same identity the host stores for keyboard input: the native
                // InputKey code with a Key.<InputKey> semantic id.
                var physicalId = new PhysicalInputId("keyboard", InputKind.Key, (int)e.Key, $"Key.{e.Key}");
                CompleteDetectFromInput(physicalId, new TargetAction(TargetActionType.KeyboardKey, (uint)e.Key));
            }
        });
    }

    /// <summary>
    /// Keys that can be detected as mapping sources even when they are not drawn on the layout:
    /// excludes the None/Unknown sentinels, undefined enum values and mouse-move pseudo keys.
    /// Matches the filter used by the Presets page key capture.
    /// </summary>
    private static bool IsMappableSourceKey(InputKey key) =>
        key != InputKey.None
        && key != InputKey.Unknown
        && Enum.IsDefined(key)
        && !KeysHelper.IsMouseMoveKey(key);

    private static bool TryGetMappableKey(int nativeCode, out InputKey key)
    {
        if (nativeCode < 0 || nativeCode > ushort.MaxValue)
        {
            key = InputKey.None;
            return false;
        }

        key = (InputKey)(ushort)nativeCode;
        return IsMappableSourceKey(key);
    }

    private void OnInputStateChanged(object? sender, InputSnapshot snapshot)
    {
        RunOnUiThread(() =>
        {
            if (_disposed)
            {
                return;
            }

            // Update keyboard key pressed states from snapshot. Prefer the semantic key id:
            // hardware backends store the logical InputKey as the native code, while visual
            // layouts carry scan codes, and those differ for several extended keys.
            foreach (var keyState in _keyStates)
            {
                var physicalId = keyState.Definition.ToPhysicalInputId("keyboard");
                if (!string.IsNullOrEmpty(physicalId.SemanticId)
                    && snapshot.TryGetKeyboardValue(physicalId.SemanticId, out var keyboardValue))
                {
                    keyState.IsPressed = keyboardValue.IsPressed;
                }
                else
                {
                    keyState.IsPressed = snapshot.IsPressed(physicalId);
                }
            }

            // Update controller control states from snapshot. Resolve by semantic id first
            // so readings from XInput (or any hardware backend) light up the same physical
            // control on every controller layout; fall back to the layout-specific native code.
            foreach (var controlState in _controlStates)
            {
                if (!string.IsNullOrEmpty(controlState.SemanticId)
                    && snapshot.TryGetGamepadValue(controlState.SemanticId, out var semanticValue))
                {
                    controlState.IsPressed = semanticValue.IsPressed;
                    controlState.AnalogValue = semanticValue.IsDigital ? 0 : semanticValue.AnalogValue;
                    UpdateStickVector(controlState, snapshot);
                }
                else
                {
                    var physicalId = controlState.Definition.ToButtonInputId(
                        "controller",
                        unchecked((int)ComputeControlCode(controlState.ControlId)));
                    controlState.IsPressed = snapshot.IsPressed(physicalId);
                    controlState.AnalogValue = snapshot.GetAnalogValue(physicalId);
                    controlState.AnalogX = 0;
                    controlState.AnalogY = 0;
                }
            }

            UpdateMouseButtonStates(snapshot);

            // Handle detect mode
            if (_isDetecting)
            {
                // Check for any newly pressed input. Snapshot state recorded by the host still
                // contains sentinel/undefined keys and mouse-move pseudo keys, so apply the same
                // filter as the raw InputActivity path before accepting a source key.
                foreach (var (id, value) in snapshot.KeyboardState)
                {
                    if (value.IsPressed
                        && id.InputKind == InputKind.Key
                        && TryGetMappableKey(id.NativeCode, out var detectedKey))
                    {
                        CompleteDetectFromInput(
                            id,
                            new TargetAction(TargetActionType.KeyboardKey, (uint)detectedKey));
                        return;
                    }
                }

                foreach (var (id, value) in snapshot.MouseState)
                {
                    if (!value.IsPressed || !MatchesSelectedMouseDevice(id.DeviceId))
                    {
                        continue;
                    }

                    var semantic = value.InputId.SemanticId;
                    if (semantic is not null && MouseControls.TryGetBySemantic(semantic, out var mouseDefinition))
                    {
                        CompleteDetectMouse(mouseDefinition);
                        return;
                    }
                }

                foreach (var (id, value) in snapshot.GamepadState)
                {
                    if (value.IsPressed)
                    {
                        CompleteDetectFromInput(id, new TargetAction(TargetActionType.VirtualGamepadButton, (uint)value.InputId.NativeCode));
                        return;
                    }
                }
            }
        });
    }

    private static void UpdateStickVector(VisualControlState controlState, InputSnapshot snapshot)
    {
        if (controlState.ControlType != ControllerControlType.Stick)
        {
            controlState.AnalogX = 0;
            controlState.AnalogY = 0;
            return;
        }

        var x = 0.0;
        var y = 0.0;
        if (!string.IsNullOrEmpty(controlState.SemanticId))
        {
            if (snapshot.TryGetGamepadValue(controlState.SemanticId + "X", out var xValue) && !xValue.IsDigital)
            {
                x = Math.Clamp(xValue.AnalogValue, -1.0, 1.0);
            }

            if (snapshot.TryGetGamepadValue(controlState.SemanticId + "Y", out var yValue) && !yValue.IsDigital)
            {
                y = Math.Clamp(yValue.AnalogValue, -1.0, 1.0);
            }
        }

        controlState.AnalogX = x;
        controlState.AnalogY = y;
    }

    /// <summary>
    /// True when a state-store mouse device id belongs to the currently selected mouse, or when
    /// "Any mouse" is selected (which accepts every device and the wildcard id).
    /// </summary>
    private bool MatchesSelectedMouseDevice(string? stateDeviceId)
    {
        if (_selectedMouseOption is null || _selectedMouseOption.IsAny)
        {
            return true;
        }

        return !string.IsNullOrEmpty(stateDeviceId)
            && string.Equals(stateDeviceId, SelectedMouseDeviceId, StringComparison.OrdinalIgnoreCase);
    }

    private void UpdateMouseButtonStates(InputSnapshot snapshot)
    {
        foreach (var state in _mouseStates)
        {
            if (state.IsPseudoMovement || state.IsAxis || state.Definition is null)
            {
                continue;
            }

            if (snapshot.TryGetMouseValue(SelectedMouseDeviceId, state.SemanticId, out var value))
            {
                state.IsPressed = value.IsPressed;
                state.AnalogValue = value.IsDigital ? 0 : value.AnalogValue;
            }
            else
            {
                state.IsPressed = false;
                state.AnalogValue = 0;
            }
        }
    }

    private void CompleteDetectMouse(MouseControlDefinition definition)
    {
        _isDetecting = false;
        OnPropertyChanged(nameof(IsCapturing));
        _editor.StartSelectingSource(MappingDirection.MouseToGamepad);
        var physicalId = MouseControls.ToPhysicalInputId(definition, SelectedMouseDeviceId);
        var result = _editor.SelectSource(physicalId);
        if (!result.IsValid)
        {
            FinishMapping(result.ErrorMessage ?? "Detect failed.");
            return;
        }

        var visual = _mouseByControlId.TryGetValue(definition.Id, out var state) ? state : null;
        SelectedKey = null;
        SelectedControl = null;
        SelectedMouseControl = visual;
        StatusMessage = $"Detected: {definition.DisplayName}. Choose a controller control as target.";
    }

    private void CompleteDetectMovement()
    {
        _isDetecting = false;
        OnPropertyChanged(nameof(IsCapturing));
        if (!MouseControls.TryGet(MouseControls.MoveX, out var moveX))
        {
            FinishMapping("Detect failed.");
            return;
        }

        _editor.StartSelectingSource(MappingDirection.MouseToGamepad);
        var physicalId = MouseControls.ToPhysicalInputId(moveX, SelectedMouseDeviceId);
        var result = _editor.SelectSource(physicalId);
        if (!result.IsValid)
        {
            FinishMapping(result.ErrorMessage ?? "Detect failed.");
            return;
        }

        SelectedKey = null;
        SelectedControl = null;
        SelectedMouseControl = _mouseByControlId.TryGetValue(MouseControls.Movement, out var movement)
            ? movement
            : null;
        StatusMessage = "Detected: Mouse movement. Choose a controller control as target.";
    }

    private void CompleteDetectFromInput(PhysicalInputId inputId, TargetAction targetAction)
    {
        _isDetecting = false;
        OnPropertyChanged(nameof(IsCapturing));
        var direction = inputId.InputKind == InputKind.Key
            ? MappingDirection.KeyboardToGamepad
            : MappingDirection.GamepadToKeyboard;
        _editor.StartSelectingSource(direction);
        var result = _editor.SelectSource(inputId);
        if (!result.IsValid)
        {
            FinishMapping(result.ErrorMessage ?? "Detect failed.");
            return;
        }

        // Auto-select target based on input type
        if (direction == MappingDirection.KeyboardToGamepad)
        {
            // Keyboard source → need controller target
            StatusMessage = $"Detected: {DescribeSource(inputId)}. Choose a controller control as target.";
        }
        else
        {
            // Controller source → need keyboard target
            StatusMessage = $"Detected: {DescribeSource(inputId)}. Choose a keyboard key as target.";
        }
    }

    // Visual mapping highlights
    private void UpdateMappingHighlights()
    {
        foreach (var key in _keyStates)
        {
            key.IsSelected = false;
            key.IsMapped = false;
        }

        foreach (var key in _extraKeyStates)
        {
            key.IsSelected = false;
            key.IsMapped = false;
        }

        foreach (var control in _controlStates)
        {
            control.IsSelected = false;
            control.IsMapped = false;
        }

        foreach (var mouse in _mouseStates)
        {
            mouse.IsSelected = false;
            mouse.IsMapped = false;
        }

        foreach (var mapping in _profile.Mappings)
        {
            if (!mapping.Enabled)
            {
                continue;
            }

            if (mapping.SourceInputId.InputKind == InputKind.Key)
            {
                var sourceKey = FindKeyForSource(mapping.SourceInputId);
                if (sourceKey is not null)
                {
                    sourceKey.IsMapped = true;
                }
            }
            else if (MouseControls.IsMouseDevice(mapping.SourceInputId.DeviceId))
            {
                var controlId = MouseControls.IsMovementSource(mapping.SourceInputId)
                    ? MouseControls.Movement
                    : mapping.SourceInputId.SemanticId;
                if (controlId is not null && _mouseByControlId.TryGetValue(controlId, out var mouseState))
                {
                    mouseState.IsMapped = true;
                }
            }
            else
            {
                var sourceControl = FindControlForSource(mapping.SourceInputId);
                if (sourceControl is not null)
                {
                    sourceControl.IsMapped = true;
                }
            }

            ApplyTargetHighlight(mapping.TargetAction);
        }

        if (_selectedKey is not null)
        {
            _selectedKey.IsSelected = true;
        }

        if (_selectedControl is not null)
        {
            _selectedControl.IsSelected = true;
        }

        if (_selectedMouseControl is not null)
        {
            _selectedMouseControl.IsSelected = true;
        }
    }

    private void ApplyTargetHighlight(TargetAction targetAction)
    {
        if (targetAction.Type == TargetActionType.KeyboardKey)
        {
            if (targetAction.ControlId <= int.MaxValue &&
                TryGetKeyState((InputKey)(int)targetAction.ControlId, out var targetKey))
            {
                targetKey.IsMapped = true;
            }

            return;
        }

        var targetControl = FindControlForTarget(targetAction);
        if (targetControl is not null)
        {
            targetControl.IsMapped = true;
        }
    }

    private VisualKeyState? FindKeyForSource(PhysicalInputId source)
    {
        const string keyPrefix = "Key.";
        if (source.SemanticId is { } semantic && semantic.StartsWith(keyPrefix, StringComparison.Ordinal))
        {
            var keyName = semantic[keyPrefix.Length..];
            var bySemantic = _keyStates.Concat(_extraKeyStates).FirstOrDefault(state =>
                string.Equals(state.InputKey.ToString(), keyName, StringComparison.Ordinal));
            if (bySemantic is not null)
            {
                return bySemantic;
            }
        }

        return _keyStates.FirstOrDefault(state => state.Definition.ScanCode == source.NativeCode);
    }

    internal VisualControlState? FindControlForSource(PhysicalInputId source)
    {
        if (!string.IsNullOrEmpty(source.SemanticId))
        {
            var bySemantic = _controlStates.FirstOrDefault(state =>
                string.Equals(state.SemanticId, source.SemanticId, StringComparison.OrdinalIgnoreCase)
                || state.Definition.GetOwnedTargetSemanticIds()
                    .Any(id => string.Equals(id, source.SemanticId, StringComparison.OrdinalIgnoreCase)));
            if (bySemantic is not null)
            {
                return bySemantic;
            }
        }

        var code = unchecked((uint)source.NativeCode);
        return _controlStates.FirstOrDefault(state =>
            ComputeControlCode(state.ControlId) == code
            || state.Definition.GetOwnedAxisControlIds()
                .Any(id => ComputeControlCode(id) == code));
    }

    private VisualControlState? FindControlForTarget(TargetAction targetAction)
    {
        foreach (var state in _controlStates)
        {
            if (ComputeControlCode(state.ControlId) == targetAction.ControlId
                || state.Definition.GetOwnedAxisControlIds()
                    .Any(id => ComputeControlCode(id) == targetAction.ControlId))
            {
                return state;
            }

            if (!string.IsNullOrEmpty(targetAction.SemanticId)
                && (string.Equals(state.SemanticId, targetAction.SemanticId, StringComparison.OrdinalIgnoreCase)
                    || state.Definition.GetOwnedTargetSemanticIds()
                        .Any(id => string.Equals(id, targetAction.SemanticId, StringComparison.OrdinalIgnoreCase))))
            {
                return state;
            }
        }

        // The stored target code belongs to the controller layout that was active when the
        // mapping was created. Resolve its semantic id across every registered layout so the
        // highlight follows the same physical control on a different visual layout.
        var semanticId = ResolveSemanticFromRegisteredLayouts(targetAction);
        if (!string.IsNullOrEmpty(semanticId))
        {
            var bySemantic = _controlStates.FirstOrDefault(state =>
                string.Equals(state.SemanticId, semanticId, StringComparison.OrdinalIgnoreCase)
                || state.Definition.GetOwnedTargetSemanticIds()
                    .Any(id => string.Equals(id, semanticId, StringComparison.OrdinalIgnoreCase)));
            if (bySemantic is not null)
            {
                return bySemantic;
            }
        }

        if (targetAction.Label is { Length: > 0 } label)
        {
            return _controlStates.FirstOrDefault(state =>
                string.Equals(state.Label, label, StringComparison.OrdinalIgnoreCase)
                || state.Definition.GetAxisControl(false)?.DisplayLabel.Equals(label, StringComparison.OrdinalIgnoreCase) == true
                || state.Definition.GetAxisControl(true)?.DisplayLabel.Equals(label, StringComparison.OrdinalIgnoreCase) == true);
        }

        return null;
    }

    private string? ResolveSemanticFromRegisteredLayouts(TargetAction targetAction)
    {
        foreach (var control in _layoutRegistry.ControllerLayouts.SelectMany(layout => layout.Controls))
        {
            if (ComputeControlCode(control.ControlId) == targetAction.ControlId
                || control.GetOwnedAxisControlIds()
                    .Any(id => ComputeControlCode(id) == targetAction.ControlId))
            {
                return control.SemanticId;
            }

            if (!string.IsNullOrEmpty(targetAction.SemanticId)
                && control.GetOwnedTargetSemanticIds()
                    .Any(id => string.Equals(id, targetAction.SemanticId, StringComparison.OrdinalIgnoreCase)))
            {
                return control.SemanticId;
            }
        }

        return null;
    }

    /// <summary>
    /// Computes a stable, non-zero numeric identifier for a controller control id. Unlike
    /// <see cref="string.GetHashCode()"/> the FNV-1a hash does not change between processes,
    /// so stored mappings and visual highlights stay consistent across sessions.
    /// </summary>
    internal static uint ComputeControlCode(string controlId)
    {
        const uint offsetBasis = 2166136261;
        const uint prime = 16777619;

        var hash = offsetBasis;
        foreach (var character in controlId)
        {
            hash ^= character;
            hash *= prime;
        }

        return hash == 0 ? 1u : hash;
    }

    private string DescribeSource(PhysicalInputId source)
    {
        if (source.InputKind == InputKind.Key)
        {
            const string keyPrefix = "Key.";
            var keySemantic = source.SemanticId;
            if (!string.IsNullOrEmpty(keySemantic))
            {
                return keySemantic.StartsWith(keyPrefix, StringComparison.Ordinal)
                    ? keySemantic[keyPrefix.Length..]
                    : keySemantic;
            }
        }
        else if (MouseControls.IsMouseDevice(source.DeviceId))
        {
            if (MouseControls.IsMovementSource(source))
            {
                return "Movement";
            }

            if (MouseControls.TryGetBySemantic(source.SemanticId, out var mouseDefinition))
            {
                return mouseDefinition.DisplayName;
            }

            return source.SemanticId ?? source.NativeCode.ToString();
        }
        else if (!string.IsNullOrEmpty(source.SemanticId))
        {
            var control = _selectedControllerLayout?.FindBySemanticId(source.SemanticId);
            if (control is not null)
            {
                return control.DisplayLabel;
            }

            return source.SemanticId;
        }

        return source.NativeCode.ToString();
    }

    internal string SourceLabelForMapping(InputMapping mapping)
    {
        if (MouseControls.IsMouseDevice(mapping.SourceInputId.DeviceId))
        {
            if (MouseControls.IsMovementSource(mapping.SourceInputId))
            {
                return "Mouse movement";
            }

            if (MouseControls.TryGetBySemantic(mapping.SourceInputId.SemanticId, out var mouseDef))
            {
                return mouseDef.DisplayName;
            }
        }

        if (mapping.SourceInputId.InputKind == InputKind.Key)
        {
            var key = PresetMappingAdapter.ResolveKeyboardKey(mapping.SourceInputId);
            if (TryGetKeyState(key, out var keyState))
            {
                return keyState.Label;
            }
        }

        if (mapping.SourceInputId.InputKind != InputKind.Key
            && !MouseControls.IsMouseDevice(mapping.SourceInputId.DeviceId))
        {
            var control = FindControlForSource(mapping.SourceInputId);
            if (control is not null)
            {
                return control.Label;
            }
        }

        return DescribeSource(mapping.SourceInputId);
    }

    internal string TargetLabelForMapping(InputMapping mapping)
    {
        if (mapping.TargetAction.Type == TargetActionType.KeyboardKey
            && mapping.TargetAction.ControlId <= int.MaxValue)
        {
            var key = (InputKey)(int)mapping.TargetAction.ControlId;
            return TryGetKeyState(key, out var keyState) ? keyState.Label : key.ToString();
        }

        var control = FindControlForTarget(mapping.TargetAction);
        if (control is not null)
        {
            return control.Label;
        }

        return mapping.TargetAction.Label
            ?? mapping.TargetAction.SemanticId
            ?? mapping.TargetAction.ControlId.ToString();
    }

    // Layout rebuild
    private bool TryGetKeyState(InputKey key, out VisualKeyState state)
    {
        if (_keysByInputKey.TryGetValue(key, out var existing))
        {
            state = existing;
            return true;
        }

        state = null!;
        return false;
    }

    private VisualKeyState EnsureTransientKeyState(KeyboardKeyDefinition definition)
    {
        if (_keysByInputKey.TryGetValue(definition.InputKey, out var existing))
        {
            return existing;
        }

        var state = new VisualKeyState(definition);
        _keysByInputKey[definition.InputKey] = state;
        _extraKeyStates.Add(state);
        return state;
    }

    private void RebuildKeyboardKeys()
    {
        SelectedKey = null;

        _keyStates.Clear();
        _keysByInputKey.Clear();
        _extraKeyStates.Clear();

        if (SelectedKeyboardLayout is null) return;

        foreach (var def in SelectedKeyboardLayout.Keys)
        {
            var keyState = new VisualKeyState(def);
            _keyStates.Add(keyState);
            _keysByInputKey[def.InputKey] = keyState;
        }

        UpdateMappingHighlights();
        OnPropertyChanged(nameof(CurrentKeyboardModelLabel));
    }

    private void RebuildControllerControls()
    {
        SelectedControl = null;

        _controlStates.Clear();
        _controlsById.Clear();

        if (SelectedControllerLayout is null) return;

        foreach (var def in SelectedControllerLayout.Controls)
        {
            var controlState = new VisualControlState(def);
            _controlStates.Add(controlState);
            _controlsById[def.ControlId] = controlState;
        }

        UpdateMappingHighlights();
        RebuildContextTargetOptions();
    }

    private void RebuildVisibleMouseControls()
    {
        _visibleMouseControls.Clear();
        foreach (var state in _mouseStates)
        {
            if (state.IsAxis)
            {
                continue;
            }

            if (state.IsHiddenByLayout)
            {
                continue;
            }

            if (state.IsHorizontalWheel && !_showAllMouseControls)
            {
                continue;
            }

            if (state.IsPseudoMovement && _mouseLayoutRows.All(row =>
                !string.Equals(row.ControlId, MouseControls.Movement, StringComparison.OrdinalIgnoreCase)))
            {
                // Always include the movement control below.
            }

            _visibleMouseControls.Add(state);
        }
    }

    private void ApplySearchFilter()
    {
        // Keyboard search is surfaced through the binding list; kept for compatibility.
        RebuildBindingRows();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _host.InputManager.InputActivity -= OnInputActivity;
        _host.InputManager.InputDeviceChanged -= OnInputDeviceChanged;
        _host.MouseMovementObserved -= OnMouseMovementObserved;
        _host.PropertyChanged -= OnHostPropertyChanged;
        _inputStateStore.StateChanged -= OnInputStateChanged;
        RenderDiagnostics.Changed -= OnRenderDiagnosticsChanged;
        _circular.PresetSelectionChanged -= OnCircularPresetSelectionChanged;
        _movementCts?.Cancel();
        _movementCts?.Dispose();
        _movementCts = null;
    }

    private sealed record ProfileSnapshot(
        string KeyboardLayoutId,
        string ControllerVisualLayoutId,
        MouseLayoutProfile MouseLayout,
        List<InputMapping> Mappings,
        List<MappingContext> Contexts,
        string? ParentProfileId,
        List<string> MappingGroupIds,
        string? AnalogConfigId);
}

/// <summary>One row in the per-profile mouse model correction table.</summary>
public sealed class MouseLayoutRowViewModel : ObservableObject
{
    private readonly VisualMapperViewModel _owner;
    private readonly MouseControlDefinition _definition;
    private readonly IReadOnlyList<ModelPartOption> _partOptions;

    public MouseLayoutRowViewModel(
        VisualMapperViewModel owner,
        MouseControlDefinition definition,
        IReadOnlyList<ModelPartOption> partOptions)
    {
        _owner = owner;
        _definition = definition;
        _partOptions = partOptions;
    }

    public string ControlId => _definition.Id;
    public string Label => _definition.DisplayName;
    public string DefaultPartFileName => _definition.DefaultPartFileName;
    public IReadOnlyList<ModelPartOption> PartFileOptions => _partOptions;

    public string SelectedPartFileName
    {
        get
        {
            var effective = _owner.GetEffectivePartFileName(_definition);
            return string.IsNullOrEmpty(effective) ? string.Empty : effective;
        }
        set
        {
            _owner.UpdateMouseLayoutPart(_definition.Id, value);
            Refresh();
        }
    }

    public bool IsHidden
    {
        get => _owner.MouseLayout.HiddenControls.Contains(_definition.Id);
        set
        {
            _owner.UpdateMouseHidden(_definition.Id, value);
            Refresh();
        }
    }

    public bool IsOverride => _owner.MouseLayout.PartOverrides.TryGetValue(_definition.Id, out var value)
        && !string.IsNullOrWhiteSpace(value)
        && !string.Equals(value, _definition.DefaultPartFileName, StringComparison.OrdinalIgnoreCase);

    internal void Refresh()
    {
        OnPropertyChanged(nameof(SelectedPartFileName));
        OnPropertyChanged(nameof(IsHidden));
        OnPropertyChanged(nameof(IsOverride));
    }
}

/// <summary>One row in the searchable/filterable binding list.</summary>
public sealed class BindingRowViewModel : ObservableObject
{
    private bool _isSelected;

    private BindingRowViewModel(string selectionKey)
    {
        SelectionKey = selectionKey;
    }

    public string SelectionKey { get; }
    public InputMapping? Mapping { get; init; }
    public InputKey? KeySource { get; init; }
    public string? MouseControlId { get; init; }
    public string? ControllerControlId { get; init; }
    public string SourceLabel { get; init; } = string.Empty;
    public string TargetLabel { get; init; } = string.Empty;
    public string DirectionLabel { get; init; } = string.Empty;
    public bool IsAssigned { get; init; }
    public bool IsMouse { get; init; }
    public bool IsEnabled { get; init; } = true;
    public string Summary { get; init; } = string.Empty;
    public string StatusBadge => IsAssigned ? (IsEnabled ? DirectionLabel : $"{DirectionLabel} · disabled") : "Unassigned";

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }

    internal static BindingRowViewModel FromMapping(VisualMapperViewModel owner, InputMapping mapping)
    {
        var sourceLabel = owner.SourceLabelForMapping(mapping);
        var targetLabel = owner.TargetLabelForMapping(mapping);
        var isMouse = mapping.Direction == MappingDirection.MouseToGamepad
            || MouseControls.IsMouseDevice(mapping.SourceInputId.DeviceId);
        var directionLabel = mapping.Direction switch
        {
            MappingDirection.KeyboardToGamepad => "Keyboard → Controller",
            MappingDirection.GamepadToKeyboard => "Controller → Keyboard",
            _ => "Mouse → Controller",
        };
        var isKey = mapping.Direction == MappingDirection.KeyboardToGamepad
            && PresetMappingAdapter.ResolveKeyboardKey(mapping.SourceInputId) is var key && key != InputKey.None;
        return new BindingRowViewModel($"mapping:{mapping.MappingId}")
        {
            Mapping = mapping,
            KeySource = isKey ? PresetMappingAdapter.ResolveKeyboardKey(mapping.SourceInputId) : null,
            MouseControlId = isMouse
                ? MouseControls.IsMovementSource(mapping.SourceInputId)
                    ? MouseControls.Movement
                    : mapping.SourceInputId.SemanticId
                : null,
            ControllerControlId = mapping.Direction == MappingDirection.GamepadToKeyboard
                ? owner.FindControlForSource(mapping.SourceInputId)?.ControlId
                : null,
            SourceLabel = sourceLabel,
            TargetLabel = targetLabel,
            DirectionLabel = directionLabel,
            IsAssigned = true,
            IsMouse = isMouse,
            IsEnabled = mapping.Enabled,
            Summary = $"{sourceLabel} → {targetLabel}",
        };
    }

    internal static BindingRowViewModel FromKey(VisualMapperViewModel owner, VisualKeyState keyState) =>
        new($"key:{keyState.InputKey}")
        {
            KeySource = keyState.InputKey,
            SourceLabel = keyState.Label,
            TargetLabel = "Unassigned",
            DirectionLabel = "Keyboard",
            IsAssigned = false,
            Summary = $"{keyState.Label} → (unassigned)",
        };

    internal static BindingRowViewModel FromMouse(VisualMapperViewModel owner, VisualMouseState mouseState) =>
        new($"mouse:{mouseState.ControlId}")
        {
            MouseControlId = mouseState.ControlId,
            SourceLabel = mouseState.Label,
            TargetLabel = "Unassigned",
            DirectionLabel = "Mouse",
            IsAssigned = false,
            IsMouse = true,
            Summary = $"{mouseState.Label} → (unassigned)",
        };
}

/// <summary>
/// Visual state of a single mouse control on the mapper, including the pseudo movement
/// control backed by live relative movement observations.
/// </summary>
public sealed class VisualMouseState : ObservableObject
{
    private bool _isPressed;
    private bool _isSelected;
    private bool _isMapped;
    private bool _isHovered;
    private double _analogValue;
    private bool _showAllControls;
    private bool _isHiddenByLayout;

    public VisualMouseState(MouseControlDefinition definition)
    {
        Definition = definition;
        ControlId = definition.Id;
        Label = definition.DisplayName;
        InputKey = definition.Key;
        SemanticId = definition.Id;
        IsAxis = definition.IsAxis;
        IsWheel = definition.IsWheel;
        IsHorizontalWheel = definition.IsHorizontalWheel;
        AvailableByDefault = definition.AvailableByDefault;
    }

    public VisualMouseState(
        string controlId,
        string label,
        InputKey inputKey,
        bool isMovement,
        bool isPseudoMovement,
        bool availableByDefault)
    {
        ControlId = controlId;
        Label = label;
        InputKey = inputKey;
        SemanticId = controlId;
        IsMovement = isMovement;
        IsPseudoMovement = isPseudoMovement;
        AvailableByDefault = availableByDefault;
    }

    public MouseControlDefinition? Definition { get; }
    public string ControlId { get; }
    public string Label { get; }
    public InputKey InputKey { get; }
    public string SemanticId { get; }
    public bool IsMovement { get; }
    public bool IsPseudoMovement { get; }
    public bool IsAxis { get; }
    public bool IsWheel { get; }
    public bool IsHorizontalWheel { get; }
    public bool AvailableByDefault { get; }
    public bool IsHiddenByLayout => _isHiddenByLayout;
    public bool IsAvailable => !_isHiddenByLayout && (AvailableByDefault || IsPseudoMovement || _showAllControls);
    public bool IsPressed
    {
        get => _isPressed;
        set => SetProperty(ref _isPressed, value);
    }

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }

    public bool IsMapped
    {
        get => _isMapped;
        set => SetProperty(ref _isMapped, value);
    }

    public bool IsHovered
    {
        get => _isHovered;
        set => SetProperty(ref _isHovered, value);
    }

    public double AnalogValue
    {
        get => _analogValue;
        set => SetProperty(ref _analogValue, value);
    }

    internal void SetShowAll(bool showAll)
    {
        if (_showAllControls == showAll)
        {
            return;
        }

        _showAllControls = showAll;
        OnPropertyChanged(nameof(IsAvailable));
    }

    internal void SetHiddenByLayout(bool hidden)
    {
        if (_isHiddenByLayout == hidden)
        {
            return;
        }

        _isHiddenByLayout = hidden;
        OnPropertyChanged(nameof(IsHiddenByLayout));
        OnPropertyChanged(nameof(IsAvailable));
    }
}

/// <summary>
/// Visual state of a single keyboard key on the mapper.
/// </summary>
public sealed class VisualKeyState : ObservableObject
{
    private readonly KeyboardKeyDefinition _definition;
    private bool _isPressed;
    private bool _isSelected;
    private bool _isMapped;
    private bool _isHovered;

    public VisualKeyState(KeyboardKeyDefinition definition)
    {
        _definition = definition;
    }

    public KeyboardKeyDefinition Definition => _definition;

    public string KeyId => _definition.KeyId;
    public InputKey InputKey => _definition.InputKey;
    public string Label => _definition.DisplayLabel;
    public string? SecondaryLabel => _definition.SecondaryLabel;
    public double X => _definition.X;
    public double Y => _definition.Y;
    public double Width => _definition.Width;
    public double Height => _definition.Height;
    public KeyCategory Category => _definition.Category;
    public bool IsLeftSide => _definition.IsLeftSide;

    public bool IsPressed
    {
        get => _isPressed;
        set => SetProperty(ref _isPressed, value);
    }

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }

    public bool IsMapped
    {
        get => _isMapped;
        set => SetProperty(ref _isMapped, value);
    }

    public bool IsHovered
    {
        get => _isHovered;
        set => SetProperty(ref _isHovered, value);
    }
}

/// <summary>
/// Visual state of a single controller control on the mapper.
/// </summary>
public sealed class VisualControlState : ObservableObject
{
    private readonly ControllerVisualControlDefinition _definition;
    private bool _isPressed;
    private bool _isSelected;
    private bool _isMapped;
    private bool _isHovered;
    private double _analogValue;
    private double _analogX;
    private double _analogY;

    public VisualControlState(ControllerVisualControlDefinition definition)
    {
        _definition = definition;
    }

    public ControllerVisualControlDefinition Definition => _definition;

    public string ControlId => _definition.ControlId;
    public string SemanticId => _definition.SemanticId;
    public string Label => _definition.DisplayLabel;
    public double CenterX => _definition.CenterX;
    public double CenterY => _definition.CenterY;
    public double RadiusX => _definition.RadiusX;
    public double RadiusY => _definition.RadiusY;
    public ControllerControlType ControlType => _definition.ControlType;
    public bool IsLeftSide => _definition.IsLeftSide;

    public bool IsPressed
    {
        get => _isPressed;
        set => SetProperty(ref _isPressed, value);
    }

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }

    public bool IsMapped
    {
        get => _isMapped;
        set => SetProperty(ref _isMapped, value);
    }

    public bool IsHovered
    {
        get => _isHovered;
        set => SetProperty(ref _isHovered, value);
    }

    public double AnalogValue
    {
        get => _analogValue;
        set => SetProperty(ref _analogValue, value);
    }

    /// <summary>For sticks: normalized horizontal deflection (-1..1, +1 right).</summary>
    public double AnalogX
    {
        get => _analogX;
        set => SetProperty(ref _analogX, value);
    }

    /// <summary>For sticks: normalized vertical deflection (-1..1, +1 up).</summary>
    public double AnalogY
    {
        get => _analogY;
        set => SetProperty(ref _analogY, value);
    }

    /// <summary>For sticks: normalized deflection magnitude (0-1).</summary>
    public double Deflection => Math.Abs(_analogValue);
}
