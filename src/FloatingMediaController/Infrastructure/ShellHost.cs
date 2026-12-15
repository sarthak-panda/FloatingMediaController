using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace FloatingMediaController.Infrastructure;

/// <summary>
/// A hidden window that owns the global hotkey and the (optional) notification-area icon. It lives for the whole
/// process, independent of the widget window, which is recreated when the backdrop changes.
/// </summary>
public sealed class ShellHost : IDisposable
{
    private const int WM_HOTKEY = 0x0312;
    private const int WM_TRAY = 0x8000 + 0x51; // WM_APP + n
    private const int WM_LBUTTONUP = 0x0202;
    private const int WM_RBUTTONUP = 0x0205;
    private const int WM_CONTEXTMENU = 0x007B;
    private const int HotkeyId = 0x4D43; // "MC"
    private const uint MOD_NOREPEAT = 0x4000;
    private const int ERROR_HOTKEY_ALREADY_REGISTERED = 1409;

    private const uint NIM_ADD = 0, NIM_MODIFY = 1, NIM_DELETE = 2, NIM_SETVERSION = 4;
    private const uint NIF_MESSAGE = 0x1, NIF_ICON = 0x2, NIF_TIP = 0x4, NIF_INFO = 0x10;
    private const uint MenuOpen = 1, MenuExit = 2;

    private readonly HwndSource _source;
    private readonly uint _taskbarCreated;
    private Hotkey? _registered;
    private bool _trayVisible;
    private IntPtr _trayIcon;

    public ShellHost()
    {
        // An invisible popup (not message-only): it can become the foreground window, which the tray menu needs.
        var parameters = new HwndSourceParameters("FloatingMediaController.ShellHost")
        {
            WindowStyle = unchecked((int)0x80000000), // WS_POPUP, never shown
            Width = 0,
            Height = 0,
            ExtendedWindowStyle = 0x80, // WS_EX_TOOLWINDOW
        };
        _source = new HwndSource(parameters);
        _source.AddHook(WndProc);
        _taskbarCreated = RegisterWindowMessage("TaskbarCreated");
    }

    public event Action? HotkeyPressed;

    public event Action? TrayOpenRequested;

    public event Action? TrayExitRequested;

    public Hotkey? RegisteredHotkey => _registered;

    /// <summary>
    /// Registers <paramref name="hotkey"/> in place of the current one (null clears it). On failure the previous
    /// hotkey stays registered and the reason is returned.
    /// </summary>
    public string? SetHotkey(Hotkey? hotkey)
    {
        if (hotkey is { } wanted && wanted.Validate() is { } invalid)
        {
            return invalid;
        }

        var previous = _registered;
        if (previous is not null)
        {
            UnregisterHotKey(_source.Handle, HotkeyId);
            _registered = null;
        }

        if (hotkey is not { } key)
        {
            return null;
        }

        if (RegisterHotKey(_source.Handle, HotkeyId, key.NativeModifiers | MOD_NOREPEAT, key.VirtualKey))
        {
            _registered = key;
            Log.Info($"Global hotkey registered: {key}");
            return null;
        }

        var error = Marshal.GetLastWin32Error();
        var reason = error == ERROR_HOTKEY_ALREADY_REGISTERED
            ? $"{key} is already used by another app or by Windows. Pick another shortcut."
            : $"Windows refused {key}: {new Win32Exception(error).Message}";
        Log.Info($"Global hotkey {key} not registered ({error})");

        if (previous is { } old && RegisterHotKey(_source.Handle, HotkeyId, old.NativeModifiers | MOD_NOREPEAT, old.VirtualKey))
        {
            _registered = old;
        }

        return reason;
    }

    public bool IsTrayIconVisible => _trayVisible;

    public void ShowTrayIcon()
    {
        if (_trayVisible)
        {
            return;
        }

        if (_trayIcon == IntPtr.Zero)
        {
            _trayIcon = LoadAppIcon();
        }

        var data = NewData();
        data.uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP;
        data.uCallbackMessage = WM_TRAY;
        data.hIcon = _trayIcon;
        data.szTip = "Floating Media Controller — click to show";
        _trayVisible = Shell_NotifyIcon(NIM_ADD, ref data);
        if (_trayVisible)
        {
            data.uVersion = 4; // NOTIFYICON_VERSION_4
            Shell_NotifyIcon(NIM_SETVERSION, ref data);
        }
    }

    /// <summary>Shows a Windows notification from the notification-area icon (which must be visible).</summary>
    public void ShowTrayNote(string title, string text)
    {
        if (!_trayVisible)
        {
            return;
        }

        var data = NewData();
        data.uFlags = NIF_INFO;
        data.szInfoTitle = title;
        data.szInfo = text;
        data.dwInfoFlags = 0x1 | 0x10; // NIIF_INFO | NIIF_NOSOUND
        Shell_NotifyIcon(NIM_MODIFY, ref data);
    }

    public void HideTrayIcon()
    {
        if (!_trayVisible)
        {
            return;
        }

        var data = NewData();
        Shell_NotifyIcon(NIM_DELETE, ref data);
        _trayVisible = false;
    }

    private NOTIFYICONDATA NewData() => new()
    {
        cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATA>(),
        hWnd = _source.Handle,
        uID = 1,
        szTip = string.Empty,
        szInfo = string.Empty,
        szInfoTitle = string.Empty,
    };

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_HOTKEY && wParam.ToInt32() == HotkeyId)
        {
            handled = true;
            HotkeyPressed?.Invoke();
        }
        else if (msg == WM_TRAY)
        {
            // NOTIFYICON_VERSION_4: the event is in the low word of lParam.
            var evt = lParam.ToInt64() & 0xFFFF;
            if (evt == WM_LBUTTONUP)
            {
                TrayOpenRequested?.Invoke();
            }
            else if (evt is WM_RBUTTONUP or WM_CONTEXTMENU)
            {
                ShowTrayMenu();
            }

            handled = true;
        }
        else if (msg == _taskbarCreated && _trayVisible)
        {
            // Explorer restarted: the icon is gone, add it again.
            _trayVisible = false;
            ShowTrayIcon();
        }

        return IntPtr.Zero;
    }

    private void ShowTrayMenu()
    {
        var menu = CreatePopupMenu();
        try
        {
            AppendMenu(menu, 0, MenuOpen, "Show widget");
            AppendMenu(menu, 0x800, 0, null); // MF_SEPARATOR
            AppendMenu(menu, 0, MenuExit, "Exit");
            GetCursorPos(out var pt);
            SetForegroundWindow(_source.Handle); // otherwise the menu does not close when clicking elsewhere
            var command = TrackPopupMenuEx(menu, 0x100 /* TPM_RETURNCMD */ | 0x20 /* TPM_BOTTOMALIGN */, pt.X, pt.Y, _source.Handle, IntPtr.Zero);
            if (command == MenuOpen)
            {
                TrayOpenRequested?.Invoke();
            }
            else if (command == MenuExit)
            {
                TrayExitRequested?.Invoke();
            }
        }
        finally
        {
            DestroyMenu(menu);
        }
    }

    private static IntPtr LoadAppIcon()
    {
        var exe = Environment.ProcessPath;
        if (exe is null)
        {
            return IntPtr.Zero;
        }

        var info = new Interop.NativeMethods.SHFILEINFO();
        Interop.NativeMethods.SHGetFileInfo(exe, 0, ref info, (uint)Marshal.SizeOf<Interop.NativeMethods.SHFILEINFO>(),
            Interop.NativeMethods.SHGFI_ICON | 0x1 /* SHGFI_SMALLICON */);
        return info.hIcon;
    }

    public void Dispose()
    {
        if (_registered is not null)
        {
            UnregisterHotKey(_source.Handle, HotkeyId);
            _registered = null;
        }

        HideTrayIcon();
        if (_trayIcon != IntPtr.Zero)
        {
            Interop.NativeMethods.DestroyIcon(_trayIcon);
            _trayIcon = IntPtr.Zero;
        }

        _source.Dispose();
    }

    // ---------------------------------------------------------------- interop

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATA
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;
        public uint uVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    [DllImport("shell32.dll", EntryPoint = "Shell_NotifyIconW", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIcon(uint dwMessage, ref NOTIFYICONDATA lpData);

    [DllImport("user32.dll", EntryPoint = "RegisterWindowMessageW", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string lpString);

    [DllImport("user32.dll")]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", EntryPoint = "AppendMenuW", CharSet = CharSet.Unicode)]
    private static extern bool AppendMenu(IntPtr hMenu, uint uFlags, uint uIDNewItem, string? lpNewItem);

    [DllImport("user32.dll")]
    private static extern uint TrackPopupMenuEx(IntPtr hMenu, uint uFlags, int x, int y, IntPtr hwnd, IntPtr lptpm);

    [DllImport("user32.dll")]
    private static extern bool DestroyMenu(IntPtr hMenu);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);
}
