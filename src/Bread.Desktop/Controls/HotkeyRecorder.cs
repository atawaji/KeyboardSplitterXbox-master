namespace Bread.Desktop.Controls;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Bread.Core.Settings;

/// <summary>
/// Chord-capture button for global hotkey preferences. Click it, press the desired key combo
/// and the control stores the canonical gesture text (for example <c>Ctrl+Alt+F9</c>).
/// Escape cancels recording and leaving the control restores the previous gesture.
/// </summary>
public sealed class HotkeyRecorder : Button
{
    public static readonly StyledProperty<string> GestureProperty =
        AvaloniaProperty.Register<HotkeyRecorder, string>(
            nameof(Gesture),
            string.Empty,
            defaultBindingMode: BindingMode.TwoWay);

    private bool _recording;

    public HotkeyRecorder()
    {
        Focusable = true;
        Click += (_, _) => BeginRecording();
        LostFocus += (_, _) => StopRecording();
        PropertyChanged += (_, args) =>
        {
            if (args.Property == GestureProperty)
            {
                UpdateDisplay();
            }
        };
        UpdateDisplay();
    }

    /// <summary>Canonical gesture text; empty means unbound.</summary>
    public string Gesture
    {
        get => GetValue(GestureProperty);
        set => SetValue(GestureProperty, value ?? string.Empty);
    }

    public bool IsRecording => _recording;

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (!_recording)
        {
            base.OnKeyDown(e);
            return;
        }

        e.Handled = true;
        if (e.Key == Key.Escape)
        {
            StopRecording();
            return;
        }

        if (IsModifierKey(e.Key) || !TryMapKey(e.Key, out var virtualKey))
        {
            return;
        }

        var modifiers = ToHotkeyModifiers(e.KeyModifiers);
        var gesture = new HotkeyGesture(virtualKey, modifiers);
        if (!gesture.IsValid)
        {
            return;
        }

        Gesture = gesture.Normalized;
        StopRecording();
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!_recording)
        {
            Focus();
        }
    }

    private void BeginRecording()
    {
        _recording = true;
        Content = "Press a chord... (Esc to cancel)";
        Focus();
    }

    private void StopRecording()
    {
        if (!_recording)
        {
            return;
        }

        _recording = false;
        UpdateDisplay();
    }

    private void UpdateDisplay()
    {
        if (_recording)
        {
            return;
        }

        Content = string.IsNullOrWhiteSpace(Gesture)
            ? "Not set - click to record"
            : Gesture;
    }

    private static bool IsModifierKey(Key key) => key is
        Key.LeftShift or Key.RightShift or
        Key.LeftCtrl or Key.RightCtrl or
        Key.LeftAlt or Key.RightAlt or
        Key.LWin or Key.RWin or
        Key.None;

    private static HotkeyModifiers ToHotkeyModifiers(KeyModifiers modifiers)
    {
        var result = HotkeyModifiers.None;
        if (modifiers.HasFlag(KeyModifiers.Control))
        {
            result |= HotkeyModifiers.Control;
        }

        if (modifiers.HasFlag(KeyModifiers.Alt))
        {
            result |= HotkeyModifiers.Alt;
        }

        if (modifiers.HasFlag(KeyModifiers.Shift))
        {
            result |= HotkeyModifiers.Shift;
        }

        if (modifiers.HasFlag(KeyModifiers.Meta))
        {
            result |= HotkeyModifiers.Windows;
        }

        return result;
    }

    private static bool TryMapKey(Key key, out uint virtualKey)
    {
        virtualKey = 0;
        if (key is >= Key.A and <= Key.Z)
        {
            virtualKey = (uint)('A' + (key - Key.A));
            return true;
        }

        if (key is >= Key.D0 and <= Key.D9)
        {
            virtualKey = (uint)('0' + (key - Key.D0));
            return true;
        }

        if (key is >= Key.F1 and <= Key.F24)
        {
            virtualKey = (uint)(0x70 + (key - Key.F1));
            return true;
        }

        if (key is >= Key.NumPad0 and <= Key.NumPad9)
        {
            virtualKey = (uint)(0x60 + (key - Key.NumPad0));
            return true;
        }

        virtualKey = key switch
        {
            Key.Back => 0x08,
            Key.Tab => 0x09,
            Key.Return => 0x0D,
            Key.Pause => 0x13,
            Key.CapsLock => 0x14,
            Key.Escape => 0x1B,
            Key.Space => 0x20,
            Key.PageUp => 0x21,
            Key.PageDown => 0x22,
            Key.End => 0x23,
            Key.Home => 0x24,
            Key.Left => 0x25,
            Key.Up => 0x26,
            Key.Right => 0x27,
            Key.Down => 0x28,
            Key.PrintScreen => 0x2C,
            Key.Insert => 0x2D,
            Key.Delete => 0x2E,
            Key.Multiply => 0x6A,
            Key.Add => 0x6B,
            Key.Subtract => 0x6D,
            Key.Decimal => 0x6E,
            Key.Divide => 0x6F,
            Key.NumLock => 0x90,
            Key.Scroll => 0x91,
            Key.OemSemicolon => 0xBA,
            Key.OemPlus => 0xBB,
            Key.OemComma => 0xBC,
            Key.OemMinus => 0xBD,
            Key.OemPeriod => 0xBE,
            Key.OemQuestion => 0xBF,
            Key.OemTilde => 0xC0,
            Key.OemOpenBrackets => 0xDB,
            Key.OemPipe => 0xDC,
            Key.OemCloseBrackets => 0xDD,
            Key.OemQuotes => 0xDE,
            _ => 0,
        };
        return virtualKey != 0;
    }
}
