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
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) => Log.Error(args.ExceptionObject as Exception, "Unhandled exception");
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            Log.Error(args.Exception, "Unobserved task exception");
            args.SetObserved();
        };

        _settings = SettingsService.Load();
        _viewModel = new MainViewModel(_settings, Dispatcher);

        var window = new MainWindow(_viewModel, _settings);
        MainWindow = window;
        window.Show();

        await _viewModel.InitializeAsync();

        // Drop start-up pages once everything has settled; keeps the idle working set small.
        _ = Task.Delay(TimeSpan.FromSeconds(5)).ContinueWith(_ => MemoryTrimmer.Trim(), TaskScheduler.Default);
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
