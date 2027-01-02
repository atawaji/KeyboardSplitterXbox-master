namespace Bread.Desktop.ViewModels;

using System.Collections.ObjectModel;
using System.Globalization;
using Bread.Application;
using Bread.Core.Analog;
using Bread.Core.Common;
using Bread.Core.Domain;
using Bread.Core.Preset;
using Bread.Desktop.Commands;

/// <summary>
/// Editable view model for one stick's circular-motion settings inside a preset. Every setter
/// writes straight into the canonical <see cref="Preset.CircularMotion"/> settings so the
/// Presets tab and Visual Mapper edit the same saved object.
/// </summary>
public sealed class CircularMotionStickViewModel : ObservableObject
{
    private readonly Action? _onChanged;
    private readonly StickCircularMotionSettings _empty = new();
    private Preset? _preset;
    private bool _isEditable;
    private bool _isAdvancedExpanded;

    public CircularMotionStickViewModel(AnalogStickId stick, Action? onChanged = null)
    {
        Stick = stick;
        _onChanged = onChanged;
    }

    public AnalogStickId Stick { get; }

    public string StickLabel => Stick == AnalogStickId.Left ? "Left stick" : "Right stick";

    public bool IsEditable => _isEditable;

    public IReadOnlyList<CircularDirection> Directions { get; } = Enum.GetValues<CircularDirection>();

    public IReadOnlyList<CircularDurationMode> DurationModes { get; } = Enum.GetValues<CircularDurationMode>();

    public IReadOnlyList<CircularEasingKind> Easings { get; } = Enum.GetValues<CircularEasingKind>();

    public IReadOnlyList<CircularInterruptionPolicy> InterruptionPolicies { get; } =
        Enum.GetValues<CircularInterruptionPolicy>();

    public IReadOnlyList<CircularEnableMode> EnableKeyModes { get; } = Enum.GetValues<CircularEnableMode>();

    public IReadOnlyList<InputKey> EnableKeys { get; } = Enum.GetValues<InputKey>();

    public bool IsAdvancedExpanded
    {
        get => _isAdvancedExpanded;
        set => SetProperty(ref _isAdvancedExpanded, value);
    }

    public bool Enabled
    {
        get => Settings.Enabled;
        set
        {
            var settings = EditableSettings;
            if (settings is null)
            {
                OnPropertyChanged();
                return;
            }

            if (settings.Enabled == value)
            {
                return;
            }

            settings.Enabled = value;
            OnPropertyChanged();
            RaiseDerived();
            NotifyEdited();
        }
    }

    public string StateText => Enabled ? "On" : "Off";

    public CircularDirection Direction
    {
        get => Settings.Direction;
        set
        {
            var settings = EditableSettings;
            if (settings is null)
            {
                OnPropertyChanged();
                return;
            }

            if (settings.Direction == value || !Enum.IsDefined(value))
            {
                return;
            }

            settings.Direction = value;
            OnPropertyChanged();
            RaiseDerived();
            NotifyEdited();
        }
    }

    public CircularDurationMode DurationMode
    {
        get => Settings.DurationMode;
        set
        {
            var settings = EditableSettings;
            if (settings is null)
            {
                OnPropertyChanged();
                return;
            }

            if (settings.DurationMode == value || !Enum.IsDefined(value))
            {
                return;
            }

            settings.DurationMode = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsHalfTurnMode));
            OnPropertyChanged(nameof(IsAngularSpeedMode));
            RaiseDerived();
            NotifyEdited();
        }
    }

    public bool IsHalfTurnMode => DurationMode == CircularDurationMode.HalfTurnDuration;

    public bool IsAngularSpeedMode => DurationMode == CircularDurationMode.AngularSpeed;

    public double HalfTurnDurationMs
    {
        get => Settings.HalfTurnDurationMs;
        set
        {
            var sanitized = Sanitize(value, 1.0, 10000.0, StickCircularMotionSettings.DefaultHalfTurnDurationMs);
            var settings = EditableSettings;
            if (settings is null)
            {
                OnPropertyChanged();
                return;
            }

            if (Math.Abs(settings.HalfTurnDurationMs - sanitized) < 1e-9)
            {
                OnPropertyChanged();
                return;
            }

            settings.HalfTurnDurationMs = sanitized;
            OnPropertyChanged();
            RaiseDerived();
            NotifyEdited();
        }
    }

    public double AngularSpeedDegreesPerSecond
    {
        get => Settings.AngularSpeedDegreesPerSecond;
        set
        {
            var sanitized = Sanitize(value, 1.0, 100000.0, StickCircularMotionSettings.DefaultAngularSpeedDegreesPerSecond);
            var settings = EditableSettings;
            if (settings is null)
            {
                OnPropertyChanged();
                return;
            }

            if (Math.Abs(settings.AngularSpeedDegreesPerSecond - sanitized) < 1e-9)
            {
                OnPropertyChanged();
                return;
            }

            settings.AngularSpeedDegreesPerSecond = sanitized;
            OnPropertyChanged();
            RaiseDerived();
            NotifyEdited();
        }
    }

    public CircularEasingKind Easing
    {
        get => Settings.Easing;
        set
        {
            var settings = EditableSettings;
            if (settings is null)
            {
                OnPropertyChanged();
                return;
            }

            if (settings.Easing == value || !Enum.IsDefined(value))
            {
                return;
            }

            settings.Easing = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsCustomEasing));
            RaiseDerived();
            NotifyEdited();
        }
    }

    public bool IsCustomEasing => Easing == CircularEasingKind.Custom;

    public double CustomAcceleration
    {
        get => Settings.CustomAcceleration;
        set => SetUnitValue(value, current: Settings.CustomAcceleration,
            apply: (settings, value) => settings.CustomAcceleration = value);
    }

    public double CustomDeceleration
    {
        get => Settings.CustomDeceleration;
        set => SetUnitValue(value, current: Settings.CustomDeceleration,
            apply: (settings, value) => settings.CustomDeceleration = value);
    }

    public CircularInterruptionPolicy InterruptionPolicy
    {
        get => Settings.InterruptionPolicy;
        set
        {
            var settings = EditableSettings;
            if (settings is null)
            {
                OnPropertyChanged();
                return;
            }

            if (settings.InterruptionPolicy == value || !Enum.IsDefined(value))
            {
                return;
            }

            settings.InterruptionPolicy = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsQueuePolicy));
            RaiseDerived();
            NotifyEdited();
        }
    }

    public bool IsQueuePolicy => InterruptionPolicy == CircularInterruptionPolicy.Queue;

    public int QueueCapacity
    {
        get => Settings.QueueCapacity;
        set
        {
            var sanitized = Math.Clamp(value, 1, 64);
            var settings = EditableSettings;
            if (settings is null)
            {
                OnPropertyChanged();
                return;
            }

            if (settings.QueueCapacity == sanitized)
            {
                OnPropertyChanged();
                return;
            }

            settings.QueueCapacity = sanitized;
            OnPropertyChanged();
            RaiseDerived();
            NotifyEdited();
        }
    }

    public InputKey EnableKey
    {
        get => Settings.EnableKey;
        set
        {
            var settings = EditableSettings;
            if (settings is null)
            {
                OnPropertyChanged();
                return;
            }

            if (settings.EnableKey == value || !Enum.IsDefined(value))
            {
                return;
            }

            settings.EnableKey = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasEnableKey));
            RaiseDerived();
            NotifyEdited();
        }
    }

    public bool HasEnableKey => EnableKey != InputKey.None;

    public CircularEnableMode EnableKeyMode
    {
        get => Settings.EnableKeyMode;
        set
        {
            var settings = EditableSettings;
            if (settings is null)
            {
                OnPropertyChanged();
                return;
            }

            if (settings.EnableKeyMode == value || !Enum.IsDefined(value))
            {
                return;
            }

            settings.EnableKeyMode = value;
            OnPropertyChanged();
            RaiseDerived();
            NotifyEdited();
        }
    }

    public string Summary
    {
        get
        {
            var settings = Settings;
            if (!settings.Enabled)
            {
                return "Off \u2014 stick output is instant (legacy behavior).";
            }

            var direction = settings.Direction switch
            {
                CircularDirection.Clockwise => "clockwise",
                CircularDirection.CounterClockwise => "counter-clockwise",
                _ => "shortest path",
            };
            var timing = settings.DurationMode == CircularDurationMode.AngularSpeed
                ? string.Create(CultureInfo.InvariantCulture, $"{settings.AngularSpeedDegreesPerSecond:0.##}\u00b0/s")
                : string.Create(CultureInfo.InvariantCulture, $"{settings.HalfTurnDurationMs:0.##} ms half turn");
            var gate = settings.HasEnableKey
                ? string.Create(
                    CultureInfo.InvariantCulture,
                    $", enabled by {PresetFormatting.FormatKey(settings.EnableKey)} {(settings.EnableKeyMode == CircularEnableMode.Held ? "while held" : "toggle")}")
                : string.Empty;
            return string.Create(
                CultureInfo.InvariantCulture,
                $"On \u2014 {direction}, {timing}, {FormatEasing(settings.Easing)}{gate}.");
        }
    }

    /// <summary>Attaches this editor to a preset and refreshes every bindable property.</summary>
    public void Attach(Preset? preset, bool editable)
    {
        var presetChanged = !ReferenceEquals(_preset, preset);
        _preset = preset;
        _isEditable = editable && preset is not null;
        if (presetChanged)
        {
            _isAdvancedExpanded = false;
        }

        RefreshFromModel();
    }

    /// <summary>Re-reads the model and raises change notifications for every property.</summary>
    public void RefreshFromModel()
    {
        OnPropertyChanged(nameof(IsEditable));
        OnPropertyChanged(nameof(IsAdvancedExpanded));
        OnPropertyChanged(nameof(Enabled));
        OnPropertyChanged(nameof(StateText));
        OnPropertyChanged(nameof(Direction));
        OnPropertyChanged(nameof(DurationMode));
        OnPropertyChanged(nameof(IsHalfTurnMode));
        OnPropertyChanged(nameof(IsAngularSpeedMode));
        OnPropertyChanged(nameof(HalfTurnDurationMs));
        OnPropertyChanged(nameof(AngularSpeedDegreesPerSecond));
        OnPropertyChanged(nameof(Easing));
        OnPropertyChanged(nameof(IsCustomEasing));
        OnPropertyChanged(nameof(CustomAcceleration));
        OnPropertyChanged(nameof(CustomDeceleration));
        OnPropertyChanged(nameof(InterruptionPolicy));
        OnPropertyChanged(nameof(IsQueuePolicy));
        OnPropertyChanged(nameof(QueueCapacity));
        OnPropertyChanged(nameof(EnableKey));
        OnPropertyChanged(nameof(HasEnableKey));
        OnPropertyChanged(nameof(EnableKeyMode));
        OnPropertyChanged(nameof(Summary));
    }

    private StickCircularMotionSettings Settings =>
        _preset?.CircularMotion?.GetStick(Stick) ?? _empty;

    private StickCircularMotionSettings? EditableSettings
    {
        get
        {
            if (!_isEditable || _preset is null)
            {
                return null;
            }

            _preset.CircularMotion ??= new AnalogCircularMotionProfile();
            var settings = _preset.CircularMotion.GetStick(Stick);
            if (settings is null)
            {
                settings = new StickCircularMotionSettings();
                _preset.CircularMotion.SetStick(Stick, settings);
            }

            return settings;
        }
    }

    private void SetUnitValue(
        double value,
        double current,
        Action<StickCircularMotionSettings, double> apply)
    {
        var sanitized = Sanitize(value, 0.0, 1.0, 0.3);
        var settings = EditableSettings;
        if (settings is null)
        {
            OnPropertyChanged();
            return;
        }

        if (Math.Abs(current - sanitized) < 1e-9)
        {
            OnPropertyChanged();
            return;
        }

        apply(settings, sanitized);
        OnPropertyChanged();
        RaiseDerived();
        NotifyEdited();
    }

    private void RaiseDerived()
    {
        OnPropertyChanged(nameof(StateText));
        OnPropertyChanged(nameof(Summary));
    }

    private void NotifyEdited() => _onChanged?.Invoke();

    private static double Sanitize(double value, double min, double max, double fallback) =>
        double.IsFinite(value) ? Math.Clamp(value, min, max) : fallback;

    private static string FormatEasing(CircularEasingKind easing) => easing switch
    {
        CircularEasingKind.EaseIn => "ease in",
        CircularEasingKind.EaseOut => "ease out",
        CircularEasingKind.EaseInOut => "ease in-out",
        CircularEasingKind.Custom => "custom easing",
        _ => "linear",
    };
}

/// <summary>Read-only view of one full-rotation key binding in a preset.</summary>
public sealed class PresetFullRotationBindingViewModel
{
    public PresetFullRotationBindingViewModel(PresetFullRotation model)
    {
        Model = model ?? throw new ArgumentNullException(nameof(model));
    }

    public PresetFullRotation Model { get; }

    public string StickName => Model.Stick == AnalogStickId.Left ? "Left stick" : "Right stick";

    public string DirectionName => Model.Direction == FullRotationDirection.Clockwise
        ? "Clockwise"
        : "Counter-clockwise";

    public string KeyName => PresetFormatting.FormatKey(Model.Key);

    public string Description => $"{StickName} 360\u00b0 {DirectionName}  \u2190  {KeyName}";
}

/// <summary>
/// Shared circular-motion and full-rotation editor for the currently attached preset. The
/// Presets page and Visual Mapper share one instance in the running application so both tabs
/// edit the same preset settings live.
/// </summary>
public sealed class PresetCircularMotionViewModel : ObservableObject
{
    private readonly Action? _onEdited;
    private Preset? _preset;
    private bool _isEditable;
    private AnalogStickId _newRotationStick = AnalogStickId.Left;
    private FullRotationDirection _newRotationDirection = FullRotationDirection.Clockwise;
    private InputKey _newRotationKey = InputKey.None;

    public PresetCircularMotionViewModel(BreadHost host, Action? onEdited = null)
    {
        ArgumentNullException.ThrowIfNull(host);
        _onEdited = onEdited;
        LeftStick = new CircularMotionStickViewModel(AnalogStickId.Left, OnStickEdited);
        RightStick = new CircularMotionStickViewModel(AnalogStickId.Right, OnStickEdited);
        AddFullRotationCommand = new RelayCommand(AddFullRotation, () => CanAddFullRotation);
        RemoveFullRotationCommand = new RelayCommand<PresetFullRotationBindingViewModel>(
            RemoveFullRotation,
            binding => binding is not null && IsEditable);
    }

    /// <summary>Raised when the attached preset instance changes.</summary>
    public event EventHandler? PresetSelectionChanged;

    /// <summary>Raised whenever a circular-motion or full-rotation setting is changed.</summary>
    public event EventHandler? Edited;

    public CircularMotionStickViewModel LeftStick { get; }

    public CircularMotionStickViewModel RightStick { get; }

    public ObservableCollection<PresetFullRotationBindingViewModel> FullRotations { get; } = new();

    public IReadOnlyList<AnalogStickId> RotationSticks { get; } = Enum.GetValues<AnalogStickId>();

    public IReadOnlyList<FullRotationDirection> RotationDirections { get; } =
        Enum.GetValues<FullRotationDirection>();

    public IReadOnlyList<InputKey> RotationKeys { get; } =
        Enum.GetValues<InputKey>().Where(key => key != InputKey.None).ToArray();

    public RelayCommand AddFullRotationCommand { get; }

    public RelayCommand<PresetFullRotationBindingViewModel> RemoveFullRotationCommand { get; }

    public Preset? Preset => _preset;

    public bool HasPreset => _preset is not null;

    public bool IsEditable => _isEditable;

    public string PresetName => _preset?.Name ?? "(no preset)";

    public string EditNote => !HasPreset
        ? "Select a preset to configure circular motion."
        : $"Editing preset '{PresetName}'. Changes apply live and are written when presets are saved.";

    public AnalogStickId NewRotationStick
    {
        get => _newRotationStick;
        set
        {
            if (Enum.IsDefined(value) && SetProperty(ref _newRotationStick, value))
            {
                RaiseCommandStates();
            }
        }
    }

    public FullRotationDirection NewRotationDirection
    {
        get => _newRotationDirection;
        set
        {
            if (Enum.IsDefined(value) && SetProperty(ref _newRotationDirection, value))
            {
                RaiseCommandStates();
            }
        }
    }

    public InputKey NewRotationKey
    {
        get => _newRotationKey;
        set
        {
            if (Enum.IsDefined(value) && SetProperty(ref _newRotationKey, value))
            {
                OnPropertyChanged(nameof(CanAddFullRotation));
                RaiseCommandStates();
            }
        }
    }

    public bool CanAddFullRotation => IsEditable && NewRotationKey != InputKey.None;

    /// <summary>
    /// Attaches a preset (or clears the editor when null). Every loaded preset is editable.
    /// </summary>
    public void Attach(Preset? preset)
    {
        var editable = preset is not null;
        var changed = !ReferenceEquals(_preset, preset);
        _preset = preset;
        _isEditable = editable;
        LeftStick.Attach(preset, editable);
        RightStick.Attach(preset, editable);
        RefreshFullRotations();
        RaiseEditorProperties();
        if (changed)
        {
            PresetSelectionChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>Re-reads the attached preset without changing selection.</summary>
    public void RefreshFromModel()
    {
        LeftStick.RefreshFromModel();
        RightStick.RefreshFromModel();
        RefreshFullRotations();
        RaiseEditorProperties();
    }

    private void RaiseEditorProperties()
    {
        OnPropertyChanged(nameof(Preset));
        OnPropertyChanged(nameof(HasPreset));
        OnPropertyChanged(nameof(IsEditable));
        OnPropertyChanged(nameof(PresetName));
        OnPropertyChanged(nameof(EditNote));
        RaiseCommandStates();
    }

    private void OnStickEdited()
    {
        _onEdited?.Invoke();
        Edited?.Invoke(this, EventArgs.Empty);
    }

    private void RefreshFullRotations()
    {
        FullRotations.Clear();
        if (_preset?.FullRotations is { } rotations)
        {
            foreach (var rotation in rotations)
            {
                FullRotations.Add(new PresetFullRotationBindingViewModel(rotation));
            }
        }

        OnPropertyChanged(nameof(CanAddFullRotation));
        RaiseCommandStates();
    }

    private void AddFullRotation()
    {
        if (!CanAddFullRotation || _preset is null)
        {
            return;
        }

        _preset.FullRotations ??= new ObservableCollection<PresetFullRotation>();
        var duplicate = _preset.FullRotations.Any(rotation =>
            rotation.Stick == NewRotationStick
            && rotation.Direction == NewRotationDirection
            && rotation.Key == NewRotationKey);
        if (duplicate)
        {
            return;
        }

        _preset.FullRotations.Add(new PresetFullRotation(NewRotationStick, NewRotationDirection, NewRotationKey));
        RefreshFullRotations();
        _onEdited?.Invoke();
        Edited?.Invoke(this, EventArgs.Empty);
    }

    private void RemoveFullRotation(PresetFullRotationBindingViewModel? binding)
    {
        if (binding is null || !_isEditable || _preset?.FullRotations is null)
        {
            return;
        }

        if (_preset.FullRotations.Remove(binding.Model))
        {
            RefreshFullRotations();
            _onEdited?.Invoke();
            Edited?.Invoke(this, EventArgs.Empty);
        }
    }

    private void RaiseCommandStates()
    {
        AddFullRotationCommand.RaiseCanExecuteChanged();
        RemoveFullRotationCommand.RaiseCanExecuteChanged();
    }
}
