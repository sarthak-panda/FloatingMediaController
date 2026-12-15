using FloatingMediaController.Infrastructure;
using Windows.Media.Control;
using Windows.Storage.Streams;

namespace FloatingMediaController.Services;

public sealed record MediaSessionSnapshot(
    string Key,
    string AppId,
    string Title,
    string Artist,
    bool IsPlaying,
    bool CanPlayPause,
    byte[]? Thumbnail,
    bool CanSkipPrevious = false,
    bool CanSkipNext = false,
    MediaTimeline? Timeline = null);

/// <summary>Playback position as last reported, plus when it was reported (to extrapolate while playing).</summary>
public sealed record MediaTimeline(TimeSpan Position, TimeSpan Duration, DateTimeOffset UpdatedAt, bool CanSeek);

/// <summary>
/// Watches every Global System Media Transport Controls (GSMTC) session — VLC 4, Spotify,
/// Media Player, browsers, … — purely through WinRT events (no polling).
/// </summary>
public sealed class MediaSessionService : IDisposable
{
    private readonly object _gate = new();
    private GlobalSystemMediaTransportControlsSessionManager? _manager;
    private List<SessionTracker> _trackers = new();
    private int _notifyQueued;
    private volatile bool _disposed;

    /// <summary>Raised (coalesced, on a background thread) whenever any session changes.</summary>
    public event Action<IReadOnlyList<MediaSessionSnapshot>>? SessionsUpdated;

    /// <summary>Asks Windows for the media sessions afresh, keeping nothing from before.</summary>
    public async Task RefreshAsync()
    {
        if (_manager is { } old)
        {
            old.SessionsChanged -= OnSessionsChanged;
            old.CurrentSessionChanged -= OnCurrentSessionChanged;
        }

        lock (_gate)
        {
            foreach (var tracker in _trackers)
            {
                tracker.Detach();
            }

            _trackers = new List<SessionTracker>();
        }

        await InitializeAsync();
    }

    public async Task InitializeAsync()
    {
        _manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
        _manager.SessionsChanged += OnSessionsChanged;
        _manager.CurrentSessionChanged += OnCurrentSessionChanged;
        RefreshSessions();
    }

    private void OnSessionsChanged(GlobalSystemMediaTransportControlsSessionManager sender, SessionsChangedEventArgs args) =>
        RefreshSessions();

    private void OnCurrentSessionChanged(GlobalSystemMediaTransportControlsSessionManager sender, CurrentSessionChangedEventArgs args) =>
        QueueNotify();

    private void RefreshSessions()
    {
        var manager = _manager;
        if (manager is null || _disposed)
        {
            return;
        }

        IReadOnlyList<GlobalSystemMediaTransportControlsSession> sessions;
        try
        {
            sessions = manager.GetSessions();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "GetSessions failed");
            return;
        }

        List<SessionTracker> created;
        lock (_gate)
        {
            var previous = _trackers;
            var occurrences = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            created = new List<SessionTracker>(sessions.Count);

            foreach (var session in sessions)
            {
                string appId;
                try
                {
                    appId = session.SourceAppUserModelId ?? string.Empty;
                }
                catch
                {
                    continue;
                }

                occurrences.TryGetValue(appId, out var index);
                occurrences[appId] = index + 1;

                // Stable key per app (+ index when an app owns several sessions) keeps rows from flickering.
                var key = $"{appId}#{index}";
                var old = previous.FirstOrDefault(t => t.Key == key);
                created.Add(new SessionTracker(this, session, key, appId, old));
            }

            foreach (var tracker in previous)
            {
                tracker.Detach();
            }

            _trackers = created;
        }

        foreach (var tracker in created)
        {
            tracker.Attach();
        }

        QueueNotify();
    }

    public async Task TogglePlayPauseAsync(string key)
    {
        var tracker = Find(key);
        if (tracker is null)
        {
            return;
        }

        try
        {
            await tracker.Session.TryTogglePlayPauseAsync();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "TryTogglePlayPauseAsync failed");
        }
    }

    public async Task PauseAsync(string key)
    {
        var tracker = Find(key);
        if (tracker is null)
        {
            return;
        }

        try
        {
            if (!await tracker.Session.TryPauseAsync() && tracker.IsPlaying)
            {
                await tracker.Session.TryTogglePlayPauseAsync();
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "TryPauseAsync failed");
        }
    }

    public async Task SkipAsync(string key, bool next)
    {
        var tracker = Find(key);
        if (tracker is null)
        {
            return;
        }

        try
        {
            _ = next ? await tracker.Session.TrySkipNextAsync() : await tracker.Session.TrySkipPreviousAsync();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Skip failed");
        }
    }

    public async Task SeekAsync(string key, TimeSpan position)
    {
        var tracker = Find(key);
        if (tracker is null)
        {
            return;
        }

        try
        {
            var start = tracker.Session.GetTimelineProperties().StartTime;
            await tracker.Session.TryChangePlaybackPositionAsync((start + position).Ticks);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Seek failed");
        }
    }

    private SessionTracker? Find(string key)
    {
        lock (_gate)
        {
            return _trackers.FirstOrDefault(t => t.Key == key);
        }
    }

    internal void QueueNotify()
    {
        if (_disposed || Interlocked.Exchange(ref _notifyQueued, 1) == 1)
        {
            return;
        }

        _ = Task.Delay(30).ContinueWith(
            _ =>
            {
                Volatile.Write(ref _notifyQueued, 0);
                if (!_disposed)
                {
                    SessionsUpdated?.Invoke(Snapshot());
                }
            },
            TaskScheduler.Default);
    }

    private IReadOnlyList<MediaSessionSnapshot> Snapshot()
    {
        lock (_gate)
        {
            return _trackers
                .Select(t => new MediaSessionSnapshot(
                    t.Key, t.AppId, t.Title, t.Artist, t.IsPlaying, t.CanPlayPause, t.Thumbnail,
                    t.CanSkipPrevious, t.CanSkipNext, t.Timeline))
                .ToList();
        }
    }

    public void Dispose()
    {
        _disposed = true;
        if (_manager is not null)
        {
            try
            {
                _manager.SessionsChanged -= OnSessionsChanged;
                _manager.CurrentSessionChanged -= OnCurrentSessionChanged;
            }
            catch
            {
                // Ignore.
            }
        }

        lock (_gate)
        {
            foreach (var tracker in _trackers)
            {
                tracker.Detach();
            }

            _trackers.Clear();
        }
    }

    private static async Task<byte[]?> ReadThumbnailAsync(IRandomAccessStreamReference? reference)
    {
        if (reference is null)
        {
            return null;
        }

        try
        {
            using var stream = await reference.OpenReadAsync();
            if (stream.Size == 0 || stream.Size > 4_000_000)
            {
                return null;
            }

            using var managed = stream.AsStreamForRead();
            using var buffer = new MemoryStream();
            await managed.CopyToAsync(buffer);
            return buffer.ToArray();
        }
        catch
        {
            return null;
        }
    }

    private sealed class SessionTracker
    {
        private readonly MediaSessionService _owner;
        private string? _thumbnailFor;
        private int _version;
        private volatile bool _attached;

        public SessionTracker(
            MediaSessionService owner,
            GlobalSystemMediaTransportControlsSession session,
            string key,
            string appId,
            SessionTracker? previous)
        {
            _owner = owner;
            Session = session;
            Key = key;
            AppId = appId;
            if (previous is not null)
            {
                Title = previous.Title;
                Artist = previous.Artist;
                IsPlaying = previous.IsPlaying;
                CanPlayPause = previous.CanPlayPause;
                CanSkipPrevious = previous.CanSkipPrevious;
                CanSkipNext = previous.CanSkipNext;
                Timeline = previous.Timeline;
                Thumbnail = previous.Thumbnail;
                _thumbnailFor = previous._thumbnailFor;
            }
        }

        public GlobalSystemMediaTransportControlsSession Session { get; }

        public string Key { get; }

        public string AppId { get; }

        public string Title { get; private set; } = string.Empty;

        public string Artist { get; private set; } = string.Empty;

        public bool IsPlaying { get; private set; }

        public bool CanPlayPause { get; private set; } = true;

        public byte[]? Thumbnail { get; private set; }

        public bool CanSkipPrevious { get; private set; }

        public bool CanSkipNext { get; private set; }

        public MediaTimeline? Timeline { get; private set; }

        private bool _canSeek;

        public void Attach()
        {
            _attached = true;
            try
            {
                Session.PlaybackInfoChanged += OnPlaybackInfoChanged;
                Session.MediaPropertiesChanged += OnMediaPropertiesChanged;
                Session.TimelinePropertiesChanged += OnTimelinePropertiesChanged;
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Session subscribe failed");
            }

            UpdatePlayback();
            UpdateTimeline();
            _ = UpdatePropertiesAsync();
        }

        public void Detach()
        {
            _attached = false;
            try
            {
                Session.PlaybackInfoChanged -= OnPlaybackInfoChanged;
                Session.MediaPropertiesChanged -= OnMediaPropertiesChanged;
                Session.TimelinePropertiesChanged -= OnTimelinePropertiesChanged;
            }
            catch
            {
                // Session already gone.
            }
        }

        private void OnPlaybackInfoChanged(GlobalSystemMediaTransportControlsSession sender, PlaybackInfoChangedEventArgs args)
        {
            UpdatePlayback();
            UpdateTimeline(); // play/pause re-anchors the position
            _owner.QueueNotify();
        }

        private void OnTimelinePropertiesChanged(GlobalSystemMediaTransportControlsSession sender, TimelinePropertiesChangedEventArgs args)
        {
            UpdateTimeline();
            _owner.QueueNotify();
        }

        private void UpdateTimeline()
        {
            try
            {
                var t = Session.GetTimelineProperties();
                var duration = t.EndTime - t.StartTime;
                if (duration <= TimeSpan.Zero)
                {
                    Timeline = null;
                    return;
                }

                var position = t.Position - t.StartTime;
                if (position < TimeSpan.Zero)
                {
                    position = TimeSpan.Zero;
                }

                // Some apps never set LastUpdatedTime; treat their position as current.
                var updated = t.LastUpdatedTime.Year < 2000 ? DateTimeOffset.UtcNow : t.LastUpdatedTime;
                Timeline = new MediaTimeline(position, duration, updated, _canSeek);
            }
            catch
            {
                // Session closed between event and read.
            }
        }

        private void OnMediaPropertiesChanged(GlobalSystemMediaTransportControlsSession sender, MediaPropertiesChangedEventArgs args) =>
            _ = UpdatePropertiesAsync();

        private void UpdatePlayback()
        {
            try
            {
                var info = Session.GetPlaybackInfo();
                IsPlaying = info.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
                var controls = info.Controls;
                CanPlayPause = controls.IsPlayPauseToggleEnabled || controls.IsPlayEnabled || controls.IsPauseEnabled;
                CanSkipPrevious = controls.IsPreviousEnabled;
                CanSkipNext = controls.IsNextEnabled;
                _canSeek = controls.IsPlaybackPositionEnabled;
            }
            catch
            {
                // Session closed between event and read.
            }
        }

        private async Task UpdatePropertiesAsync()
        {
            var version = Interlocked.Increment(ref _version);
            try
            {
                var properties = await Session.TryGetMediaPropertiesAsync();
                if (properties is null || version != Volatile.Read(ref _version) || !_attached)
                {
                    return;
                }

                var title = properties.Title ?? string.Empty;
                var artist = properties.Artist;
                if (string.IsNullOrWhiteSpace(artist))
                {
                    artist = properties.AlbumArtist ?? string.Empty;
                }

                Title = title;
                Artist = artist;

                var thumbnailKey = title + "\u001f" + artist;
                if (thumbnailKey != _thumbnailFor)
                {
                    _thumbnailFor = thumbnailKey;
                    Thumbnail = await ReadThumbnailAsync(properties.Thumbnail);
                }

                _owner.QueueNotify();
            }
            catch (Exception ex)
            {
                Log.Error(ex, $"Media properties read failed for {AppId}");
            }
        }
    }
}
