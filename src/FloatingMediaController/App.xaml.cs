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

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _singleInstance = new Mutex(true, @"Local\FloatingMediaController.SingleInstance", out _ownsMutex);
        if (!_ownsMutex)
        {
            // Another widget is already running (and owns the bridge port).
            Shutdown();
            return;
        }

        DispatcherUnhandledException += (_, args) =>
        {
            Log.Error(args.Exception, "Unhandled UI exception");
            args.Handled = true;
            ShowErrorOnce(args.Exception);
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
            _viewModel = new MainViewModel(_settings, Dispatcher);

            var window = new MainWindow(_viewModel, _settings);
            MainWindow = window;
            window.Show();
            Log.Info("Widget window shown");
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
