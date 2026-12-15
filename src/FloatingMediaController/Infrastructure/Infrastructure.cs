using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Windows.Input;
using FloatingMediaController.Interop;
using Microsoft.Win32;

namespace FloatingMediaController.Infrastructure;

/// <summary>Tiny size-capped file logger in %LOCALAPPDATA%\FloatingMediaController\app.log.</summary>
internal static class Log
{
    private static readonly object Gate = new();
    private const long MaxBytes = 512 * 1024;

    public static void Info(string message) => Write("INFO", message);

    public static void Error(Exception? ex, string? context = null) =>
        Write("ERROR", context is null ? ex?.ToString() ?? "(null)" : $"{context}: {ex}");

    private static void Write(string level, string message)
    {
        Debug.WriteLine($"[{level}] {message}");
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(SettingsService.DataDirectory);
                var path = Path.Combine(SettingsService.DataDirectory, "app.log");
                var info = new FileInfo(path);
                if (info.Exists && info.Length > MaxBytes)
                {
                    info.Delete();
                }

                File.AppendAllText(path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{level}] {message}{Environment.NewLine}");
            }
        }
        catch
        {
            // Logging must never take the app down.
        }
    }
}

public sealed class AppSettings
{
    /// <summary>Window left edge in physical (device) pixels.</summary>
    public int? WindowX { get; set; }

    /// <summary>Window top edge in physical (device) pixels.</summary>
    public int? WindowY { get; set; }

    public bool IsPinned { get; set; } = true;

    public bool IsCollapsed { get; set; }

    public int BridgePort { get; set; } = 47321;

    /// <summary>Real DWM acrylic behind the widget (Windows 11 22H2+) instead of the translucent tint.</summary>
    public bool AcrylicBackdrop { get; set; }

    /// <summary>Colour theme name (see <see cref="ThemeService.All"/>).</summary>
    public string Theme { get; set; } = ThemeService.DefaultTheme;

    /// <summary>Opacity of the whole widget, 0.3–1.</summary>
    public double Opacity { get; set; } = 1.0;

    /// <summary>Show album art / video thumbnails; when off, rows show the source's own icon (site or app).</summary>
    public bool ShowThumbnails { get; set; } = true;

    /// <summary>
    /// Also list apps that play audio without media controls: WSL and virtual machines, call apps (Teams, Zoom,
    /// Discord…) and anything else, while they are actually making sound.
    /// </summary>
    public bool ShowOtherApps { get; set; } = true;

    /// <summary>Global shortcut ("Ctrl+Alt+M"); empty for none.</summary>
    public string Hotkey { get; set; } = FloatingMediaController.Infrastructure.Hotkey.Default;

    /// <summary>
    /// The close button hides the widget to the notification area instead of exiting, so the global shortcut can
    /// bring it back: once the app has exited, nothing is left to hear the shortcut.
    /// </summary>
    public bool CloseToTray { get; set; } = true;

    /// <summary>The "still running" note was shown the first time the close button hid the widget.</summary>
    public bool CloseHintShown { get; set; }

    /// <summary>0: written before <see cref="CloseToTray"/> became the default.</summary>
    public int SettingsVersion { get; set; }

    /// <summary>
    /// Brings settings from an older version up to date. Those files say CloseToTray = false because that was the
    /// default, not because anyone chose it, so it is switched once; turning it off afterwards sticks.
    /// </summary>
    internal void Upgrade()
    {
        if (SettingsVersion < 1)
        {
            CloseToTray = true;
            SettingsVersion = 1;
        }
    }
}

public sealed class SettingsService
{
    public static string DataDirectory { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FloatingMediaController");

    private static string FilePath => Path.Combine(DataDirectory, "settings.json");

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public AppSettings Current { get; private set; } = new();

    public static SettingsService Load()
    {
        var service = new SettingsService();
        try
        {
            if (File.Exists(FilePath))
            {
                service.Current = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new AppSettings();
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Settings load failed; using defaults");
        }

        if (service.Current.BridgePort is < 1024 or > 65535)
        {
            service.Current.BridgePort = 47321;
        }

        if (double.IsNaN(service.Current.Opacity) || service.Current.Opacity is < 0.3 or > 1)
        {
            service.Current.Opacity = Math.Clamp(double.IsNaN(service.Current.Opacity) ? 1 : service.Current.Opacity, 0.3, 1);
        }

        service.Current.Upgrade();
        service.Current.Theme = ThemeService.Find(service.Current.Theme).Name;
        service.Current.Hotkey ??= string.Empty;

        return service;
    }

    private Timer? _saveTimer;

    /// <summary>Saves shortly after the last call: for values that change continuously (a slider being dragged).</summary>
    public void SaveSoon()
    {
        _saveTimer ??= new Timer(_ => Save());
        _saveTimer.Change(400, Timeout.Infinite);
    }

    private readonly object _saveGate = new();

    public void Save()
    {
        lock (_saveGate)
        {
            try
            {
                Directory.CreateDirectory(DataDirectory);
                var temp = FilePath + ".tmp";
                File.WriteAllText(temp, JsonSerializer.Serialize(Current, JsonOptions));
                File.Move(temp, FilePath, overwrite: true);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Settings save failed");
            }
        }
    }
}

/// <summary>
/// HKCU Run-key autostart (no admin rights). It is the same entry Windows lists under
/// Settings › Apps › Startup, so a switch flipped there is honoured here and vice versa.
/// </summary>
internal static class StartupManager
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ApprovedKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    private const string ValueName = "FloatingMediaController";

    public static bool IsEnabled
    {
        get
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(RunKey);
                return key?.GetValue(ValueName) is string && !IsDisabledInSettings();
            }
            catch
            {
                return false;
            }
        }
    }

    public static void SetEnabled(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (enabled && Environment.ProcessPath is { } exe)
            {
                key.SetValue(ValueName, $"\"{exe}\"");

                // Clear an "off" switch from Settings › Apps › Startup, or the entry would be skipped.
                using var approved = Registry.CurrentUser.OpenSubKey(ApprovedKey, writable: true);
                approved?.DeleteValue(ValueName, throwOnMissingValue: false);
            }
            else
            {
                key.DeleteValue(ValueName, throwOnMissingValue: false);
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Autostart toggle failed");
        }
    }

    /// <summary>Points an existing autostart entry at this copy, so it follows the exe after an update or move.</summary>
    public static void RefreshPathIfEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
            if (key?.GetValue(ValueName) is string current && Environment.ProcessPath is { } exe &&
                !string.Equals(current.Trim('"'), exe, StringComparison.OrdinalIgnoreCase))
            {
                key.SetValue(ValueName, $"\"{exe}\"");
                Log.Info($"Autostart now points at {exe}");
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Autostart path refresh failed");
        }
    }

    private static bool IsDisabledInSettings()
    {
        // StartupApproved data: first byte even = enabled, odd = turned off by the user.
        using var approved = Registry.CurrentUser.OpenSubKey(ApprovedKey);
        return approved?.GetValue(ValueName) is byte[] { Length: > 0 } data && (data[0] & 1) == 1;
    }
}

/// <summary>
/// A single dedicated MTA thread that owns every Core Audio COM object.
/// It blocks on an empty queue, so it costs zero CPU while idle.
/// </summary>
internal sealed class MtaWorker : IDisposable
{
    private readonly BlockingCollection<Action> _queue = new();
    private readonly Thread _thread;

    public MtaWorker(string name)
    {
        _thread = new Thread(Run) { IsBackground = true, Name = name };
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();
    }

    private void Run()
    {
        foreach (var action in _queue.GetConsumingEnumerable())
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                Log.Error(ex, $"{_thread.Name} work item failed");
            }
        }
    }

    public void Post(Action action)
    {
        try
        {
            if (!_queue.IsAddingCompleted)
            {
                _queue.Add(action);
            }
        }
        catch (InvalidOperationException)
        {
            // Shutting down.
        }
    }

    public void Dispose()
    {
        _queue.CompleteAdding();
        _thread.Join(TimeSpan.FromSeconds(2));
        _queue.Dispose();
    }
}

public abstract class ObservableObject : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    protected bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }
}

public sealed class RelayCommand : ICommand
{
    private readonly Action<object?> _execute;
    private readonly Func<object?, bool>? _canExecute;

    public RelayCommand(Action<object?> execute, Func<object?, bool>? canExecute = null)
    {
        _execute = execute;
        _canExecute = canExecute;
    }

    public RelayCommand(Action execute)
        : this(_ => execute())
    {
    }

    public event EventHandler? CanExecuteChanged
    {
        add => CommandManager.RequerySuggested += value;
        remove => CommandManager.RequerySuggested -= value;
    }

    public bool CanExecute(object? parameter) => _canExecute?.Invoke(parameter) ?? true;

    public void Execute(object? parameter) => _execute(parameter);
}

internal sealed record ProcessInfo(string Name, string? ExePath, string? PackageFamilyName);

internal static class ProcessInfoQuery
{
    public static ProcessInfo Query(uint pid)
    {
        if (pid == 0)
        {
            return new ProcessInfo("system", null, null);
        }

        string? path = null;
        string? family = null;
        var handle = NativeMethods.OpenProcess(NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (handle != IntPtr.Zero)
        {
            try
            {
                path = QueryPath(handle);
                family = QueryPackageFamily(handle);
            }
            finally
            {
                NativeMethods.CloseHandle(handle);
            }
        }

        var name = path is not null ? Path.GetFileNameWithoutExtension(path) : TryProcessName(pid) ?? $"pid{pid}";
        return new ProcessInfo(name, path, family);
    }

    private static string? QueryPath(IntPtr handle)
    {
        var size = 1024u;
        var builder = new StringBuilder((int)size);
        return NativeMethods.QueryFullProcessImageName(handle, 0, builder, ref size) ? builder.ToString() : null;
    }

    private static string? QueryPackageFamily(IntPtr handle)
    {
        uint length = 0;
        var rc = NativeMethods.GetPackageFamilyName(handle, ref length, null);
        if (rc != NativeMethods.ERROR_INSUFFICIENT_BUFFER || length == 0)
        {
            return null; // APPMODEL_ERROR_NO_PACKAGE for ordinary Win32 apps.
        }

        var builder = new StringBuilder((int)length);
        return NativeMethods.GetPackageFamilyName(handle, ref length, builder) == 0 ? builder.ToString() : null;
    }

    private static string? TryProcessName(uint pid)
    {
        try
        {
            using var process = Process.GetProcessById((int)pid);
            return process.ProcessName;
        }
        catch
        {
            return null;
        }
    }

    public static string? FindExeByName(string processName)
    {
        try
        {
            foreach (var process in Process.GetProcessesByName(processName))
            {
                using (process)
                {
                    var info = Query((uint)process.Id);
                    if (info.ExePath is not null)
                    {
                        return info.ExePath;
                    }
                }
            }
        }
        catch
        {
            // Ignore - best effort.
        }

        return null;
    }
}

/// <summary>Sends WM_APPCOMMAND media commands to players that have no SMTC integration.</summary>
internal static class AppCommandSender
{
    public const int NextTrack = 11;
    public const int PreviousTrack = 12;
    public const int PlayPause = 14;
    public const int Play = 46;
    public const int Pause = 47;

    public static void Send(IEnumerable<uint> pids, int command)
    {
        foreach (var pid in pids.Distinct())
        {
            try
            {
                using var process = Process.GetProcessById((int)pid);
                var hwnd = process.MainWindowHandle;
                if (hwnd != IntPtr.Zero)
                {
                    NativeMethods.PostMessage(hwnd, NativeMethods.WM_APPCOMMAND, hwnd, new IntPtr(command << 16));
                }
            }
            catch
            {
                // Process may have exited.
            }
        }
    }
}

internal static class MemoryTrimmer
{
    /// <summary>Releases start-up pages from the working set once the widget has settled.</summary>
    public static void Trim()
    {
        try
        {
            GC.Collect(2, GCCollectionMode.Optimized, blocking: false, compacting: true);
            using var self = Process.GetCurrentProcess();
            NativeMethods.EmptyWorkingSet(self.Handle);
        }
        catch
        {
            // Best effort.
        }
    }
}
