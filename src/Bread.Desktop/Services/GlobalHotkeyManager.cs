namespace Bread.Desktop.Services;

using System.ComponentModel;
using System.Runtime.InteropServices;
using Avalonia.Controls;
using Bread.Core.Settings;

/// <summary>Outcome of registering one configured global hotkey with Windows.</summary>
public sealed record HotkeyRegistrationResult(HotkeyAction Action, HotkeyGesture Gesture, bool Registered, string? Error);

/// <summary>
/// Registers system-wide hotkeys through <c>RegisterHotKey</c> and dispatches <c>WM_HOTKEY</c>
/// back to <see cref="Pressed"/>. The manager owns a hidden message-only window created on the
/// UI thread, so registration does not depend on the main window's chrome or WndProc hooks and
/// keeps working while the main window is hidden in the tray.
/// </summary>
public sealed class GlobalHotkeyManager : IDisposable
{
    private const int WmHotkey = 0x0312;
    private const uint ModNoRepeat = 0x4000;
    private const int FirstHotkeyId = 0x4200;
    private static readonly IntPtr HwndMessage = new(-3);

    private readonly IntPtr _windowHandle;
    private readonly string _className;
    private readonly WndProcDelegate _wndProc;
    private readonly Dictionary<int, HotkeyAction> _handlers = new();
    private bool _disposed;

    public GlobalHotkeyManager(TopLevel window)
    {
        ArgumentNullException.ThrowIfNull(window);
        _wndProc = WindowProc;
        _className = "BreadHotkeyWindow_" + Guid.NewGuid().ToString("N");

        var moduleHandle = GetModuleHandle(null);
        var windowClass = new WNDCLASSEX
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
            hInstance = moduleHandle,
            lpszClassName = _className,
        };
        if (RegisterClassEx(ref windowClass) == 0)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not register the hotkey window class.");
        }

        _windowHandle = CreateWindowEx(
            0,
            _className,
            string.Empty,
            0,
            0,
            0,
            0,
            0,
            HwndMessage,
            IntPtr.Zero,
            moduleHandle,
            IntPtr.Zero);
        if (_windowHandle == IntPtr.Zero)
        {
            var error = Marshal.GetLastWin32Error();
            UnregisterClass(_className, moduleHandle);
            throw new Win32Exception(error, "Could not create the hotkey message window.");
        }
    }

    /// <summary>Raised on the UI thread when a registered chord is pressed.</summary>
    public event EventHandler<HotkeyAction>? Pressed;

    public IReadOnlyList<HotkeyRegistrationResult> RegisterAll(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ObjectDisposedException.ThrowIf(_disposed, this);
        UnregisterAll();

        var results = new List<HotkeyRegistrationResult>();
        if (!settings.Hotkeys.Enabled)
        {
            return results;
        }

        foreach (var action in Enum.GetValues<HotkeyAction>())
        {
            if (!settings.Hotkeys.Bindings.TryGetValue(action.ToString(), out var text)
                || string.IsNullOrWhiteSpace(text)
                || !HotkeyGesture.TryParse(text, out var gesture))
            {
                continue;
            }

            var id = FirstHotkeyId + (int)action;
            var modifiers = (uint)gesture.Modifiers | ModNoRepeat;
            if (RegisterHotKey(_windowHandle, id, modifiers, gesture.VirtualKey))
            {
                _handlers[id] = action;
                results.Add(new HotkeyRegistrationResult(action, gesture, true, null));
            }
            else
            {
                var error = new Win32Exception(Marshal.GetLastWin32Error()).Message;
                results.Add(new HotkeyRegistrationResult(action, gesture, false, error));
            }
        }

        return results;
    }

    public void UnregisterAll()
    {
        if (_windowHandle == IntPtr.Zero)
        {
            return;
        }

        foreach (var id in _handlers.Keys.ToArray())
        {
            UnregisterHotKey(_windowHandle, id);
        }

        _handlers.Clear();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        UnregisterAll();
        if (_windowHandle != IntPtr.Zero)
        {
            DestroyWindow(_windowHandle);
            UnregisterClass(_className, GetModuleHandle(null));
        }
    }

    private IntPtr WindowProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == WmHotkey && _handlers.TryGetValue(wParam.ToInt32(), out var action))
        {
            Pressed?.Invoke(this, action);
            return IntPtr.Zero;
        }

        return DefWindowProc(hwnd, msg, wParam, lParam);
    }

    private delegate IntPtr WndProcDelegate(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEX
    {
        public uint cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern ushort RegisterClassEx(ref WNDCLASSEX windowClass);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterClass(string className, IntPtr instanceHandle);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowEx(
        uint extendedStyle,
        string className,
        string windowName,
        uint style,
        int x,
        int y,
        int width,
        int height,
        IntPtr parent,
        IntPtr menu,
        IntPtr instance,
        IntPtr param);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? moduleName);
}
