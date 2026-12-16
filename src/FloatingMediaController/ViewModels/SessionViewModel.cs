using System.Windows.Input;
using System.Windows.Media;
using FloatingMediaController.Infrastructure;
using FloatingMediaController.Services;

namespace FloatingMediaController.ViewModels;

public enum SessionKind
{
    /// <summary>A GSMTC session (VLC 4, Spotify, Media Player, Firefox, browsers without the extension…).</summary>
    MediaSession,

    /// <summary>An individual browser tab reported by the companion extension.</summary>
    BrowserTab,

    /// <summary>A known local player that has a WASAPI session but no GSMTC integration (e.g. VLC 3, MPC-HC).</summary>
    AudioOnly,
}

public interface ISessionController
{
    void TogglePlay(SessionViewModel session);

    void SetVolume(SessionViewModel session, double level);

    void SetMute(SessionViewModel session, bool muted);

    void Skip(SessionViewModel session, bool next);

    void Seek(SessionViewModel session, TimeSpan position);
}

/// <summary>One stacked row in the widget.</summary>
public sealed class SessionViewModel : ObservableObject
{
    private const string GlyphPlay = "";
    private const string GlyphPause = "";
    private const string GlyphVolume = "";
    private const string GlyphMuted = "";

    // Ignore echoes from the source for a moment after the user acts, so sliders don't jump back.
    private static readonly TimeSpan UserGrace = TimeSpan.FromMilliseconds(700);

    private readonly ISessionController _controller;
    private string _title = string.Empty;
    private string _subtitle = string.Empty;
    private string _monogram = "?";
    private ImageSource? _icon;
    private ImageSource? _artwork;
    private bool _thumbnailsEnabled = true;
    private SourceCategory _category = SourceCategory.Media;
    private bool _isPlaying;
    private bool _canPlayPause = true;
    private bool _hasVolume;
    private bool _isMuted;
    private double _volume = 100;
    private DateTime _lastUserVolume;
    private DateTime _lastUserMute;
    private DateTime _lastUserPlay;
    private bool _canSkipPrevious;
    private bool _canSkipNext;
    private bool _hasTimeline;
    private bool _canSeek;
    private double _durationSeconds;
    private double _positionSeconds;
    private double _anchorSeconds;
    private DateTimeOffset _anchorTime;
    private bool _isSeeking;
    private DateTime _lastUserSeek;

    public SessionViewModel(string key, SessionKind kind, ISessionController controller)
    {
        Key = key;
        Kind = kind;
        _controller = controller;
        TogglePlayCommand = new RelayCommand(_ => _controller.TogglePlay(this), _ => CanPlayPause);
        ToggleMuteCommand = new RelayCommand(_ => SetMuteByUser(!IsMuted), _ => HasVolume);
        PreviousCommand = new RelayCommand(_ => _controller.Skip(this, next: false), _ => CanSkipPrevious);
        NextCommand = new RelayCommand(_ => _controller.Skip(this, next: true), _ => CanSkipNext);
    }

    public string Key { get; }

    public SessionKind Kind { get; }

    // ---- routing data (not bound) ----

    public string? MediaKey { get; set; }

    public int ConnectionId { get; set; }

    public long TabId { get; set; }

    public IReadOnlyCollection<uint> Pids { get; set; } = Array.Empty<uint>();

    public string? IconKey { get; set; }

    /// <summary>The processes whose sound this row is: its app's, or for a tab its whole browser's.</summary>
    public IReadOnlyCollection<uint> OutputPids { get; set; } = Array.Empty<uint>();

    /// <summary>Title of the row's device menu.</summary>
    public string OutputOwner { get; set; } = "Play on";

    // ---- bound state ----

    public ICommand TogglePlayCommand { get; }

    public ICommand ToggleMuteCommand { get; }

    public ICommand PreviousCommand { get; }

    public ICommand NextCommand { get; }

    private bool _canChooseDevice;

    /// <summary>There is more than one output device, and Windows knows this row's sound.</summary>
    public bool CanChooseDevice
    {
        get => _canChooseDevice;
        set => SetProperty(ref _canChooseDevice, value);
    }

    public bool CanSkipPrevious
    {
        get => _canSkipPrevious;
        set
        {
            if (SetProperty(ref _canSkipPrevious, value))
            {
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public bool CanSkipNext
    {
        get => _canSkipNext;
        set
        {
            if (SetProperty(ref _canSkipNext, value))
            {
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    /// <summary>True when the source reports a finite length: shows the progress bar.</summary>
    public bool HasTimeline
    {
        get => _hasTimeline;
        private set => SetProperty(ref _hasTimeline, value);
    }

    public bool CanSeek
    {
        get => _canSeek;
        private set => SetProperty(ref _canSeek, value);
    }

    public double DurationSeconds
    {
        get => _durationSeconds;
        private set
        {
            if (SetProperty(ref _durationSeconds, value))
            {
                OnPropertyChanged(nameof(DurationText));
            }
        }
    }

    /// <summary>Shown position in seconds; while the user drags the bar it follows the drag instead.</summary>
    public double PositionSeconds
    {
        get => _positionSeconds;
        set
        {
            if (SetProperty(ref _positionSeconds, value))
            {
                OnPropertyChanged(nameof(PositionText));
            }
        }
    }

    public string PositionText => FormatTime(_positionSeconds);

    public string DurationText => FormatTime(_durationSeconds);

    // Post text used as a page title (X, Instagram…) can span many lines: rows show it on one.
    public string Title
    {
        get => _title;
        set => SetProperty(ref _title, TextUtil.OneLine(value));
    }

    public string Subtitle
    {
        get => _subtitle;
        set => SetProperty(ref _subtitle, TextUtil.OneLine(value));
    }

    public string Monogram
    {
        get => _monogram;
        set => SetProperty(ref _monogram, value);
    }

    /// <summary>The source's identity: the site's favicon for a tab, the app's own icon otherwise.</summary>
    public ImageSource? Icon
    {
        get => _icon;
        set
        {
            if (SetProperty(ref _icon, value))
            {
                WhenLoaded(value);
                RaiseImageProperties();
            }
        }
    }

    /// <summary>Album art or video thumbnail of what is playing, when the source provides one.</summary>
    public ImageSource? Artwork
    {
        get => _artwork;
        set
        {
            if (SetProperty(ref _artwork, value))
            {
                WhenLoaded(value);
                RaiseImageProperties();
            }
        }
    }

    /// <summary>Which artwork is loaded, so it is fetched/decoded once per track.</summary>
    public string? ArtworkKey { get; set; }

    /// <summary>Thumbnails setting: artwork when available, otherwise (and when off) the identity icon.</summary>
    public bool ThumbnailsEnabled
    {
        get => _thumbnailsEnabled;
        set
        {
            if (SetProperty(ref _thumbnailsEnabled, value))
            {
                RaiseImageProperties();
            }
        }
    }

    public bool ShowArtwork => _thumbnailsEnabled && IconService.IsLoaded(_artwork);

    /// <summary>The first letter stands in for an icon that is missing, still loading, or could not be loaded.</summary>
    public bool ShowMonogram => !ShowArtwork && !IconService.IsLoaded(_icon);

    /// <summary>Images from the web arrive later, or not at all.</summary>
    private void WhenLoaded(ImageSource? image)
    {
        if (image is System.Windows.Media.Imaging.BitmapImage { IsFrozen: false, IsDownloading: true } bitmap)
        {
            bitmap.DownloadCompleted += (_, _) => RaiseImageProperties();
            bitmap.DownloadFailed += (_, _) => RaiseImageProperties();
            bitmap.DecodeFailed += (_, _) => RaiseImageProperties();
        }
    }

    /// <summary>The small identity icon shown in the row's image slot when no artwork is shown.</summary>
    public ImageSource? DisplayIcon => ShowArtwork ? null : _icon;

    /// <summary>With artwork shown, the identity icon stays visible as a small badge on its corner.</summary>
    public ImageSource? BadgeIcon => ShowArtwork ? _icon : null;

    public SourceCategory Category
    {
        get => _category;
        set
        {
            if (SetProperty(ref _category, value))
            {
                OnPropertyChanged(nameof(IsCall));
            }
        }
    }

    public bool IsCall => _category == SourceCategory.Call;

    /// <summary>Pause all only touches rows that can really be paused (not calls, VMs or arbitrary apps).</summary>
    public bool IsBulkPausable => _canPlayPause && _category is SourceCategory.Media or SourceCategory.Player;

    private void RaiseImageProperties()
    {
        OnPropertyChanged(nameof(ShowArtwork));
        OnPropertyChanged(nameof(ShowMonogram));
        OnPropertyChanged(nameof(DisplayIcon));
        OnPropertyChanged(nameof(BadgeIcon));
    }

    public bool IsPlaying
    {
        get => _isPlaying;
        private set
        {
            if (_isPlaying != value && HasTimeline && !_isSeeking)
            {
                // Freeze or restart the extrapolated position from where it is now.
                Tick();
                _anchorSeconds = _positionSeconds;
                _anchorTime = DateTimeOffset.UtcNow;
            }

            if (SetProperty(ref _isPlaying, value))
            {
                OnPropertyChanged(nameof(PlayGlyph));
                OnPropertyChanged(nameof(PlayToolTip));
            }
        }
    }

    public string PlayGlyph => IsPlaying ? GlyphPause : GlyphPlay;

    public string PlayToolTip => IsPlaying ? "Pause" : "Play";

    public bool CanPlayPause
    {
        get => _canPlayPause;
        set => SetProperty(ref _canPlayPause, value);
    }

    public bool HasVolume
    {
        get => _hasVolume;
        set
        {
            if (SetProperty(ref _hasVolume, value))
            {
                OnPropertyChanged(nameof(VolumeText));
            }
        }
    }

    public bool IsMuted
    {
        get => _isMuted;
        private set
        {
            if (SetProperty(ref _isMuted, value))
            {
                OnPropertyChanged(nameof(MuteGlyph));
            }
        }
    }

    public string MuteGlyph => IsMuted ? GlyphMuted : GlyphVolume;

    /// <summary>0–100. Setting it from the UI pushes the change to the source immediately.</summary>
    public double Volume
    {
        get => _volume;
        set
        {
            var clamped = Math.Clamp(Math.Round(value), 0, 100);
            if (SetProperty(ref _volume, clamped))
            {
                OnPropertyChanged(nameof(VolumeText));
                _lastUserVolume = DateTime.UtcNow;
                _controller.SetVolume(this, clamped / 100.0);
            }
        }
    }

    public string VolumeText => HasVolume ? $"{_volume:0}%" : "—";

    // ---- user actions ----

    public void NudgeVolume(int delta)
    {
        if (HasVolume)
        {
            Volume = _volume + delta;
        }
    }

    public void SetMuteByUser(bool muted)
    {
        _lastUserMute = DateTime.UtcNow;
        IsMuted = muted;
        _controller.SetMute(this, muted);
    }

    public void SetPlayingOptimistic(bool playing)
    {
        _lastUserPlay = DateTime.UtcNow;
        IsPlaying = playing;
    }

    // ---- updates coming from Windows / the extension ----

    public void UpdateVolumeFromSource(double volume0To100)
    {
        if (DateTime.UtcNow - _lastUserVolume < UserGrace)
        {
            return;
        }

        var clamped = Math.Clamp(Math.Round(volume0To100), 0, 100);
        if (SetProperty(ref _volume, clamped, nameof(Volume)))
        {
            OnPropertyChanged(nameof(VolumeText));
        }
    }

    public void UpdateMuteFromSource(bool muted)
    {
        if (DateTime.UtcNow - _lastUserMute >= UserGrace)
        {
            IsMuted = muted;
        }
    }

    public void UpdatePlayingFromSource(bool playing)
    {
        if (DateTime.UtcNow - _lastUserPlay >= UserGrace)
        {
            IsPlaying = playing;
        }
    }

    public void RefreshVolumeText() => OnPropertyChanged(nameof(VolumeText));

    // ---- timeline ----

    public void UpdateTimelineFromSource(TimeSpan? position, TimeSpan? duration, DateTimeOffset updatedAt, bool canSeek)
    {
        if (position is null || duration is null || duration.Value <= TimeSpan.Zero)
        {
            HasTimeline = false;
            return;
        }

        HasTimeline = true;
        CanSeek = canSeek;
        DurationSeconds = Math.Round(duration.Value.TotalSeconds);

        // Right after a seek the source may still report the old position: keep ours briefly.
        if (DateTime.UtcNow - _lastUserSeek < TimeSpan.FromSeconds(1.5))
        {
            return;
        }

        _anchorSeconds = position.Value.TotalSeconds;
        _anchorTime = updatedAt;
        Tick();
    }

    /// <summary>Advances the shown position while playing (sources only report it on changes).</summary>
    public void Tick()
    {
        if (!HasTimeline || _isSeeking)
        {
            return;
        }

        var seconds = _anchorSeconds;
        if (IsPlaying)
        {
            seconds += Math.Max(0, (DateTimeOffset.UtcNow - _anchorTime).TotalSeconds);
        }

        PositionSeconds = Math.Clamp(Math.Floor(seconds), 0, _durationSeconds);
    }

    public void BeginSeek() => _isSeeking = CanSeek && HasTimeline;

    public void CommitSeek(double seconds)
    {
        if (!_isSeeking)
        {
            return;
        }

        _isSeeking = false;
        var target = Math.Clamp(seconds, 0, _durationSeconds);
        _lastUserSeek = DateTime.UtcNow;
        _anchorSeconds = target;
        _anchorTime = DateTimeOffset.UtcNow;
        PositionSeconds = Math.Floor(target);
        _controller.Seek(this, TimeSpan.FromSeconds(target));
    }

    private static string FormatTime(double seconds)
    {
        var t = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : t.ToString(@"m\:ss");
    }
}
