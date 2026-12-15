using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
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
        if (_acrylic)
        {
            ThemeService.Applied += OnThemeApplied;
            Closed += (_, _) => ThemeService.Applied -= OnThemeApplied;
        }

        SourceInitialized += OnSourceInitialized;
        StateChanged += OnStateChanged;
        Closing += OnClosing;
    }

    private bool _allowClose;

    /// <summary>The next Close really closes the window (the app exits, or replaces the window).</summary>
    public void AllowClose() => _allowClose = true;

    /// <summary>
    /// Closing from outside the widget (the ✕ on its taskbar preview, Alt+F4) does what the widget's own close
    /// button does: hide to the notification area, unless that setting is off.
    /// </summary>
    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        SavePosition();
        if (!_allowClose && _viewModel.CloseToTray)
        {
            e.Cancel = true;
            Dispatcher.BeginInvoke(() => _viewModel.CloseCommand.Execute(null));
        }
    }

    /// <summary>The widget normally has no taskbar button; while minimized it gets one so it can be restored.</summary>
    /// <summary>
    /// Gives the widget a taskbar button (while minimized) or takes it away again, through the shell's taskbar
    /// list. Not through <see cref="Window.ShowInTaskbar"/>, nor by hiding and re-showing the window so the
    /// taskbar notices a style change: WPF applies both by hiding and re-showing the window a moment later,
    /// which raced the minimize and left the widget back on screen, or hidden with no button at all.
    /// </summary>
    private void SetTaskbarButton(bool visible)
    {
        var style = NativeMethods.GetExStyle(_hwnd);
        style = visible
            ? (style & ~NativeMethods.WS_EX_TOOLWINDOW) | NativeMethods.WS_EX_APPWINDOW
            : (style | NativeMethods.WS_EX_TOOLWINDOW) & ~NativeMethods.WS_EX_APPWINDOW;
        NativeMethods.SetExStyle(_hwnd, style);
        Taskbar.Set(_hwnd, visible);
        _inTaskbar = visible;
    }

    private bool _inTaskbar;

    private void MinimizeToTaskbar_Click(object sender, RoutedEventArgs e) => MinimizeToTaskbar();

    /// <summary>Minimizes to a taskbar button (the widget normally has none); clicking it restores the widget.</summary>
    public void MinimizeToTaskbar()
    {
        if (_hwnd == IntPtr.Zero || NativeMethods.IsIconic(_hwnd))
        {
            return;
        }

        SavePosition();
        SetTaskbarButton(true);
        WindowState = WindowState.Minimized;
    }

    /// <summary>Minimized, by the window's real state (WPF's <see cref="Window.WindowState"/> can lag behind it).</summary>
    public bool IsMinimized => _hwnd != IntPtr.Zero ? NativeMethods.IsIconic(_hwnd) : WindowState == WindowState.Minimized;

    /// <summary>Brings the widget back from the taskbar, the notification area or wherever it was hidden.</summary>
    public void Restore()
    {
        Show();
        if (_hwnd != IntPtr.Zero && NativeMethods.IsIconic(_hwnd))
        {
            NativeMethods.ShowWindow(_hwnd, NativeMethods.SW_RESTORE);
        }

        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        if (_inTaskbar)
        {
            LeaveTaskbarSoon();
        }

        Activate();
    }

    /// <summary>Drops the taskbar button again once the window has finished restoring.</summary>
    private void LeaveTaskbarSoon()
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            if (!_inTaskbar || IsMinimized)
            {
                return;
            }

            SetTaskbarButton(false);
        });
    }

    /// <summary>
    /// Briefly pulses an accent glow around the widget and raises it above other windows without taking focus:
    /// "here it is", for when the hotkey is pressed while the widget is already on screen (e.g. collapsed to its pill).
    /// </summary>
    public void Glow()
    {
        var accent = ThemeService.Current.Accent;
        foreach (var shadow in new[] { PanelGlowShadow, PillGlowShadow })
        {
            shadow.Color = accent;
        }

        if (_hwnd != IntPtr.Zero && !_viewModel.IsPinned)
        {
            // Bring it up without activating, then let it fall back into the normal z-order.
            NativeMethods.SetWindowPos(_hwnd, new IntPtr(-1), 0, 0, 0, 0, NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOACTIVATE);
            NativeMethods.SetWindowPos(_hwnd, new IntPtr(-2), 0, 0, 0, 0, NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOACTIVATE);
        }

        var pulse = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromMilliseconds(1400), FillBehavior = FillBehavior.Stop };
        pulse.KeyFrames.Add(new EasingDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(180))));
        pulse.KeyFrames.Add(new EasingDoubleKeyFrame(0.25, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(520))));
        pulse.KeyFrames.Add(new EasingDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(760))));
        pulse.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(1400))));
        PanelGlow.BeginAnimation(OpacityProperty, pulse);
        PillGlow.BeginAnimation(OpacityProperty, pulse);
    }

    private void OnThemeApplied(ThemeDefinition theme)
    {
        if (_hwnd != IntPtr.Zero)
        {
            Backdrop.SetDarkMode(_hwnd, !theme.IsLight);
        }
    }

    private void OnStateChanged(object? sender, EventArgs e)
    {
        if (WindowState == WindowState.Normal && _inTaskbar)
        {
            // Restored from the taskbar button: back to a plain widget with no button.
            LeaveTaskbarSoon();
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
        foreach (var plate in new[] { PanelPlate, PillPlate })
        {
            plate.Effect = null;
            plate.SetResourceReference(System.Windows.Controls.Border.BackgroundProperty, "AcrylicTintBrush"); // follows the theme
            plate.CornerRadius = new CornerRadius(0);
        }

        foreach (var glow in new[] { PanelGlow, PillGlow })
        {
            glow.CornerRadius = new CornerRadius(0);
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
        // A minimized window reports a place far off screen: keep the one saved when it was minimized.
        if (_hwnd == IntPtr.Zero || NativeMethods.IsIconic(_hwnd) || !NativeMethods.GetWindowRect(_hwnd, out var rect))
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

    /// <summary>The header gear opens the settings panel (right-click still opens the quick menu).</summary>
    private void Settings_Click(object sender, RoutedEventArgs e) => _viewModel.OpenSettingsCommand.Execute(null);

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

    /// <summary>Mouse wheel over the Windows output row nudges the Windows volume by 5%.</summary>
    private void OutputRow_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_viewModel.HasOutput)
        {
            _viewModel.MasterVolume += e.Delta > 0 ? WheelStep : -WheelStep;
            e.Handled = true;
        }
    }

    /// <summary>The output device's name: choose what everything plays on.</summary>
    private void OutputDevice_Click(object sender, RoutedEventArgs e) =>
        OpenDeviceMenu((FrameworkElement)sender, "Play everything on", null, _viewModel.CurrentDeviceId, id => _viewModel.ChooseDefaultDevice(id!));

    /// <summary>A row's device button: choose what this app plays on.</summary>
    private void RowDevice_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: SessionViewModel session } button)
        {
            OpenDeviceMenu(button, session.OutputOwner, "Windows default", _viewModel.DeviceOf(session), id => _viewModel.ChooseDevice(session, id));
        }
    }

    private void OpenDeviceMenu(FrameworkElement anchor, string title, string? defaultEntry, string? current, Action<string?> choose)
    {
        var menu = new System.Windows.Controls.ContextMenu { PlacementTarget = anchor, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        menu.Items.Add(new System.Windows.Controls.MenuItem { Header = title, IsEnabled = false });
        menu.Items.Add(new System.Windows.Controls.Separator());
        if (defaultEntry is not null)
        {
            Add(defaultEntry, null);
        }

        foreach (var device in _viewModel.OutputDevices)
        {
            Add(device.Name, device.Id);
        }

        menu.Items.Add(new System.Windows.Controls.Separator());
        var settings = new System.Windows.Controls.MenuItem { Header = "Windows sound settings…" };
        settings.Click += (_, _) => _viewModel.OpenSoundSettings();
        menu.Items.Add(settings);
        menu.IsOpen = true;

        void Add(string name, string? id)
        {
            // A text block, or WPF would read an underscore in a device's name as a shortcut key.
            var item = new System.Windows.Controls.MenuItem { Header = new System.Windows.Controls.TextBlock { Text = name }, IsChecked = id == current };
            System.Windows.Automation.AutomationProperties.SetName(item, name);
            item.Click += (_, _) => choose(id);
            menu.Items.Add(item);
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
