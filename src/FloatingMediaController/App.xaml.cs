using System.Diagnostics;
using System.Windows;
using FloatingMediaController.Infrastructure;
using FloatingMediaController.ViewModels;

namespace FloatingMediaController;

public partial class App : Application
{
    private Mutex? _singleInstance;
    private bool _ownsMutex;
    private MainViewModel? _viewModel;
    private SettingsService? _settings;
    private bool _errorShown;
    private EventWaitHandle? _activateSignal;
    private EventWaitHandle? _activateAck;
    private RegisteredWaitHandle? _activateWait;
    private ShellHost? _shell;
    private SettingsWindow? _settingsWindow;

    private const string MutexName = @"Local\FloatingMediaController.SingleInstance";
    private const string ActivateName = @"Local\FloatingMediaController.Activate";
    private const string AckName = @"Local\FloatingMediaController.ActivateAck";

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        if (!AcquireSingleInstance())
        {
            Shutdown();
            return;
        }

        ListenForActivation();

        DispatcherUnhandledException += (_, args) =>
        {
            Log.Error(args.Exception, "Unhandled UI exception");
            args.Handled = true;
            ShowErrorOnce(args.Exception);

            // An error before the widget ever became visible would leave an invisible process holding the
            // single-instance lock, so every later launch would silently exit. Quit instead.
            if (MainWindow is not { IsVisible: true })
            {
                Shutdown(1);
            }
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) => Log.Error(args.ExceptionObject as Exception, "Unhandled exception");
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            Log.Error(args.Exception, "Unobserved task exception");
            args.SetObserved();
        };

        try
        {
            _settings = SettingsService.Load();
            ThemeService.Apply(_settings.Current.Theme);
            _viewModel = new MainViewModel(_settings, Dispatcher);

            var window = new MainWindow(_viewModel, _settings);
            MainWindow = window;
            window.Show();
            Log.Info("Widget window shown");
            _viewModel.BackdropChanged += RecreateWindow;
            _viewModel.CloseRequested += () =>
            {
                if (_settings.Current.CloseToTray)
                {
                    HideToTray();
                    ExplainHidingOnce();
                }
                else
                {
                    ExitApp();
                }
            };
            _viewModel.ExitRequested += ExitApp;
            _viewModel.HideToTrayRequested += HideToTray;
            _viewModel.SettingsRequested += ShowSettings;

            // Global shortcut and the notification-area icon live on their own hidden window.
            try
            {
                _shell = new ShellHost();
                _shell.HotkeyPressed += OnHotkey;
                _shell.TrayOpenRequested += RestoreWidget;
                _shell.TrayExitRequested += ExitApp;
                _viewModel.AttachShell(_shell);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Global shortcut / tray host failed");
            }
        }
        catch (Exception ex)
        {
            // Never linger as an invisible process: report and exit (releases the single-instance lock).
            Log.Error(ex, "Start-up failed");
            ShowErrorOnce(ex);
            Shutdown(1);
            return;
        }

        await _viewModel.InitializeAsync();

        // Drop start-up pages once everything has settled; keeps the idle working set small.
        _ = Task.Delay(TimeSpan.FromSeconds(5)).ContinueWith(_ => MemoryTrimmer.Trim(), TaskScheduler.Default);
    }

    /// <summary>
    /// Takes the single-instance lock. If another copy holds it, asks that copy to show itself; if it does not
    /// answer (hung, or an older build stuck without a window), offers to end it and start fresh.
    /// </summary>
    private bool AcquireSingleInstance()
    {
        _singleInstance = new Mutex(true, MutexName, out _ownsMutex);
        if (_ownsMutex)
        {
            return true;
        }

        if (SignalExistingInstance())
        {
            Log.Info("Another instance is running; asked it to show its window");
            return false;
        }

        var others = Process.GetProcessesByName(Process.GetCurrentProcess().ProcessName)
            .Where(p => p.Id != Environment.ProcessId)
            .ToList();
        var where = string.Join("\n", others.Select(p => $"  PID {p.Id}: {TryGetPath(p)}"));
        Log.Info($"Another instance holds the lock but did not respond:\n{where}");

        var answer = MessageBox.Show(
            "Another copy of Floating Media Controller is already running but is not responding " +
            "(it may be an older version that failed to show its window).\n\n" +
            (where.Length > 0 ? where + "\n\n" : string.Empty) +
            "End it and start this one?",
            "Floating Media Controller",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes)
        {
            return false;
        }

        foreach (var p in others)
        {
            try
            {
                p.Kill();
                p.WaitForExit(3000);
            }
            catch (Exception ex)
            {
                Log.Error(ex, $"Could not end PID {p.Id}");
            }
        }

        try
        {
            _ownsMutex = _singleInstance.WaitOne(TimeSpan.FromSeconds(3));
        }
        catch (AbandonedMutexException)
        {
            // The killed process held it; we own it now.
            _ownsMutex = true;
        }

        if (!_ownsMutex)
        {
            MessageBox.Show("The other copy could not be closed. Please end it in Task Manager and try again.",
                "Floating Media Controller", MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        return _ownsMutex;
    }

    private static bool SignalExistingInstance()
    {
        try
        {
            if (!EventWaitHandle.TryOpenExisting(ActivateName, out var activate))
            {
                return false; // Older build without activation support.
            }

            using (activate)
            using (var ack = new EventWaitHandle(false, EventResetMode.AutoReset, AckName))
            {
                activate.Set();
                return ack.WaitOne(TimeSpan.FromSeconds(3));
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Signalling the running instance failed");
            return false;
        }
    }

    /// <summary>
    /// Window transparency (layered vs DWM backdrop) is fixed once a window exists, so a backdrop change swaps in
    /// a fresh window. The new one becomes MainWindow first, so closing the old one does not end the app.
    /// </summary>
    private void RecreateWindow()
    {
        if (_viewModel is null || _settings is null || MainWindow is not { } old)
        {
            return;
        }

        var replacement = new MainWindow(_viewModel, _settings);
        MainWindow = replacement;
        (old as MainWindow)?.AllowClose();
        old.Close(); // saves the position the new window restores
        replacement.Show();
        Log.Info($"Widget window recreated (acrylic={_settings.Current.AcrylicBackdrop})");
    }

    /// <summary>
    /// The global shortcut, by window state:
    /// on screen as the full panel -> minimise to the taskbar;
    /// minimised to the taskbar, hidden to the notification area -> bring it back;
    /// on screen but collapsed to its pill (the ˄ button, or idle) -> glow, without toggling anything.
    /// </summary>
    private void OnHotkey()
    {
        if (MainWindow is not MainWindow window || _viewModel is null)
        {
            return;
        }

        if (!window.IsVisible || window.IsMinimized)
        {
            Log.Info("Hotkey: restore");
            RestoreWidget();
        }
        else if (_viewModel.ShowPill)
        {
            Log.Info("Hotkey: glow (collapsed)");
            window.Glow();
        }
        else
        {
            Log.Info("Hotkey: minimize to taskbar");
            window.MinimizeToTaskbar();
        }
    }

    /// <summary>Shows the widget again from the taskbar, the notification area or a second launch.</summary>
    private void RestoreWidget()
    {
        if (MainWindow is not MainWindow window)
        {
            return;
        }

        window.Restore();
        _shell?.HideTrayIcon();
    }

    private void HideToTray()
    {
        if (MainWindow is not { } window)
        {
            return;
        }

        if (_shell is null)
        {
            // No notification area host: minimise to the taskbar instead of becoming unreachable.
            (window as MainWindow)?.MinimizeToTaskbar();
            return;
        }

        _settingsWindow?.Close();
        _shell.ShowTrayIcon();
        window.Hide();
        Log.Info("Widget hidden to the notification area");
    }

    /// <summary>The first time the close button hides the widget: where it went, and how to get it back or quit.</summary>
    private void ExplainHidingOnce()
    {
        if (_shell is null || _settings is null || _settings.Current.CloseHintShown)
        {
            return;
        }

        _settings.Current.CloseHintShown = true;
        _settings.Save();
        var back = _shell.RegisteredHotkey is { } key ? $"Press {key} or click this icon to bring it back." : "Click this icon to bring it back.";
        _shell.ShowTrayNote("Floating Media Controller is still running", back + " To quit, right-click the icon and choose Exit.");
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        (MainWindow as MainWindow)?.AllowClose(); // Windows is shutting down: don't hide instead of closing
        base.OnSessionEnding(e);
    }

    private void ExitApp()
    {
        _settingsWindow?.Close();
        (MainWindow as MainWindow)?.AllowClose();
        MainWindow?.Close(); // ShutdownMode=OnMainWindowClose
    }

    private void ShowSettings()
    {
        if (_viewModel is null)
        {
            return;
        }

        if (_settingsWindow is { } open)
        {
            open.Activate();
            return;
        }

        var settings = new SettingsWindow(_viewModel);
        if (MainWindow is { } widget)
        {
            settings.PlaceNear(widget);
        }

        settings.Closed += (_, _) => _settingsWindow = null;
        _settingsWindow = settings;
        settings.Show();
        settings.Activate();
    }

    private void ListenForActivation()
    {
        _activateSignal = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateName);
        _activateAck = new EventWaitHandle(false, EventResetMode.AutoReset, AckName);
        _activateWait = ThreadPool.RegisterWaitForSingleObject(_activateSignal, (_, _) =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (MainWindow is null)
                {
                    return;
                }

                RestoreWidget();
                _activateAck?.Set();
            });
        }, null, Timeout.Infinite, executeOnlyOnce: false);
    }

    private static string TryGetPath(Process p)
    {
        try
        {
            return p.MainModule?.FileName ?? "?";
        }
        catch
        {
            return "?";
        }
    }

    private void ShowErrorOnce(Exception ex)
    {
        if (_errorShown)
        {
            return;
        }

        _errorShown = true;
        var root = ex;
        while (root.InnerException is not null)
        {
            root = root.InnerException;
        }

        MessageBox.Show(
            $"Floating Media Controller hit an error:\n\n{root.GetType().Name}: {root.Message}\n\n" +
            $"Full details are in:\n{Path.Combine(SettingsService.DataDirectory, "app.log")}",
            "Floating Media Controller",
            MessageBoxButton.OK,
            MessageBoxImage.Warning);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _activateWait?.Unregister(null);
        _activateSignal?.Dispose();
        _activateAck?.Dispose();
        _shell?.Dispose();
        _viewModel?.Dispose();
        _settings?.Save();

        if (_singleInstance is not null)
        {
            if (_ownsMutex)
            {
                try
                {
                    _singleInstance.ReleaseMutex();
                }
                catch (ApplicationException)
                {
                    // Not owned by this thread.
                }
            }

            _singleInstance.Dispose();
        }

        base.OnExit(e);
    }
}
