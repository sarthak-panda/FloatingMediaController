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
        _bridge.StateChanged += s =>
        {
            _bridgeState = s;
            QueueRebuild();
        };

        PauseAllCommand = new RelayCommand(_ => PauseAll(), _ => PlayingCount > 0);
        MuteAllCommand = new RelayCommand(_ => ToggleMuteAll(), _ => Sessions.Any(s => s.HasVolume));
        TogglePinCommand = new RelayCommand(() => IsPinned = !IsPinned);
        ToggleCollapseCommand = new RelayCommand(() => IsCollapsed = !IsCollapsed);
        ToggleStartupCommand = new RelayCommand(() => StartWithWindows = !StartWithWindows);
        CloseCommand = new RelayCommand(() => Application.Current.MainWindow?.Close());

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

    public ICommand TogglePinCommand { get; }

    public ICommand ToggleCollapseCommand { get; }

    public ICommand ToggleStartupCommand { get; }

    public ICommand CloseCommand { get; }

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

    public bool HasSessions => SessionCount > 0;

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

        try
        {
            await _media.InitializeAsync();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "GSMTC initialisation failed");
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
            if (BrowserIdentity.IsCoveredByExtension(session.AppId, session.IsPlaying ? withPlayingTabs : withTabs))
            {
                continue;
            }

            var matched = audio.Where(a => AppMatcher.Matches(session.AppId, a.ProcessName, a.PackageFamilyName, a.ExePath)).ToList();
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

        // 3) Known local players with audio but no GSMTC (VLC 3, MPC-HC, classic WMP…).
        var orphans = audio
            .Where(a => !claimed.Contains(a.ProcessId) && AppIdentity.KnownLocalPlayers.Contains(a.ProcessName))
            .GroupBy(a => a.ProcessName, StringComparer.OrdinalIgnoreCase);
        foreach (var group in orphans)
        {
            var vm = GetOrCreate("audio:" + group.Key.ToLowerInvariant(), SessionKind.AudioOnly);
            live.Add(vm.Key);
            ApplyAudioOnly(vm, group.Key, group.ToList());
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
            vm = new SessionViewModel(key, kind, this);
            _byKey[key] = vm;
            Sessions.Add(vm);
        }

        return vm;
    }

    private static List<string> BrowsersWith(IEnumerable<BrowserTabSnapshot> tabs) =>
        tabs.Select(t => t.Browser).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    private static void ApplyTab(SessionViewModel vm, BrowserTabSnapshot tab)
    {
        var site = SiteNames.FromUrl(tab.Url);
        vm.ConnectionId = tab.ConnectionId;
        vm.TabId = tab.TabId;
        vm.Title = string.IsNullOrWhiteSpace(tab.Title) ? site : tab.Title;
        vm.Subtitle = tab.Sleep switch
        {
            TabSleep.Asleep => $"{site} • {tab.Browser} • sleeping tab",
            TabSleep.Waking => $"{site} • {tab.Browser} • waking…",
            _ => $"{site} • {tab.Browser}",
        };
        vm.Monogram = Monogram(site);
        vm.CanPlayPause = true;
        vm.HasVolume = true;
        vm.CanSkipPrevious = tab.CanPrevious;
        vm.CanSkipNext = tab.CanNext;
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
        EnsureAppIcon(vm, session.AppId, exe, session.Thumbnail);
    }

    private void ApplyAudioOnly(SessionViewModel vm, string processName, List<AudioSessionSnapshot> sessions)
    {
        var exe = sessions.FirstOrDefault(a => a.ExePath is not null)?.ExePath;
        var app = AppIdentity.DisplayName(processName, exe);
        var active = sessions.Any(a => a.IsActive);

        vm.Pids = sessions.Select(a => a.ProcessId).Distinct().ToArray();
        vm.Title = app;
        vm.Subtitle = active ? "Playing audio • local player" : "Idle • local player";
        vm.Monogram = Monogram(app);
        vm.CanPlayPause = true;
        vm.CanSkipPrevious = true;
        vm.CanSkipNext = true;
        vm.UpdatePlayingFromSource(active);
        ApplyAudioLevels(vm, sessions);
        EnsureAppIcon(vm, processName, exe, null);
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

    private void EnsureAppIcon(SessionViewModel vm, string appId, string? exe, byte[]? thumbnail)
    {
        var iconKey = appId + "|" + exe;
        if (vm.IconKey == iconKey)
        {
            return;
        }

        vm.IconKey = iconKey;
        if (appId.Contains('!'))
        {
            _ = LoadPackagedIconAsync(vm, appId, iconKey, thumbnail);
            return;
        }

        exe ??= AppMatcher.Tokens(appId).Select(ProcessInfoQuery.FindExeByName).FirstOrDefault(p => p is not null);
        vm.Icon = IconService.FromExe(exe) ?? IconService.FromBytes(thumbnail, 48);
    }

    private static async Task LoadPackagedIconAsync(SessionViewModel vm, string appId, string iconKey, byte[]? thumbnail)
    {
        var icon = await IconService.FromPackagedAppAsync(appId) ?? IconService.FromBytes(thumbnail, 48);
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
        var withVolume = Sessions.Where(s => s.HasVolume).ToList();
        AllMuted = withVolume.Count > 0 && withVolume.All(s => s.IsMuted);
        RaiseLayoutProperties();
        CommandManager.InvalidateRequerySuggested();
    }

    private void RaiseLayoutProperties()
    {
        OnPropertyChanged(nameof(HasSessions));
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
        foreach (var session in Sessions.Where(s => s.IsPlaying).ToList())
        {
            Pause(session);
        }

        UpdateAggregates();
    }

    private void ToggleMuteAll()
    {
        var target = !AllMuted;
        foreach (var session in Sessions.Where(s => s.HasVolume).ToList())
        {
            session.SetMuteByUser(target);
        }

        AllMuted = target;
    }

    public void Dispose()
    {
        _progressTimer.Stop();
        _media.Dispose();
        _bridge.Dispose();
        _audio.Dispose();
    }
}
