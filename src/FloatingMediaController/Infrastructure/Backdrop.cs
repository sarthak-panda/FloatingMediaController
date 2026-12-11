using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace FloatingMediaController.Infrastructure;

/// <summary>
/// Real Windows 11 acrylic behind the widget. DWM system backdrops never show through a layered
/// (<c>AllowsTransparency</c>) window, so in this mode the window is an ordinary one whose frame is extended
/// over the whole client area, with WPF drawing on a transparent surface and DWM providing blur, rounded
/// corners, border and shadow.
/// </summary>
internal static class Backdrop
{
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWA_SYSTEMBACKDROP_TYPE = 38;
    private const int DWMWCP_ROUND = 2;
    private const int DWMSBT_TRANSIENTWINDOW = 3; // acrylic, as used by flyouts and menus

    /// <summary>System backdrops arrived in Windows 11 22H2 (build 22621).</summary>
    public static bool IsSupported => Environment.OSVersion.Version.Build >= 22621;

    /// <summary>Applies the backdrop to a non-layered window. Returns false if DWM refused it.</summary>
    public static bool Apply(IntPtr hwnd)
    {
        if (HwndSource.FromHwnd(hwnd) is { CompositionTarget: { } target })
        {
            target.BackgroundColor = Colors.Transparent;
        }

        // With the frame extended over the client area DWM would draw the caption buttons there; the widget has
        // its own, so drop the system menu (which is what brings the close button).
        var style = GetWindowLongPtr(hwnd, GWL_STYLE).ToInt64();
        SetWindowLongPtr(hwnd, GWL_STYLE, new IntPtr(style & ~(WS_SYSMENU | WS_MINIMIZEBOX | WS_MAXIMIZEBOX)));

        var margins = new Margins { Left = -1, Right = -1, Top = -1, Bottom = -1 };
        var extended = DwmExtendFrameIntoClientArea(hwnd, ref margins);

        SetDarkMode(hwnd, !ThemeService.Current.IsLight);
        var corners = DWMWCP_ROUND;
        DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref corners, sizeof(int));
        var type = DWMSBT_TRANSIENTWINDOW;
        var backdrop = DwmSetWindowAttribute(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, ref type, sizeof(int));

        Log.Info($"Acrylic backdrop: extend=0x{extended:X8} backdrop=0x{backdrop:X8}");
        return extended >= 0 && backdrop >= 0;
    }

    /// <summary>Dark or light acrylic, to match the colour theme.</summary>
    public static void SetDarkMode(IntPtr hwnd, bool dark)
    {
        var value = dark ? 1 : 0;
        DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref value, sizeof(int));
    }

    /// <summary>The backdrop type DWM reports for the window (3 = acrylic), or -1.</summary>
    public static int Query(IntPtr hwnd) =>
        DwmGetWindowAttribute(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, out var value, sizeof(int)) >= 0 ? value : -1;

    private const int GWL_STYLE = -16;
    private const long WS_SYSMENU = 0x00080000;
    private const long WS_MINIMIZEBOX = 0x00020000;
    private const long WS_MAXIMIZEBOX = 0x00010000;

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hwnd, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr hwnd, int index, IntPtr value);

    [StructLayout(LayoutKind.Sequential)]
    private struct Margins
    {
        public int Left, Right, Top, Bottom;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref Margins margins);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out int value, int size);
}
