using System.Windows.Input;
using System.Windows.Media;
using FloatingMediaController.Infrastructure;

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
    private bool _isPlaying;
    private bool _canPlayPause = true;
    private bool _hasVolume;
    private bool _isMuted;
    private double _volume = 100;
    private DateTime _lastUserVolume;
    private DateTime _lastUserMute;
    private DateTime _lastUserPlay;

    public SessionViewModel(string key, SessionKind kind, ISessionController controller)
    {
        Key = key;
        Kind = kind;
        _controller = controller;
        TogglePlayCommand = new RelayCommand(_ => _controller.TogglePlay(this), _ => CanPlayPause);
        ToggleMuteCommand = new RelayCommand(_ => SetMuteByUser(!IsMuted), _ => HasVolume);
    }

    public string Key { get; }

    public SessionKind Kind { get; }

    // ---- routing data (not bound) ----

    public string? MediaKey { get; set; }

    public int ConnectionId { get; set; }

    public long TabId { get; set; }

    public IReadOnlyCollection<uint> Pids { get; set; } = Array.Empty<uint>();

    public string? IconKey { get; set; }

    // ---- bound state ----

    public ICommand TogglePlayCommand { get; }

    public ICommand ToggleMuteCommand { get; }

    public string Title
    {
        get => _title;
        set => SetProperty(ref _title, value);
    }

    public string Subtitle
    {
        get => _subtitle;
        set => SetProperty(ref _subtitle, value);
    }

    public string Monogram
    {
        get => _monogram;
        set => SetProperty(ref _monogram, value);
    }

    public ImageSource? Icon
    {
        get => _icon;
        set => SetProperty(ref _icon, value);
    }

    public bool IsPlaying
    {
        get => _isPlaying;
        private set
        {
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
}
