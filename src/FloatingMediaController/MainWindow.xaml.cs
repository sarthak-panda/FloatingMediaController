using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using FloatingMediaController.Infrastructure;
using FloatingMediaController.Interop;
using FloatingMediaController.ViewModels;

namespace FloatingMediaController;

public partial class MainWindow : Window
{
    private const int WheelStep = 5;
    private const int NominalWidthDip = 368;

    private readonly MainViewModel _viewModel;
    private readonly SettingsService _settings;
    private IntPtr _hwnd;

    private readonly bool _acrylic;

    public MainWindow(MainViewModel viewModel, SettingsService settings)
    {
        InitializeComponent();
        _viewModel = viewModel;
        _settings = settings;
        _acrylic = settings.Current.AcrylicBackdrop && Backdrop.IsSupported;
        if (_acrylic)
        {
            UseAcrylicLayout();
        }

        DataContext = viewModel;
        SourceInitialized += OnSourceInitialized;
        StateChanged += OnStateChanged;
        Closing += (_, _) => SavePosition();
    }

    /// <summary>The widget normally has no taskbar button; while minimized it gets one so it can be restored.</summary>
    private void SetTaskbarButton(bool visible)
    {
        var style = NativeMethods.GetExStyle(_hwnd);
        style = visible
            ? (style & ~NativeMethods.WS_EX_TOOLWINDOW) | NativeMethods.WS_EX_APPWINDOW
            : (style | NativeMethods.WS_EX_TOOLWINDOW) & ~NativeMethods.WS_EX_APPWINDOW;
        NativeMethods.SetExStyle(_hwnd, style);
        ShowInTaskbar = visible;
    }

    private void MinimizeToTaskbar_Click(object sender, RoutedEventArgs e)
    {
        SavePosition();
        SetTaskbarButton(true);
        WindowState = WindowState.Minimized;
    }

    private void OnStateChanged(object? sender, EventArgs e)
    {
        if (WindowState == WindowState.Normal && ShowInTaskbar)
        {
            SetTaskbarButton(false); // restored from the taskbar: back to a plain widget
            Activate();
        }
    }

    /// <summary>
    /// Acrylic mode: an ordinary (non-layered) window, so DWM can blur what is behind it. DWM then also draws the
    /// rounded corners, hairline border and shadow, so the WPF-drawn ones step aside.
    /// </summary>
    private void UseAcrylicLayout()
    {
        AllowsTransparency = false;
        WindowStyle = WindowStyle.SingleBorderWindow;
        System.Windows.Shell.WindowChrome.SetWindowChrome(this, new System.Windows.Shell.WindowChrome
        {
            CaptionHeight = 0,
            GlassFrameThickness = new Thickness(-1),
            ResizeBorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(0),
            UseAeroCaptionButtons = false,
        });

        RootGrid.Margin = new Thickness(0);
        var tint = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x55, 0x18, 0x18, 0x1B));
        tint.Freeze();
        foreach (var plate in new[] { PanelPlate, PillPlate })
        {
            plate.Effect = null;
            plate.Background = tint;
            plate.CornerRadius = new CornerRadius(0);
        }

        foreach (var frame in new[] { PanelFrame, PillFrame })
        {
            frame.BorderThickness = new Thickness(0);
            frame.CornerRadius = new CornerRadius(0);
        }
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        _hwnd = new WindowInteropHelper(this).Handle;
        if (_acrylic)
        {
            Backdrop.Apply(_hwnd);
        }

        // True widget: no taskbar button, no Alt+Tab entry.
        var style = NativeMethods.GetExStyle(_hwnd);
        style |= NativeMethods.WS_EX_TOOLWINDOW;
        style &= ~NativeMethods.WS_EX_APPWINDOW;
        NativeMethods.SetExStyle(_hwnd, style);

        RestorePosition();
    }

    /// <summary>Restores the saved position (physical pixels), clamped to a monitor that still exists.</summary>
    private void RestorePosition()
    {
        var saved = _settings.Current;
        var dpi = Math.Max(96u, NativeMethods.GetDpiForWindow(_hwnd));
        var width = (int)(NominalWidthDip * dpi / 96.0);
        const int probeHeight = 60;

        int x, y;
        var probe = new NativeMethods.RECT();
        var monitor = IntPtr.Zero;
        if (saved.WindowX is int sx && saved.WindowY is int sy)
        {
            probe = new NativeMethods.RECT { Left = sx, Top = sy, Right = sx + width, Bottom = sy + probeHeight };
            monitor = NativeMethods.MonitorFromRect(ref probe, NativeMethods.MONITOR_DEFAULTTONULL);
        }

        if (monitor != IntPtr.Zero && TryGetWorkArea(monitor, out var work))
        {
            x = Math.Clamp(probe.Left, work.Left, Math.Max(work.Left, work.Right - width));
            y = Math.Clamp(probe.Top, work.Top, Math.Max(work.Top, work.Bottom - probeHeight));
        }
        else
        {
            // First run, or the saved monitor is gone: top-right of the primary work area.
            var origin = new NativeMethods.RECT { Left = 0, Top = 0, Right = 1, Bottom = 1 };
            var primary = NativeMethods.MonitorFromRect(ref origin, NativeMethods.MONITOR_DEFAULTTOPRIMARY);
            if (!TryGetWorkArea(primary, out work))
            {
                return;
            }

            x = work.Right - width - 16;
            y = work.Top + 16;
        }

        NativeMethods.SetWindowPos(_hwnd, IntPtr.Zero, x, y, 0, 0,
            NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE);
    }

    private static bool TryGetWorkArea(IntPtr monitor, out NativeMethods.RECT work)
    {
        var info = new NativeMethods.MONITORINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.MONITORINFO>() };
        if (monitor != IntPtr.Zero && NativeMethods.GetMonitorInfo(monitor, ref info))
        {
            work = info.rcWork;
            return true;
        }

        work = default;
        return false;
    }

    private void SavePosition()
    {
        if (_hwnd == IntPtr.Zero || !NativeMethods.GetWindowRect(_hwnd, out var rect))
        {
            return;
        }

        _settings.Current.WindowX = rect.Left;
        _settings.Current.WindowY = rect.Top;
        _settings.Save();
    }

    /// <summary>Drag the widget from any empty area.</summary>
    private void DragSurface_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState != MouseButtonState.Pressed)
        {
            return;
        }

        if (e.ClickCount == 2 && _viewModel.ShowExpand)
        {
            _viewModel.IsCollapsed = false;
            return;
        }

        try
        {
            DragMove();
        }
        catch (InvalidOperationException)
        {
            // Mouse released before the drag began.
        }

        SavePosition();
    }

    /// <summary>The header gear opens the same menu as a right-click (Start with Windows, …).</summary>
    private void Settings_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement button && FindResource("WidgetMenu") is System.Windows.Controls.ContextMenu menu)
        {
            menu.DataContext = DataContext;
            menu.PlacementTarget = button;
            menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
            menu.IsOpen = true;
        }
    }

    // Seeking: hold the position while the bar is pressed or dragged, send it once on release.
    // Slider (IsMoveToPointEnabled) marks a click on the track as handled in its own class handler,
    // which runs before XAML-attached handlers, so these must be registered with handledEventsToo.
    private void Progress_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Slider slider && slider.Tag is null)
        {
            slider.Tag = "seek-hooks";
            slider.AddHandler(PreviewMouseLeftButtonDownEvent, new MouseButtonEventHandler(Progress_PreviewMouseLeftButtonDown), handledEventsToo: true);
            slider.AddHandler(PreviewMouseLeftButtonUpEvent, new MouseButtonEventHandler(Progress_PreviewMouseLeftButtonUp), handledEventsToo: true);
            slider.AddHandler(LostMouseCaptureEvent, new MouseEventHandler(Progress_LostMouseCapture), handledEventsToo: true);
        }
    }

    private void Progress_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: SessionViewModel session })
        {
            session.BeginSeek();
        }
    }

    private void Progress_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is System.Windows.Controls.Slider { DataContext: SessionViewModel session } slider)
        {
            session.CommitSeek(slider.Value);
        }
    }

    private void Progress_LostMouseCapture(object sender, MouseEventArgs e)
    {
        // Drag released outside the bar: still commit where the thumb was left.
        if (sender is System.Windows.Controls.Slider { DataContext: SessionViewModel session } slider &&
            Mouse.LeftButton == MouseButtonState.Released)
        {
            session.CommitSeek(slider.Value);
        }
    }

    /// <summary>Mouse wheel anywhere over a row nudges that row's volume by 5%.</summary>
    private void Row_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: SessionViewModel session } && session.HasVolume)
        {
            session.NudgeVolume(e.Delta > 0 ? WheelStep : -WheelStep);
            e.Handled = true;
        }
    }
}
