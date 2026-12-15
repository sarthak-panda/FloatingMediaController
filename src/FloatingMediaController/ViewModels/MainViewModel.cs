using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using FloatingMediaController.Infrastructure;
using FloatingMediaController.Services;

namespace FloatingMediaController.ViewModels;

/// <summary>
/// Merges three event streams — GSMTC sessions, WASAPI audio sessions and extension tabs —
/// into one stacked list of rows, and routes row actions back to the right engine.
/// </summary>
public sealed class MainViewModel : ObservableObject, ISessionController, IDisposable
{
    private const string GlyphPin = "";
    private const string GlyphPinned = "";
    private const string GlyphVolume = "";
    private const string GlyphMuted = "";

    private readonly Dispatcher _dispatcher;
    private readonly SettingsService _settings;
    private readonly MediaSessionService _media = new();
    private readonly AudioMixerService _audio = new();
    private readonly BrowserBridgeServer _bridge = new();
    private readonly Dictionary<string, SessionViewModel> _byKey = new(StringComparer.Ordinal);
    private readonly DispatcherTimer _progressTimer;
    private readonly HashSet<string> _unmatchedLogged = new(StringComparer.OrdinalIgnoreCase);

    // Apps without media controls are listed only while they make sound: they appear after AppearAfter of
    // continuous sound (so notification blips never show) and stay for Linger after it stops.
    private static readonly TimeSpan AppearAfter = TimeSpan.FromSeconds(1.5);
    private static readonly TimeSpan Linger = TimeSpan.FromSeconds(6);
    private readonly Dictionary<string, (DateTime First, DateTime Last, bool Shown)> _activity = new(StringComparer.OrdinalIgnoreCase);
    private readonly DispatcherTimer _activityTimer;

    private IReadOnlyList<MediaSessionSnapshot> _mediaSnapshot = Array.Empty<MediaSessionSnapshot>();
    private IReadOnlyList<AudioSessionSnapshot> _audioSnapshot = Array.Empty<AudioSessionSnapshot>();
    private BridgeState _bridgeState = BridgeState.Empty;
    private int _rebuildQueued;

    private bool _isPinned;
    private bool _isCollapsed;
    private bool _startWithWindows;
    private int _sessionCount;
    private int _playingCount;
    private bool _allMuted;
    private bool _bridgeConnected;
    private string _bridgeStatusText = "Browser bridge starting…";
    private SystemOutput? _output;

    public MainViewModel(SettingsService settings, Dispatcher dispatcher)
    {
        _settings = settings;
        _dispatcher = dispatcher;
        _isPinned = settings.Current.IsPinned;
        _isCollapsed = settings.Current.IsCollapsed;
        StartupManager.RefreshPathIfEnabled();
        _startWithWindows = StartupManager.IsEnabled;

        _media.SessionsUpdated += s =>
        {
            _mediaSnapshot = s;
            QueueRebuild();
        };
        _audio.AudioUpdated += s =>
        {
            _audioSnapshot = s;
            QueueRebuild();
        };
        _audio.OutputChanged += s => _dispatcher.BeginInvoke(() => Output = s);
        _audio.DevicesChanged += d => _dispatcher.BeginInvoke(() => SetDevices(d));
        _bridge.StateChanged += s =>
        {
            _bridgeState = s;
            QueueRebuild();
        };

        PauseAllCommand = new RelayCommand(_ => PauseAll(), _ => Sessions.Any(s => s.IsPlaying && s.IsBulkPausable));
        MuteAllCommand = new RelayCommand(_ => ToggleMuteAll(), _ => Sessions.Any(s => s.HasVolume && !s.IsCall));
        RestoreSoundCommand = new RelayCommand(() => _audio.RestoreOutput(RestoredVolume));
        RefreshCommand = new RelayCommand(Refresh);
        ToggleMasterMuteCommand = new RelayCommand(_ => _audio.SetOutputMute(!MasterMuted), _ => HasOutput);
        TogglePinCommand = new RelayCommand(() => IsPinned = !IsPinned);
        ToggleCollapseCommand = new RelayCommand(() => IsCollapsed = !IsCollapsed);
        ToggleStartupCommand = new RelayCommand(() => StartWithWindows = !StartWithWindows);
        CloseCommand = new RelayCommand(() => CloseRequested?.Invoke());
        ExitCommand = new RelayCommand(() => ExitRequested?.Invoke());
        MinimizeToTrayCommand = new RelayCommand(() => HideToTrayRequested?.Invoke());
        OpenSettingsCommand = new RelayCommand(() => SettingsRequested?.Invoke());
        _activityTimer = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) => QueueRebuild(), _dispatcher);
        _activityTimer.Stop();

        // Moves progress bars along between source updates; idles when nothing is playing.
        _progressTimer = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) => TickProgress(), _dispatcher);
        _progressTimer.Stop();
    }

    private void TickProgress()
    {
        foreach (var session in Sessions)
        {
            session.Tick();
        }
    }

    private void UpdateProgressTimer()
    {
        var needed = ShowPanel && Sessions.Any(s => s.HasTimeline && s.IsPlaying);
        if (needed != _progressTimer.IsEnabled)
        {
            _progressTimer.IsEnabled = needed;
        }
    }

    public ObservableCollection<SessionViewModel> Sessions { get; } = new();

    public ICommand PauseAllCommand { get; }

    public ICommand MuteAllCommand { get; }

    /// <summary>Unmutes Windows itself (the keyboard's mute key), or raises its volume from 0.</summary>
    public ICommand RestoreSoundCommand { get; }

    /// <summary>Forgets every row and looks for all sources again.</summary>
    public ICommand RefreshCommand { get; }

    public ICommand ToggleMasterMuteCommand { get; }

    public ICommand TogglePinCommand { get; }

    public ICommand ToggleCollapseCommand { get; }

    public ICommand ToggleStartupCommand { get; }

    /// <summary>The header close button: exits, or hides to the notification area when CloseToTray is on.</summary>
    public ICommand CloseCommand { get; }

    /// <summary>Exit from the menu: always quits.</summary>
    public ICommand ExitCommand { get; }

    public ICommand MinimizeToTrayCommand { get; }

    public ICommand OpenSettingsCommand { get; }

    public event Action? CloseRequested;

    public event Action? ExitRequested;

    public event Action? HideToTrayRequested;

    public event Action? SettingsRequested;

    // ------------------------------------------------------------------ appearance and behaviour settings

    public IReadOnlyList<ThemeDefinition> Themes => ThemeService.All;

    public ThemeDefinition SelectedTheme
    {
        get => ThemeService.Find(_settings.Current.Theme);
        set
        {
            if (value is null || value.Name == _settings.Current.Theme)
            {
                return;
            }

            _settings.Current.Theme = value.Name;
            _settings.Save();
            ThemeService.Apply(value.Name);
            OnPropertyChanged();
        }
    }

    /// <summary>Opacity of the widget, 30–100 %.</summary>
    public double WidgetOpacity
    {
        get => _settings.Current.Opacity;
        set
        {
            value = Math.Round(Math.Clamp(value, 0.3, 1), 2);
            if (Math.Abs(value - _settings.Current.Opacity) < 0.001)
            {
                return;
            }

            _settings.Current.Opacity = value;
            _settings.SaveSoon();
            OnPropertyChanged();
            OnPropertyChanged(nameof(OpacityText));
        }
    }

    public string OpacityText => $"{Math.Round(WidgetOpacity * 100)}%";

    public bool ShowThumbnails
    {
        get => _settings.Current.ShowThumbnails;
        set
        {
            if (_settings.Current.ShowThumbnails == value)
            {
                return;
            }

            _settings.Current.ShowThumbnails = value;
            _settings.Save();
            foreach (var session in Sessions)
            {
                session.ThumbnailsEnabled = value;
            }

            OnPropertyChanged();
        }
    }

    public bool ShowOtherApps
    {
        get => _settings.Current.ShowOtherApps;
        set
        {
            if (_settings.Current.ShowOtherApps == value)
            {
                return;
            }

            _settings.Current.ShowOtherApps = value;
            _settings.Save();
            OnPropertyChanged();
            QueueRebuild();
        }
    }

    public bool CloseToTray
    {
        get => _settings.Current.CloseToTray;
        set
        {
            if (_settings.Current.CloseToTray == value)
            {
                return;
            }

            _settings.Current.CloseToTray = value;
            _settings.Save();
            OnPropertyChanged();
            OnPropertyChanged(nameof(CloseToolTip));
        }
    }

    public string CloseToolTip => CloseToTray ? "Close (keeps running in the notification area)" : "Close (exit)";

    // ------------------------------------------------------------------ global hotkey

    private ShellHost? _shell;
    private string _hotkeyStatus = string.Empty;
    private bool _hotkeyFailed;

    /// <summary>Connects the hotkey owner and registers the saved shortcut.</summary>
    public void AttachShell(ShellHost shell)
    {
        _shell = shell;
        var saved = Hotkey.Parse(_settings.Current.Hotkey);
        if (saved is null && !string.IsNullOrWhiteSpace(_settings.Current.Hotkey))
        {
            ReportHotkey($"\"{_settings.Current.Hotkey}\" in settings.json is not a valid shortcut.", failed: true);
            return;
        }

        var error = shell.SetHotkey(saved);
        ReportHotkey(error ?? (saved is null ? "No shortcut set." : $"Active everywhere: {saved}"), failed: error is not null);
    }

    public string HotkeyText => string.IsNullOrWhiteSpace(_settings.Current.Hotkey) ? "None" : _settings.Current.Hotkey;

    public string HotkeyStatus
    {
        get => _hotkeyStatus;
        private set => SetProperty(ref _hotkeyStatus, value);
    }

    public bool HotkeyFailed
    {
        get => _hotkeyFailed;
        private set => SetProperty(ref _hotkeyFailed, value);
    }

    /// <summary>
    /// Tries a new shortcut (null clears it). On success it is saved; on failure (invalid, or taken by another
    /// app) the previous one stays active and the reason is shown.
    /// </summary>
    public bool TrySetHotkey(Hotkey? hotkey)
    {
        if (_shell is null)
        {
            return false;
        }

        var error = _shell.SetHotkey(hotkey);
        if (error is not null)
        {
            ReportHotkey(error, failed: true);
            return false;
        }

        _settings.Current.Hotkey = hotkey?.ToString() ?? string.Empty;
        _settings.Save();
        OnPropertyChanged(nameof(HotkeyText));
        ReportHotkey(hotkey is null ? "No shortcut set." : $"Active everywhere: {hotkey}", failed: false);
        return true;
    }

    private Hotkey? _beforeCapture;

    /// <summary>Releases the current shortcut while a new one is recorded (or pressing it would fire it).</summary>
    public void BeginHotkeyCapture()
    {
        _beforeCapture = _shell?.RegisteredHotkey;
        _shell?.SetHotkey(null);
        ReportHotkey("Recording… hold Ctrl, Alt or Win and press a key.", failed: false);
    }

    /// <summary>Ends recording: tries <paramref name="chosen"/>, or restores the previous shortcut.</summary>
    public void EndHotkeyCapture(Hotkey? chosen, bool cancelled)
    {
        var previous = _beforeCapture;
        _beforeCapture = null;
        if (_shell is null)
        {
            return;
        }

        if (!cancelled && chosen is { } wanted)
        {
            var error = wanted.Validate() ?? _shell.SetHotkey(wanted);
            if (error is null)
            {
                _settings.Current.Hotkey = wanted.ToString();
                _settings.Save();
                OnPropertyChanged(nameof(HotkeyText));
                ReportHotkey($"Active everywhere: {wanted}", failed: false);
                return;
            }

            _shell.SetHotkey(previous);
            ReportHotkey(error + (previous is null ? string.Empty : $" Kept {previous}."), failed: true);
            return;
        }

        var restoreError = _shell.SetHotkey(previous);
        ReportHotkey(restoreError ?? (previous is null ? "No shortcut set." : $"Active everywhere: {previous}"), failed: restoreError is not null);
    }

    public void ReportHotkey(string status, bool failed)
    {
        HotkeyStatus = status;
        HotkeyFailed = failed;
    }

    public bool IsPinned
    {
        get => _isPinned;
        set
        {
            if (SetProperty(ref _isPinned, value))
            {
                OnPropertyChanged(nameof(PinGlyph));
                OnPropertyChanged(nameof(PinToolTip));
                _settings.Current.IsPinned = value;
                _settings.Save();
            }
        }
    }

    public string PinGlyph => IsPinned ? GlyphPinned : GlyphPin;

    public string PinToolTip => IsPinned ? "Unpin (stop staying on top)" : "Pin on top";

    public bool IsCollapsed
    {
        get => _isCollapsed;
        set
        {
            if (SetProperty(ref _isCollapsed, value))
            {
                _settings.Current.IsCollapsed = value;
                _settings.Save();
                RaiseLayoutProperties();
            }
        }
    }

    /// <summary>Raised when the backdrop setting changes: the window has to be recreated to apply it.</summary>
    public event Action? BackdropChanged;

    public bool AcrylicSupported => Backdrop.IsSupported;

    public bool AcrylicBackdrop
    {
        get => _settings.Current.AcrylicBackdrop;
        set
        {
            if (_settings.Current.AcrylicBackdrop == value)
            {
                return;
            }

            _settings.Current.AcrylicBackdrop = value;
            _settings.Save();
            OnPropertyChanged();
            BackdropChanged?.Invoke();
        }
    }

    public bool StartWithWindows
    {
        get => _startWithWindows;
        set
        {
            if (SetProperty(ref _startWithWindows, value))
            {
                StartupManager.SetEnabled(value);
            }
        }
    }

    public int SessionCount
    {
        get => _sessionCount;
        private set => SetProperty(ref _sessionCount, value);
    }

    public int PlayingCount
    {
        get => _playingCount;
        private set => SetProperty(ref _playingCount, value);
    }

    public bool AllMuted
    {
        get => _allMuted;
        private set
        {
            if (SetProperty(ref _allMuted, value))
            {
                OnPropertyChanged(nameof(MuteAllGlyph));
            }
        }
    }

    public string MuteAllGlyph => AllMuted ? GlyphMuted : GlyphVolume;

    /// <summary>Where the Windows volume goes from 0: audible, but no sudden blast.</summary>
    private const float RestoredVolume = 0.2f;

    private SystemOutput? Output
    {
        get => _output;
        set
        {
            if (SetProperty(ref _output, value))
            {
                OnPropertyChanged(nameof(SystemSilent));
                OnPropertyChanged(nameof(SystemSilentText));
                OnPropertyChanged(nameof(SystemSilentAction));
                OnPropertyChanged(nameof(SystemSilentHint));
                OnPropertyChanged(nameof(HasOutput));
                OnPropertyChanged(nameof(MasterMuted));
                OnPropertyChanged(nameof(MasterMuteGlyph));
                OnPropertyChanged(nameof(MasterVolumeText));
                if (value is not null && DateTime.UtcNow - _lastMasterChange >= MasterGrace)
                {
                    _masterVolume = Math.Round(value.Volume * 100);
                    OnPropertyChanged(nameof(MasterVolume));
                    OnPropertyChanged(nameof(MasterVolumeText));
                }
            }
        }
    }

    // ------------------------------------------------------------------ Windows output: device, volume, mute

    // While the slider is dragged, echoes of its earlier positions must not pull it back.
    private static readonly TimeSpan MasterGrace = TimeSpan.FromMilliseconds(700);
    private DateTime _lastMasterChange;
    private double _masterVolume;
    private OutputDevices _devices = new(Array.Empty<OutputDevice>(), null);

    public bool HasOutput => Output is not null;

    public bool MasterMuted => Output?.IsMuted == true;

    public string MasterMuteGlyph => MasterMuted ? GlyphMuted : GlyphVolume;

    /// <summary>The Windows volume, 0–100: what the keyboard's volume keys change.</summary>
    public double MasterVolume
    {
        get => _masterVolume;
        set
        {
            var clamped = Math.Clamp(Math.Round(value), 0, 100);
            if (SetProperty(ref _masterVolume, clamped))
            {
                _lastMasterChange = DateTime.UtcNow;
                OnPropertyChanged(nameof(MasterVolumeText));
                _audio.SetOutputVolume((float)(clamped / 100));
            }
        }
    }

    public string MasterVolumeText => HasOutput ? $"{_masterVolume:0}%" : "—";

    public IReadOnlyList<OutputDevice> OutputDevices => _devices.All;

    public string? CurrentDeviceId => _devices.DefaultId;

    public string OutputDeviceName => _devices.All.FirstOrDefault(d => d.Id == _devices.DefaultId)?.Name ?? "No output device";

    private void SetDevices(OutputDevices devices)
    {
        _devices = devices;
        OnPropertyChanged(nameof(OutputDevices));
        OnPropertyChanged(nameof(CurrentDeviceId));
        OnPropertyChanged(nameof(OutputDeviceName));
        QueueRebuild();
    }

    /// <summary>Plays everything on this device, apart from apps that were given their own.</summary>
    public void ChooseDefaultDevice(string id)
    {
        if (id != CurrentDeviceId)
        {
            Log.Info($"Default output device: {(Interop.AudioRouting.SetDefaultDevice(id) ? "changed" : "not changed")}");
        }
    }

    /// <summary>The device a row's app was sent to; null while it follows the Windows default.</summary>
    public string? DeviceOf(SessionViewModel session) =>
        session.OutputPids.Select(Interop.AudioRouting.GetAppDevice).FirstOrDefault(id => id is not null);

    /// <summary>Sends a row's app (for a tab: its whole browser) to a device, or back to the Windows default.</summary>
    public void ChooseDevice(SessionViewModel session, string? id) =>
        Log.Info($"Output device of {session.OutputOwner}: {(Interop.AudioRouting.SetAppDevice(session.OutputPids, id) ? "changed" : "not changed")}");

    public void OpenSoundSettings()
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ms-settings:sound") { UseShellExecute = true })?.Dispose();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Opening the Windows sound settings failed");
        }
    }

    // ------------------------------------------------------------------ refresh

    private void Refresh()
    {
        Log.Info("Refresh: listing everything again");
        Sessions.Clear();
        _byKey.Clear();
        _unmatchedLogged.Clear();
        _refreshRequested.Clear();
        if (!_bridge.IsListening)
        {
            StartBridge(); // its port was taken when the widget started
        }

        _bridge.SendToAll(new { action = "requestSnapshot" });
        _bridge.SendToAll(new { action = "refresh" }); // extensions before 1.6 ignore this one
        _audio.Refresh();
        _ = RefreshMediaAsync();
        _lastRebuild = DateTime.MinValue;
        QueueRebuild();
    }

    private async Task RefreshMediaAsync()
    {
        try
        {
            await _media.RefreshAsync();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Refreshing the media sessions failed");
        }
    }

    /// <summary>Windows itself is muted or at 0, so nothing below can be heard whatever its own level says.</summary>
    public bool SystemSilent => Output?.IsSilent == true;

    public string SystemSilentText => Output is { IsMuted: true } ? "Windows sound is muted" : "Windows volume is at 0%";

    public string SystemSilentAction => Output is { IsVolumeZero: true } ? $"Set to {RestoredVolume * 100:0}%" : "Unmute";

    public string SystemSilentHint => $"{SystemSilentText}. Click: {SystemSilentAction}";

    public bool HasSessions => SessionCount > 0;

    public bool NothingListed => SessionCount == 0;

    /// <summary>Show the compact pill instead of the full stack (collapsed, or idle with nothing playing).</summary>
    public bool ShowPill => IsCollapsed || SessionCount == 0;

    public bool ShowPanel => !ShowPill;

    public bool ShowExpand => IsCollapsed && SessionCount > 0;

    public string PillText => SessionCount == 0
        ? "Nothing playing"
        : PlayingCount > 0 ? $"{PlayingCount} playing · {SessionCount} total" : $"{SessionCount} paused";

    public bool BridgeConnected
    {
        get => _bridgeConnected;
        private set => SetProperty(ref _bridgeConnected, value);
    }

    public string BridgeStatusText
    {
        get => _bridgeStatusText;
        private set => SetProperty(ref _bridgeStatusText, value);
    }

    public async Task InitializeAsync()
    {
        _audio.Start();
        StartBridge();

        try
        {
            await _media.InitializeAsync();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "GSMTC initialisation failed");
        }
    }

    private void StartBridge()
    {
        try
        {
            _bridge.Start(_settings.Current.BridgePort);
            BridgeStatusText = $"Waiting for browser extension on port {_bridge.Port}";
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Bridge start failed");
            BridgeStatusText = $"Browser bridge offline (port {_settings.Current.BridgePort} unavailable)";
        }
    }

    // ------------------------------------------------------------------ reconciliation

    // Rebuilds touch every row, so under a flood of updates (many tabs, chatty pages) they are spaced out:
    // immediate when idle, otherwise at most one per MinRebuildGap, leaving the UI thread time for input,
    // rendering and accessibility clients.
    private static readonly TimeSpan MinRebuildGap = TimeSpan.FromMilliseconds(100);
    private DateTime _lastRebuild = DateTime.MinValue;
    private DispatcherTimer? _rebuildTimer;

    private void QueueRebuild()
    {
        if (Interlocked.Exchange(ref _rebuildQueued, 1) == 0)
        {
            _dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(ScheduleRebuild));
        }
    }

    private void ScheduleRebuild()
    {
        var wait = _lastRebuild + MinRebuildGap - DateTime.UtcNow;
        if (wait <= TimeSpan.Zero)
        {
            Rebuild();
            return;
        }

        _rebuildTimer ??= new DispatcherTimer(DispatcherPriority.Background, _dispatcher);
        _rebuildTimer.Tick -= OnRebuildTimer;
        _rebuildTimer.Tick += OnRebuildTimer;
        _rebuildTimer.Interval = wait;
        _rebuildTimer.Start();
    }

    private void OnRebuildTimer(object? sender, EventArgs e)
    {
        _rebuildTimer!.Stop();
        Rebuild();
    }

    private void Rebuild()
    {
        Volatile.Write(ref _rebuildQueued, 0);
        _lastRebuild = DateTime.UtcNow;
        var media = _mediaSnapshot;
        var audio = _audioSnapshot;
        var bridge = _bridgeState;
        var live = new HashSet<string>(StringComparer.Ordinal);

        // 1) Individual browser tabs from the extension.
        foreach (var tab in bridge.Tabs)
        {
            var vm = GetOrCreate("tab:" + tab.Key, SessionKind.BrowserTab);
            live.Add(vm.Key);
            ApplyTab(vm, tab);
            ApplyArtworkUrl(vm, tab.Artwork);
            var stem = BrowserIdentity.ProcessStem(tab.Browser);
            vm.OutputPids = audio.Where(a => a.ProcessName.Equals(stem, StringComparison.OrdinalIgnoreCase)).Select(a => a.ProcessId).Distinct().ToArray();
            vm.OutputOwner = $"Play {tab.Browser} on (all its tabs)";
        }

        // 2) GSMTC sessions, except browsers already broken out per tab. A browser counts as covered only
        //    while the extension actually lists tabs for it, and, if Windows says it is playing, a playing one.
        //    Otherwise (stale content scripts, Web Audio-only players) the browser's own session stays visible.
        //    A sleeping tab counts as playing too: the browser keeps its system session, which may still claim to
        //    play (or start "playing" when pressed) although the frozen page makes no sound. The tab row wakes it.
        var withTabs = BrowsersWith(bridge.Tabs);
        var withPlayingTabs = BrowsersWith(bridge.Tabs.Where(t => !t.Paused || t.Sleep != TabSleep.Awake));
        var claimed = new HashSet<uint>();
        foreach (var session in media)
        {
            var matched = audio.Where(a => AppMatcher.Matches(session.AppId, a.ProcessName, a.PackageFamilyName, a.ExePath)).ToList();
            if (BrowserIdentity.IsCoveredByExtension(session.AppId, session.IsPlaying ? withPlayingTabs : withTabs))
            {
                // Shown per tab instead; its process still belongs to a media source, not to "other apps".
                claimed.UnionWith(matched.Select(a => a.ProcessId));
                continue;
            }

            if (session.IsPlaying && SameMediaAsTab(session, bridge.Tabs) is { } stale)
            {
                // Windows says this browser plays what one of its tabs shows as paused: the same media, and the
                // tab's report is behind (the page swapped its video element, or an old content script). One row,
                // not two: keep the tab and ask the extension to look at the page again.
                claimed.UnionWith(matched.Select(a => a.ProcessId));
                RequestFreshReport(stale);
                continue;
            }

            if (matched.Count == 0 && audio.Count > 0 && _unmatchedLogged.Add(session.AppId))
            {
                // Once per app: what we had to match against, so missing volume controls can be diagnosed.
                Log.Info($"No audio session matches '{session.AppId}'. Audio sessions: " +
                         string.Join("; ", audio.Select(a => $"{a.ProcessName} (pfn={a.PackageFamilyName ?? "-"}, exe={a.ExePath ?? "-"})").Distinct()));
            }
            foreach (var a in matched)
            {
                claimed.Add(a.ProcessId);
            }

            var vm = GetOrCreate("smtc:" + session.Key, SessionKind.MediaSession);
            live.Add(vm.Key);
            ApplyMedia(vm, session, matched);
        }

        // 3) Audio without system media controls.
        //    - Known local players (VLC 3, MPC-HC, classic WMP…): always listed, with play/pause via their buttons.
        //    - Call apps, WSL / virtual machines and any other app: listed while they make sound (setting).
        //    - Browsers: their sound is shown per tab or as their media session; only sound with neither
        //      (Web Audio games, players without media controls) gets a whole-browser row.
        var now = DateTime.UtcNow;
        var playingTabBrowsers = new HashSet<string>(
            bridge.Tabs.Where(t => !t.Paused).Select(t => BrowserIdentity.ProcessStem(t.Browser) ?? t.Browser), StringComparer.OrdinalIgnoreCase);
        var seenActivity = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var groups = audio
            .Where(a => !claimed.Contains(a.ProcessId) && a.ProcessId != Environment.ProcessId && !AudioSourceCatalog.IsIgnored(a.ProcessName))
            .GroupBy(a => a.ProcessName, StringComparer.OrdinalIgnoreCase);
        foreach (var group in groups)
        {
            var sessions = group.ToList();
            var exe = sessions.FirstOrDefault(a => a.ExePath is not null)?.ExePath;
            var (category, name) = AudioSourceCatalog.Classify(group.Key, exe);
            if (category == SourceCategory.Player)
            {
                var player = GetOrCreate("audio:" + group.Key.ToLowerInvariant(), SessionKind.AudioOnly);
                live.Add(player.Key);
                ApplyAudioOnly(player, group.Key, sessions);
                continue;
            }

            if (!ShowOtherApps)
            {
                continue;
            }

            if (AudioSourceCatalog.IsBrowser(group.Key))
            {
                if (group.Key.Equals("msedgewebview2", StringComparison.OrdinalIgnoreCase) || playingTabBrowsers.Contains(group.Key))
                {
                    continue;
                }

                name = AppIdentity.DisplayName(group.Key, exe);
            }

            var key = "app:" + group.Key.ToLowerInvariant();
            seenActivity.Add(key);
            if (!IsAudible(key, sessions.Any(a => a.IsActive), now))
            {
                continue;
            }

            var vm = GetOrCreate(key, SessionKind.AudioOnly);
            live.Add(vm.Key);
            ApplyOtherApp(vm, group.Key, name, category, sessions, AudioSourceCatalog.IsBrowser(group.Key));
        }

        foreach (var stale in _activity.Keys.Where(k => !seenActivity.Contains(k)).ToList())
        {
            _activity.Remove(stale);
        }

        _activityTimer.IsEnabled = _activity.Count > 0;

        foreach (var vm in Sessions)
        {
            if (vm.Kind != SessionKind.BrowserTab)
            {
                vm.OutputPids = vm.Pids;
                vm.OutputOwner = "Play this app on";
            }

            vm.CanChooseDevice = _devices.All.Count > 1 && vm.OutputPids.Count > 0;
        }

        var removed = 0;
        for (var i = Sessions.Count - 1; i >= 0; i--)
        {
            if (!live.Contains(Sessions[i].Key))
            {
                _byKey.Remove(Sessions[i].Key);
                Sessions.RemoveAt(i);
                removed++;
            }
        }

        if (removed >= 20)
        {
            // Many rows went away at once (a browser with lots of tabs closed): give the memory back.
            _dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(MemoryTrimmer.Trim));
        }

        BridgeConnected = bridge.ConnectedBrowsers.Count > 0;
        if (_bridge.IsListening)
        {
            BridgeStatusText = BridgeConnected
                ? $"Browser extension connected: {string.Join(", ", bridge.ConnectedBrowsers)}"
                : $"Waiting for browser extension on port {_bridge.Port}";
        }

        UpdateAggregates();
    }

    private SessionViewModel GetOrCreate(string key, SessionKind kind)
    {
        if (!_byKey.TryGetValue(key, out var vm))
        {
            vm = new SessionViewModel(key, kind, this) { ThumbnailsEnabled = ShowThumbnails };
            _byKey[key] = vm;
            Sessions.Add(vm);
        }

        return vm;
    }

    /// <summary>A tab of the session's browser whose title is the session's media, if any.</summary>
    private static BrowserTabSnapshot? SameMediaAsTab(MediaSessionSnapshot session, IEnumerable<BrowserTabSnapshot> tabs) =>
        tabs.FirstOrDefault(t => BrowserIdentity.IsCoveredByExtension(session.AppId, new[] { t.Browser }) &&
                                 TextUtil.SameMedia(t.Title, session.Title));

    private readonly Dictionary<int, DateTime> _refreshRequested = new();

    /// <summary>Asks a tab's extension to rescan its pages and report again (at most every 3 s per extension).</summary>
    private void RequestFreshReport(BrowserTabSnapshot tab)
    {
        var now = DateTime.UtcNow;
        if (_refreshRequested.TryGetValue(tab.ConnectionId, out var last) && now - last < TimeSpan.FromSeconds(3))
        {
            return;
        }

        _refreshRequested[tab.ConnectionId] = now;
        _bridge.Send(tab.ConnectionId, new { action = "requestSnapshot" });
    }

    private static List<string> BrowsersWith(IEnumerable<BrowserTabSnapshot> tabs) =>
        tabs.Select(t => t.Browser).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>
    /// True while an app without media controls should be listed: after AppearAfter of continuous sound,
    /// until Linger after it went quiet.
    /// </summary>
    private bool IsAudible(string key, bool active, DateTime now)
    {
        _activity.TryGetValue(key, out var a);
        if (active)
        {
            if (a.First == default)
            {
                a.First = now;
            }

            a.Last = now;
        }
        else if (a.First == default)
        {
            return false;
        }

        if (!a.Shown && active && now - a.First >= AppearAfter)
        {
            a.Shown = true;
        }

        if (!active && (!a.Shown || now - a.Last >= Linger))
        {
            _activity.Remove(key);
            return false;
        }

        _activity[key] = a;
        return a.Shown;
    }

    private void ApplyOtherApp(SessionViewModel vm, string processName, string name, SourceCategory category,
        List<AudioSessionSnapshot> sessions, bool isBrowser)
    {
        var exe = sessions.FirstOrDefault(a => a.ExePath is not null)?.ExePath;
        var active = sessions.Any(a => a.IsActive);
        vm.Category = category;
        vm.Pids = sessions.Select(a => a.ProcessId).Distinct().ToArray();
        vm.Title = name;
        vm.Subtitle = category switch
        {
            SourceCategory.Call => active ? "Call audio • volume only" : "Call audio • quiet",
            SourceCategory.Virtual => active ? "Sound from the guest • volume only" : "Guest is quiet",
            _ when isBrowser => active ? "Audio without media controls (whole browser)" : "Quiet",
            _ => active ? "Playing audio • no media controls" : "Quiet",
        };
        vm.Monogram = Monogram(name);
        vm.CanPlayPause = false; // nothing safe to press: pausing a call or a VM is not ours to do
        vm.CanSkipPrevious = false;
        vm.CanSkipNext = false;
        vm.UpdatePlayingFromSource(active);
        vm.UpdateTimelineFromSource(null, null, default, false);
        ApplyAudioLevels(vm, sessions);
        EnsureAppIcon(vm, processName, exe);
    }

    /// <summary>Album art / video thumbnail from a URL (tabs), loaded once per track.</summary>
    private static void ApplyArtworkUrl(SessionViewModel vm, string? url)
    {
        if (vm.ArtworkKey == url)
        {
            return;
        }

        vm.ArtworkKey = url;
        vm.Artwork = IconService.FromUrl(url, 96);
    }

    /// <summary>Album art / video thumbnail from a media session (bytes), decoded once per track.</summary>
    private static void ApplyArtworkBytes(SessionViewModel vm, byte[]? bytes)
    {
        var key = bytes is null ? null : "bytes:" + System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(bytes) + ":" + bytes.Length;
        if (vm.ArtworkKey == key)
        {
            return;
        }

        vm.ArtworkKey = key;
        vm.Artwork = IconService.FromBytes(bytes, 96);
    }

    private static void ApplyTab(SessionViewModel vm, BrowserTabSnapshot tab)
    {
        var site = SiteNames.FromUrl(tab.Url);
        var meeting = AudioSourceCatalog.MeetingSite(tab.Url);
        var isCall = tab.IsCall || meeting is not null && tab.Timeline is null;
        vm.Category = isCall ? SourceCategory.Call : SourceCategory.Media;
        vm.ConnectionId = tab.ConnectionId;
        vm.TabId = tab.TabId;
        vm.Title = string.IsNullOrWhiteSpace(tab.Title) ? site : tab.Title;
        vm.Subtitle = tab.Sleep switch
        {
            TabSleep.Asleep => $"{site} • {tab.Browser} • sleeping tab",
            TabSleep.Waking => $"{site} • {tab.Browser} • waking…",
            TabSleep.NeedsTab => $"{site} • {tab.Browser} • press Play to open the tab",
            _ when isCall => $"{meeting ?? site} • {tab.Browser} • call audio",
            _ => $"{site} • {tab.Browser}",
        };
        vm.Monogram = Monogram(site);
        // A call's audio is never paused from here (it would silence the meeting); volume and mute still work.
        vm.CanPlayPause = !isCall;
        vm.HasVolume = true;
        vm.CanSkipPrevious = !isCall && tab.CanPrevious;
        vm.CanSkipNext = !isCall && tab.CanNext;
        vm.UpdatePlayingFromSource(!tab.Paused);
        vm.UpdateVolumeFromSource(tab.Volume * 100);
        vm.UpdateMuteFromSource(tab.Muted);
        vm.UpdateTimelineFromSource(tab.Timeline?.Position, tab.Timeline?.Duration, tab.Timeline?.UpdatedAt ?? default, tab.Timeline?.CanSeek ?? false);

        var iconKey = "fav:" + tab.FavIconUrl;
        if (vm.IconKey != iconKey)
        {
            vm.IconKey = iconKey;
            vm.Icon = IconService.FromUrl(tab.FavIconUrl);
        }
    }

    private void ApplyMedia(SessionViewModel vm, MediaSessionSnapshot session, List<AudioSessionSnapshot> matched)
    {
        var exe = matched.FirstOrDefault(a => a.ExePath is not null)?.ExePath;
        var app = AppIdentity.DisplayName(session.AppId, exe);

        vm.MediaKey = session.Key;
        vm.Pids = matched.Select(a => a.ProcessId).Distinct().ToArray();
        vm.Title = string.IsNullOrWhiteSpace(session.Title) ? app : session.Title;
        vm.Subtitle = string.IsNullOrWhiteSpace(session.Artist) ? app : $"{session.Artist} • {app}";
        vm.Monogram = Monogram(app);
        vm.CanPlayPause = session.CanPlayPause;
        vm.CanSkipPrevious = session.CanSkipPrevious;
        vm.CanSkipNext = session.CanSkipNext;
        vm.UpdatePlayingFromSource(session.IsPlaying);
        vm.UpdateTimelineFromSource(
            session.Timeline?.Position, session.Timeline?.Duration, session.Timeline?.UpdatedAt ?? default, session.Timeline?.CanSeek ?? false);
        ApplyAudioLevels(vm, matched);
        vm.Category = SourceCategory.Media;
        EnsureAppIcon(vm, session.AppId, exe);
        ApplyArtworkBytes(vm, session.Thumbnail);
    }

    private void ApplyAudioOnly(SessionViewModel vm, string processName, List<AudioSessionSnapshot> sessions)
    {
        var exe = sessions.FirstOrDefault(a => a.ExePath is not null)?.ExePath;
        var app = AppIdentity.DisplayName(processName, exe);
        var active = sessions.Any(a => a.IsActive);

        vm.Category = SourceCategory.Player;
        vm.Pids = sessions.Select(a => a.ProcessId).Distinct().ToArray();
        vm.Title = app;
        vm.Subtitle = active ? "Playing audio • local player" : "Idle • local player";
        vm.Monogram = Monogram(app);
        vm.CanPlayPause = true;
        vm.CanSkipPrevious = true;
        vm.CanSkipNext = true;
        vm.UpdatePlayingFromSource(active);
        ApplyAudioLevels(vm, sessions);
        EnsureAppIcon(vm, processName, exe);
    }

    private static void ApplyAudioLevels(SessionViewModel vm, List<AudioSessionSnapshot> sessions)
    {
        vm.HasVolume = sessions.Count > 0;
        if (sessions.Count == 0)
        {
            return;
        }

        var primary = sessions.FirstOrDefault(a => a.IsActive) ?? sessions[0];
        vm.UpdateVolumeFromSource(primary.Volume * 100);
        vm.UpdateMuteFromSource(sessions.All(a => a.IsMuted));
    }

    private void EnsureAppIcon(SessionViewModel vm, string appId, string? exe)
    {
        var iconKey = appId + "|" + exe;
        if (vm.IconKey == iconKey)
        {
            return;
        }

        vm.IconKey = iconKey;
        if (appId.Contains('!'))
        {
            _ = LoadPackagedIconAsync(vm, appId, iconKey, exe);
            return;
        }

        exe ??= AppMatcher.Tokens(appId).Select(ProcessInfoQuery.FindExeByName).FirstOrDefault(p => p is not null);
        vm.Icon = IconService.FromExe(exe);
    }

    private static async Task LoadPackagedIconAsync(SessionViewModel vm, string appId, string iconKey, string? exe)
    {
        var icon = await IconService.FromPackagedAppAsync(appId) ?? IconService.FromExe(exe);
        if (vm.IconKey == iconKey)
        {
            vm.Icon = icon;
        }
    }

    private static string Monogram(string name)
    {
        var letter = name.FirstOrDefault(char.IsLetterOrDigit);
        return letter == default ? "♪" : char.ToUpperInvariant(letter).ToString();
    }

    private void UpdateAggregates()
    {
        SessionCount = Sessions.Count;
        PlayingCount = Sessions.Count(s => s.IsPlaying);
        var withVolume = Sessions.Where(s => s.HasVolume && !s.IsCall).ToList();
        AllMuted = withVolume.Count > 0 && withVolume.All(s => s.IsMuted);
        RaiseLayoutProperties();
        CommandManager.InvalidateRequerySuggested();
    }

    private void RaiseLayoutProperties()
    {
        OnPropertyChanged(nameof(HasSessions));
        OnPropertyChanged(nameof(NothingListed));
        OnPropertyChanged(nameof(ShowPill));
        OnPropertyChanged(nameof(ShowPanel));
        OnPropertyChanged(nameof(ShowExpand));
        OnPropertyChanged(nameof(PillText));
        UpdateProgressTimer();
    }

    // ------------------------------------------------------------------ actions

    public void TogglePlay(SessionViewModel session)
    {
        switch (session.Kind)
        {
            case SessionKind.MediaSession when session.MediaKey is not null:
                _ = _media.TogglePlayPauseAsync(session.MediaKey);
                break;
            case SessionKind.BrowserTab:
                _bridge.Send(session.ConnectionId, new { action = "togglePlay", tabId = session.TabId });
                break;
            case SessionKind.AudioOnly:
                PlayerCommander.Send(session.Pids, AppCommandSender.PlayPause);
                break;
        }

        session.SetPlayingOptimistic(!session.IsPlaying);
        UpdateAggregates();
    }

    public void SetVolume(SessionViewModel session, double level)
    {
        switch (session.Kind)
        {
            case SessionKind.BrowserTab:
                _bridge.Send(session.ConnectionId, new { action = "setVolume", tabId = session.TabId, volume = Math.Round(level, 3) });
                break;
            default:
                _audio.SetVolume(session.Pids, (float)level);
                break;
        }
    }

    public void SetMute(SessionViewModel session, bool muted)
    {
        switch (session.Kind)
        {
            case SessionKind.BrowserTab:
                _bridge.Send(session.ConnectionId, new { action = "setMute", tabId = session.TabId, muted });
                break;
            default:
                _audio.SetMute(session.Pids, muted);
                break;
        }

        UpdateAggregates();
    }

    public void Skip(SessionViewModel session, bool next)
    {
        switch (session.Kind)
        {
            case SessionKind.MediaSession when session.MediaKey is not null:
                _ = _media.SkipAsync(session.MediaKey, next);
                break;
            case SessionKind.BrowserTab:
                _bridge.Send(session.ConnectionId, new { action = next ? "next" : "previous", tabId = session.TabId });
                break;
            case SessionKind.AudioOnly:
                PlayerCommander.Send(session.Pids, next ? AppCommandSender.NextTrack : AppCommandSender.PreviousTrack);
                break;
        }
    }

    public void Seek(SessionViewModel session, TimeSpan position)
    {
        switch (session.Kind)
        {
            case SessionKind.MediaSession when session.MediaKey is not null:
                _ = _media.SeekAsync(session.MediaKey, position);
                break;
            case SessionKind.BrowserTab:
                _bridge.Send(session.ConnectionId, new { action = "seek", tabId = session.TabId, position = Math.Round(position.TotalSeconds, 1) });
                break;
        }
    }

    private void Pause(SessionViewModel session)
    {
        switch (session.Kind)
        {
            case SessionKind.MediaSession when session.MediaKey is not null:
                _ = _media.PauseAsync(session.MediaKey);
                break;
            case SessionKind.BrowserTab:
                _bridge.Send(session.ConnectionId, new { action = "pause", tabId = session.TabId });
                break;
            case SessionKind.AudioOnly:
                PlayerCommander.Send(session.Pids, AppCommandSender.Pause);
                break;
        }

        session.SetPlayingOptimistic(false);
    }

    private void PauseAll()
    {
        // Calls, VMs and apps without controls are left alone.
        foreach (var session in Sessions.Where(s => s.IsPlaying && s.IsBulkPausable).ToList())
        {
            Pause(session);
        }

        UpdateAggregates();
    }

    private void ToggleMuteAll()
    {
        var target = !AllMuted;
        // Never mutes a call in bulk: that would silently cut the meeting.
        foreach (var session in Sessions.Where(s => s.HasVolume && !s.IsCall).ToList())
        {
            session.SetMuteByUser(target);
        }

        AllMuted = target;
    }

    public void Dispose()
    {
        _progressTimer.Stop();
        _activityTimer.Stop();
        _media.Dispose();
        _bridge.Dispose();
        _audio.Dispose();
    }
}
