namespace Bread.Core.Preset;

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Xml.Serialization;
using Bread.Core.Analog;
using Bread.Core.Domain;

[Serializable]
[XmlType("preset")]
public partial class Preset : IPreset
{
    public static readonly Preset Default = CreateDefaultPreset();
    public static readonly List<Preset> ImmutablePresets = CreateImmutablePresetList();

    private bool _isLocked;
    private string _name = string.Empty;
    private SocdMode _socdMode = SocdMode.None;
    private AnalogCircularMotionProfile _circularMotion = new();
    private ObservableCollection<PresetButton> _buttons;
    private ObservableCollection<PresetTrigger> _triggers;
    private ObservableCollection<PresetAxis> _axes;
    private ObservableCollection<PresetDpad> _dpads;
    private ObservableCollection<PresetCustom> _customFunctions;
    private ObservableCollection<PresetChord> _chords;
    private ObservableCollection<PresetToggle> _toggles;
    private ObservableCollection<PresetMacro> _macros;
    private ObservableCollection<PresetFullRotation> _fullRotations;

    public Preset()
    {
        _buttons = new LockableObservableCollection<PresetButton>();
        _triggers = new LockableObservableCollection<PresetTrigger>();
        _axes = new LockableObservableCollection<PresetAxis>();
        _dpads = new LockableObservableCollection<PresetDpad>();
        _customFunctions = new LockableObservableCollection<PresetCustom>();
        _chords = new LockableObservableCollection<PresetChord>();
        _toggles = new LockableObservableCollection<PresetToggle>();
        _macros = new LockableObservableCollection<PresetMacro>();
        _fullRotations = new LockableObservableCollection<PresetFullRotation>();
    }

    /// <summary>True for the shared built-in instances; all mutating members throw.</summary>
    [XmlIgnore]
    public bool IsImmutable => _isLocked;

    [XmlAttribute("name")]
    public string Name
    {
        get => _name;
        set
        {
            EnsureMutable();
            _name = value ?? string.Empty;
        }
    }

    /// <summary>
    /// Gets or sets the SOCD cleaning mode for this preset. Presets created by older
    /// versions omit the attribute and keep the legacy <see cref="SocdMode.None"/> behavior.
    /// </summary>
    [XmlAttribute("socd")]
    [DefaultValue(SocdMode.None)]
    public SocdMode SocdMode
    {
        get => _socdMode;
        set
        {
            EnsureMutable();
            _socdMode = value;
        }
    }

    [XmlElement("button")]
    public ObservableCollection<PresetButton> Buttons
    {
        get => _buttons;
        set
        {
            EnsureMutable();
            _buttons = value ?? new LockableObservableCollection<PresetButton>();
        }
    }

    [XmlElement("trigger")]
    public ObservableCollection<PresetTrigger> Triggers
    {
        get => _triggers;
        set
        {
            EnsureMutable();
            _triggers = value ?? new LockableObservableCollection<PresetTrigger>();
        }
    }

    [XmlElement("axis")]
    public ObservableCollection<PresetAxis> Axes
    {
        get => _axes;
        set
        {
            EnsureMutable();
            _axes = value ?? new LockableObservableCollection<PresetAxis>();
        }
    }

    [XmlElement("dpad")]
    public ObservableCollection<PresetDpad> Dpads
    {
        get => _dpads;
        set
        {
            EnsureMutable();
            _dpads = value ?? new LockableObservableCollection<PresetDpad>();
        }
    }

    [XmlElement("custom")]
    public ObservableCollection<PresetCustom> CustomFunctions
    {
        get => _customFunctions;
        set
        {
            EnsureMutable();
            _customFunctions = value ?? new LockableObservableCollection<PresetCustom>();
        }
    }

    [XmlElement("chord")]
    public ObservableCollection<PresetChord> Chords
    {
        get => _chords;
        set
        {
            EnsureMutable();
            _chords = value ?? new LockableObservableCollection<PresetChord>();
        }
    }

    [XmlElement("toggle")]
    public ObservableCollection<PresetToggle> Toggles
    {
        get => _toggles;
        set
        {
            EnsureMutable();
            _toggles = value ?? new LockableObservableCollection<PresetToggle>();
        }
    }

    [XmlElement("macro")]
    public ObservableCollection<PresetMacro> Macros
    {
        get => _macros;
        set
        {
            EnsureMutable();
            _macros = value ?? new LockableObservableCollection<PresetMacro>();
        }
    }

    /// <summary>
    /// Gets or sets the per-stick circular-motion configuration. Presets saved by older
    /// versions have no element and load with circular motion Off for both sticks.
    /// Built-in presets hand out a defensive clone so the canonical settings stay intact.
    /// </summary>
    [XmlElement("circularMotion")]
    public AnalogCircularMotionProfile CircularMotion
    {
        get => _isLocked ? _circularMotion.Clone() : _circularMotion;
        set
        {
            EnsureMutable();
            _circularMotion = value ?? new AnalogCircularMotionProfile();
        }
    }

    /// <summary>Explicit full 360-degree rotation bindings (separate from the On/Off setting).</summary>
    [XmlElement("fullRotation")]
    public ObservableCollection<PresetFullRotation> FullRotations
    {
        get => _fullRotations;
        set
        {
            EnsureMutable();
            _fullRotations = value ?? new LockableObservableCollection<PresetFullRotation>();
        }
    }

    internal void Lock()
    {
        if (_isLocked)
        {
            return;
        }

        foreach (var collection in EnumerateLockableCollections())
        {
            collection.Lock();
        }

        foreach (var element in _buttons) element.Lock();
        foreach (var element in _triggers) element.Lock();
        foreach (var element in _axes) element.Lock();
        foreach (var element in _dpads) element.Lock();
        foreach (var element in _customFunctions) element.Lock();
        foreach (var element in _chords) element.Lock();
        foreach (var element in _toggles) element.Lock();
        foreach (var element in _macros)
        {
            element.Lock();
            foreach (var step in element.Steps) step.Lock();
        }

        foreach (var element in _fullRotations) element.Lock();
        _isLocked = true;
    }

    private IEnumerable<ILockableCollection> EnumerateLockableCollections()
    {
        yield return (ILockableCollection)_buttons;
        yield return (ILockableCollection)_triggers;
        yield return (ILockableCollection)_axes;
        yield return (ILockableCollection)_dpads;
        yield return (ILockableCollection)_customFunctions;
        yield return (ILockableCollection)_chords;
        yield return (ILockableCollection)_toggles;
        yield return (ILockableCollection)_macros;
        yield return (ILockableCollection)_fullRotations;
    }

    private void EnsureMutable()
    {
        if (_isLocked)
        {
            throw new InvalidOperationException("Built-in presets are read-only.");
        }
    }

    public IPreset FilterByKey(InputKey key)
    {
        var filtered = new Preset
        {
            Name = Name,
            SocdMode = SocdMode,
            Buttons = new ObservableCollection<PresetButton>(Buttons.Where(x => x.Key == key)),
            Triggers = new ObservableCollection<PresetTrigger>(Triggers.Where(x => x.Key == key)),
            Axes = new ObservableCollection<PresetAxis>(Axes.Where(x => x.Key == key)),
            Dpads = new ObservableCollection<PresetDpad>(Dpads.Where(x => x.Key == key)),
            CustomFunctions = new ObservableCollection<PresetCustom>(CustomFunctions.Where(x => x.Key == key)),
            Chords = new ObservableCollection<PresetChord>(Chords.Where(x => x.GetKeys().Contains(key))),
            Toggles = new ObservableCollection<PresetToggle>(Toggles.Where(x => x.Key == key)),
            Macros = new ObservableCollection<PresetMacro>(Macros.Where(x => x.Key == key)),
            CircularMotion = (CircularMotion ?? new AnalogCircularMotionProfile()).Clone(),
            FullRotations = new ObservableCollection<PresetFullRotation>(FullRotations.Where(x => x.Key == key))
        };
        return filtered;
    }

    public List<InputKey> GetKeys(PresetButton presetButton)
    {
        ArgumentNullException.ThrowIfNull(presetButton);
        var keys = Buttons.Where(x => x.Button == presetButton.Button).Select(x => x.Key).ToList();
        foreach (var customFunction in CustomFunctions)
        {
            if (CustomFunctionHelper.GetFunctionType((XboxCustomFunction)customFunction.Function) == FunctionType.Button)
            {
                var customXboxButton = (uint)CustomFunctionHelper.GetXboxButton((XboxCustomFunction)customFunction.Function);
                if (customXboxButton == presetButton.Button)
                    keys.Add(customFunction.Key);
            }
        }
        return keys;
    }

    public List<InputKey> GetKeys(PresetTrigger presetTrigger)
    {
        ArgumentNullException.ThrowIfNull(presetTrigger);
        var keys = Triggers.Where(x => x.Trigger == presetTrigger.Trigger).Select(x => x.Key).ToList();
        foreach (var customFunction in CustomFunctions)
        {
            if (CustomFunctionHelper.GetFunctionType((XboxCustomFunction)customFunction.Function) == FunctionType.Trigger)
            {
                var customXboxTrigger = (uint)CustomFunctionHelper.GetXboxTrigger((XboxCustomFunction)customFunction.Function);
                if (customXboxTrigger == presetTrigger.Trigger)
                    keys.Add(customFunction.Key);
            }
        }
        return keys;
    }

    public List<InputKey> GetKeys(PresetAxis axis)
    {
        ArgumentNullException.ThrowIfNull(axis);
        var keys = Axes.Where(x => x.Axis == axis.Axis && x.Value == axis.Value).Select(x => x.Key).ToList();
        foreach (var customFunction in CustomFunctions)
        {
            if (CustomFunctionHelper.GetFunctionType((XboxCustomFunction)customFunction.Function) == FunctionType.Axis)
            {
                var pos = XboxAxisPosition.Min;
                var customXboxAxis = (uint)CustomFunctionHelper.GetXboxAxis((XboxCustomFunction)customFunction.Function, out pos);
                if (customXboxAxis == axis.Axis && (short)pos == axis.Value)
                    keys.Add(customFunction.Key);
            }
        }
        return keys;
    }

    public List<InputKey> GetKeys(PresetDpad dpad)
    {
        ArgumentNullException.ThrowIfNull(dpad);
        var keys = Dpads.Where(x => x.Direction == dpad.Direction).Select(x => x.Key).ToList();
        foreach (var customFunction in CustomFunctions)
        {
            if (CustomFunctionHelper.GetFunctionType((XboxCustomFunction)customFunction.Function) == FunctionType.Dpad)
            {
                var customXboxDpad = (int)CustomFunctionHelper.GetDpadDirection((XboxCustomFunction)customFunction.Function);
                if (customXboxDpad == dpad.Direction)
                    keys.Add(customFunction.Key);
            }
        }
        return keys;
    }

    public List<InputKey> GetKeys(PresetCustom presetCustom)
    {
        ArgumentNullException.ThrowIfNull(presetCustom);
        var keys = CustomFunctions.Where(x => x.Function == presetCustom.Function).Select(x => x.Key).ToList();
        foreach (var customFunction in CustomFunctions)
        {
            if (customFunction.Function != presetCustom.Function) continue;
            var xboxCustomFunction = (XboxCustomFunction)presetCustom.Function;
            var functionType = CustomFunctionHelper.GetFunctionType(xboxCustomFunction);
            switch (functionType)
            {
                case FunctionType.Button:
                    foreach (var presetButton in Buttons)
                    {
                        var xboxButton = CustomFunctionHelper.GetXboxButton(xboxCustomFunction);
                        if (xboxButton == (XboxButton)presetButton.Button)
                            keys.Add(presetButton.Key);
                    }
                    break;
                case FunctionType.Axis:
                    foreach (var presetAxis in Axes)
                    {
                        XboxAxisPosition pos;
                        var xboxAxis = CustomFunctionHelper.GetXboxAxis(xboxCustomFunction, out pos);
                        if (xboxAxis == (XboxAxis)presetAxis.Axis && pos == (XboxAxisPosition)presetAxis.Value)
                            keys.Add(presetAxis.Key);
                    }
                    break;
                case FunctionType.Dpad:
                    foreach (var presetDpad in Dpads)
                    {
                        var direction = CustomFunctionHelper.GetDpadDirection(xboxCustomFunction);
                        if (direction == (XboxDpadDirection)presetDpad.Direction)
                            keys.Add(presetDpad.Key);
                    }
                    break;
                case FunctionType.Trigger:
                    foreach (var presetTrigger in Triggers)
                    {
                        var xboxTrigger = CustomFunctionHelper.GetXboxTrigger(xboxCustomFunction);
                        if (xboxTrigger == (XboxTrigger)presetTrigger.Trigger)
                            keys.Add(presetTrigger.Key);
                    }
                    break;
                default:
                    throw new NotImplementedException($"Not implemented Function Type: {functionType}");
            }
        }
        return keys;
    }

    public void Reset()
    {
        EnsureMutable();
        var noneKey = InputKey.None;
        Buttons = new ObservableCollection<PresetButton>();
        foreach (uint button in Enum.GetValues(typeof(XboxButton)))
            Buttons.Add(new PresetButton(button, noneKey));

        Triggers = new ObservableCollection<PresetTrigger>();
        foreach (uint trigger in Enum.GetValues(typeof(XboxTrigger)))
            Triggers.Add(new PresetTrigger(trigger, noneKey));

        Axes = new ObservableCollection<PresetAxis>();
        foreach (uint axis in Enum.GetValues(typeof(XboxAxis)))
        {
            Axes.Add(new PresetAxis(axis, (short)XboxAxisPosition.Min, noneKey));
            Axes.Add(new PresetAxis(axis, (short)XboxAxisPosition.Max, noneKey));
        }

        Dpads = new ObservableCollection<PresetDpad>();
        foreach (int direction in Enum.GetValues(typeof(XboxDpadDirection)))
        {
            if (direction != (int)XboxDpadDirection.Off)
                Dpads.Add(new PresetDpad(direction, noneKey));
        }

        CustomFunctions = new ObservableCollection<PresetCustom>();
        Chords = new ObservableCollection<PresetChord>();
        Toggles = new ObservableCollection<PresetToggle>();
        Macros = new ObservableCollection<PresetMacro>();
        CircularMotion = new AnalogCircularMotionProfile();
        FullRotations = new ObservableCollection<PresetFullRotation>();
    }

    public override string ToString() => Name;

    private static Preset CreateDefaultPreset()
    {
        // Mirrors Downloads/defaultpsp.xml literally by control ids.
        var preset = new Preset { Name = "default" };
        preset.Buttons.Add(new PresetButton((uint)XboxButton.Start, InputKey.G));
        preset.Buttons.Add(new PresetButton((uint)XboxButton.Back, InputKey.J));
        preset.Buttons.Add(new PresetButton((uint)XboxButton.LeftThumb, InputKey.N));
        preset.Buttons.Add(new PresetButton((uint)XboxButton.RightThumb, InputKey.M));
        preset.Buttons.Add(new PresetButton((uint)XboxButton.LeftBumper, InputKey.Q));
        preset.Buttons.Add(new PresetButton((uint)XboxButton.RightBumper, InputKey.E));
        preset.Buttons.Add(new PresetButton((uint)XboxButton.Guide, InputKey.B));
        preset.Buttons.Add(new PresetButton((uint)XboxButton.A, InputKey.Z));
        preset.Buttons.Add(new PresetButton((uint)XboxButton.B, InputKey.X));
        preset.Buttons.Add(new PresetButton((uint)XboxButton.X, InputKey.A));
        preset.Buttons.Add(new PresetButton((uint)XboxButton.Y, InputKey.S));
        preset.Triggers.Add(new PresetTrigger((uint)XboxTrigger.Left, InputKey.Tab));
        preset.Triggers.Add(new PresetTrigger((uint)XboxTrigger.Right, InputKey.R));
        preset.Axes.Add(new PresetAxis((uint)XboxAxis.X, (short)XboxAxisPosition.Min, InputKey.Left));
        preset.Axes.Add(new PresetAxis((uint)XboxAxis.X, (short)XboxAxisPosition.Max, InputKey.Right));
        preset.Axes.Add(new PresetAxis((uint)XboxAxis.Y, (short)XboxAxisPosition.Min, InputKey.Down));
        preset.Axes.Add(new PresetAxis((uint)XboxAxis.Y, (short)XboxAxisPosition.Max, InputKey.Up));
        preset.Axes.Add(new PresetAxis((uint)XboxAxis.Rx, (short)XboxAxisPosition.Min, InputKey.C));
        preset.Axes.Add(new PresetAxis((uint)XboxAxis.Rx, (short)XboxAxisPosition.Max, InputKey.RightAlt));
        preset.Axes.Add(new PresetAxis((uint)XboxAxis.Ry, (short)XboxAxisPosition.Min, InputKey.V));
        preset.Axes.Add(new PresetAxis((uint)XboxAxis.Ry, (short)XboxAxisPosition.Max, InputKey.F));
        preset.Dpads.Add(new PresetDpad((int)XboxDpadDirection.Up, InputKey.Numpad8));
        preset.Dpads.Add(new PresetDpad((int)XboxDpadDirection.Down, InputKey.Numpad2));
        preset.Dpads.Add(new PresetDpad((int)XboxDpadDirection.Left, InputKey.Numpad4));
        preset.Dpads.Add(new PresetDpad((int)XboxDpadDirection.Right, InputKey.Numpad6));
        preset.CustomFunctions.Add(new PresetCustom((uint)XboxCustomFunction.Button_A, InputKey.Enter));
        return preset;
    }

    private static List<Preset> CreateImmutablePresetList()
    {
        Default.Lock();
        return new List<Preset> { Default };
    }
}
