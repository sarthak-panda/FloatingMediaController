using System.Runtime.InteropServices;
using FloatingMediaController.Infrastructure;
using FloatingMediaController.Interop;

namespace FloatingMediaController.Services;

public sealed record AudioSessionSnapshot(
    string Id,
    uint ProcessId,
    string ProcessName,
    string? PackageFamilyName,
    string? ExePath,
    float Volume,
    bool IsMuted,
    bool IsActive)
{
    /// <summary>
    /// There is something to hear. IsActive only says that a stream is open: browsers, call apps and games keep one
    /// open with nothing in it. Only known for the processes given to <see cref="AudioMixerService.Listen"/>.
    /// </summary>
    public bool IsSounding { get; init; }
}

/// <summary>An output device that is plugged in and enabled.</summary>
public sealed record OutputDevice(string Id, string Name);

/// <summary>The output devices to choose from, and the one everything plays on by default.</summary>
public sealed record OutputDevices(IReadOnlyList<OutputDevice> All, string? DefaultId);

/// <summary>The default output device as a whole: what the keyboard's mute and volume keys change.</summary>
public sealed record SystemOutput(bool IsMuted, float Volume)
{
    /// <summary>Nothing can be heard, whatever the individual apps and tabs are set to.</summary>
    public bool IsSilent => IsMuted || IsVolumeZero;

    /// <summary>Below half a percent Windows shows 0.</summary>
    public bool IsVolumeZero => Volume < 0.005f;
}

/// <summary>
/// Per-application volume via Windows Core Audio (the same sessions the Windows Volume Mixer shows).
/// All COM objects live on one dedicated MTA thread; notifications are event-driven
/// (IMMNotificationClient, IAudioSessionNotification, IAudioSessionEvents). Only the sound level has no event: it is
/// read four times a second, for the few processes whose row depends on it and only while they have a stream open.
/// </summary>
public sealed class AudioMixerService : IDisposable
{
    // Tags our own SetMasterVolume/SetMute calls so their echo events can be ignored.
    private static Guid s_eventContext = Guid.NewGuid();

    private readonly MtaWorker _worker = new("FMC.CoreAudio");
    private readonly Dictionary<string, DeviceEntry> _devices = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SessionEntry> _sessions = new(StringComparer.Ordinal);
    private readonly Dictionary<uint, (float? Level, bool? Muted)> _wanted = new(); // per process, set from the widget
    private IMMDeviceEnumerator? _enumerator;
    private DeviceNotificationClient? _deviceClient;
    private string? _outputId; // default output device
    private IAudioEndpointVolume? _output;
    private EndpointVolumeClient? _outputClient;
    private SystemOutput? _lastOutput;
    private bool _notifyQueued; // worker thread only
    private HashSet<uint> _listenTo = new(); // worker thread only
    private readonly Timer _meterTimer;
    private bool _metering; // worker thread only
    private volatile bool _disposed;

    /// <summary>Raised on the audio worker thread with a full snapshot after any change.</summary>
    public event Action<IReadOnlyList<AudioSessionSnapshot>>? AudioUpdated;

    /// <summary>Raised on the audio worker thread when the default output's mute or volume changes (null: no output).</summary>
    public event Action<SystemOutput?>? OutputChanged;

    /// <summary>Raised on the audio worker thread when an output device comes or goes, or another becomes the default.</summary>
    public event Action<OutputDevices>? DevicesChanged;

    public AudioMixerService() => _meterTimer = new Timer(_ => Post(ReadMeters));

    public void Start() => Post(Initialize);

    /// <summary>Chooses the processes whose sound level is watched (see <see cref="AudioSessionSnapshot.IsSounding"/>).</summary>
    public void Listen(IReadOnlyCollection<uint> processIds) => Post(() =>
    {
        _listenTo = new HashSet<uint>(processIds);
        UpdateMetering();
    });

    /// <summary>Forgets every device and session and lists them again. Levels set from the widget are kept.</summary>
    public void Refresh() => Post(() =>
    {
        ForgetAll();
        _lastOutput = null;
        RefreshDevices();
    });

    /// <summary>The volume of the default output device: the one the keyboard's volume keys change.</summary>
    public void SetOutputVolume(float level) => Post(() =>
    {
        _output?.SetMasterVolumeLevelScalar(Math.Clamp(level, 0f, 1f), ref s_eventContext);
        ReadOutput();
    });

    public void SetOutputMute(bool muted) => Post(() =>
    {
        _output?.SetMute(muted, ref s_eventContext);
        ReadOutput();
    });

    public void SetVolume(IReadOnlyCollection<uint> processIds, float level)
    {
        if (processIds.Count == 0)
        {
            return;
        }

        level = Math.Clamp(level, 0f, 1f);
        Post(() =>
        {
            foreach (var pid in processIds)
            {
                _wanted[pid] = (level, _wanted.TryGetValue(pid, out var w) ? w.Muted : null);
            }

            foreach (var session in _sessions.Values)
            {
                if (!processIds.Contains(session.ProcessId))
                {
                    continue;
                }

                if (session.Volume.SetLevel(level))
                {
                    session.Level = level;
                }
            }

            QueueNotify();
        });
    }

    public void SetMute(IReadOnlyCollection<uint> processIds, bool muted)
    {
        if (processIds.Count == 0)
        {
            return;
        }

        Post(() =>
        {
            foreach (var pid in processIds)
            {
                _wanted[pid] = (_wanted.TryGetValue(pid, out var w) ? w.Level : null, muted);
            }

            foreach (var session in _sessions.Values)
            {
                if (processIds.Contains(session.ProcessId) && session.Volume.SetMute(muted))
                {
                    session.Muted = muted;
                }
            }

            QueueNotify();
        });
    }

    /// <summary>Makes the default output audible again: unmutes it and, if its volume is 0, raises it to a quiet level.</summary>
    public void RestoreOutput(float levelIfZero) => Post(() =>
    {
        if (_output is null)
        {
            return;
        }

        if (_output.GetMasterVolumeLevelScalar(out var level) >= 0 && new SystemOutput(false, level).IsVolumeZero)
        {
            _output.SetMasterVolumeLevelScalar(Math.Clamp(levelIfZero, 0f, 1f), ref s_eventContext);
        }

        _output.SetMute(false, ref s_eventContext);
        ReadOutput();
    });

    internal void Post(Action action)
    {
        if (!_disposed)
        {
            _worker.Post(action);
        }
    }

    // ---------------------------------------------------------------- worker thread only

    private void Initialize()
    {
        _enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
        _deviceClient = new DeviceNotificationClient(this);
        var hr = _enumerator.RegisterEndpointNotificationCallback(_deviceClient);
        if (hr < 0)
        {
            Log.Info($"RegisterEndpointNotificationCallback hr=0x{hr:X8}");
        }

        RefreshDevices();
    }

    internal void RefreshDevices()
    {
        if (_enumerator is null || _disposed)
        {
            return;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (_enumerator.EnumAudioEndpoints(EDataFlow.Render, CoreAudioConstants.DEVICE_STATE_ACTIVE, out var collection) < 0 || collection is null)
        {
            return;
        }

        try
        {
            collection.GetCount(out var count);
            for (uint i = 0; i < count; i++)
            {
                if (collection.Item(i, out var device) < 0 || device is null)
                {
                    continue;
                }

                if (device.GetId(out var id) < 0 || id is null)
                {
                    continue;
                }

                seen.Add(id);
                if (!_devices.ContainsKey(id))
                {
                    AddDevice(id, device);
                }
            }
        }
        finally
        {
            Marshal.ReleaseComObject(collection);
        }

        foreach (var stale in _devices.Keys.Where(k => !seen.Contains(k)).ToList())
        {
            RemoveDevice(stale);
        }

        TrackDefaultOutput();
        DevicesChanged?.Invoke(new OutputDevices(
            _devices.Values.Select(d => new OutputDevice(d.Id, d.Name)).OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase).ToList(),
            _outputId));
        QueueNotify();
    }

    private static string NameOf(IMMDevice device)
    {
        // PKEY_Device_FriendlyName: "Headphones (WH-1000XM4)".
        var key = new PropertyKey { FormatId = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), PropertyId = 14 };
        if (device.OpenPropertyStore(0 /* STGM_READ */, out var store) < 0 || store is null || store.GetValue(ref key, out var value) < 0)
        {
            return "Unknown device";
        }

        var name = value.Text;
        PropVariant.PropVariantClear(ref value);
        return string.IsNullOrWhiteSpace(name) ? "Unknown device" : name;
    }

    /// <summary>Follows the default output device (it changes when headphones are plugged in, for example).</summary>
    private void TrackDefaultOutput()
    {
        string? id = null;
        if (_enumerator!.GetDefaultAudioEndpoint(EDataFlow.Render, ERole.Multimedia, out var device) >= 0 && device is not null)
        {
            device.GetId(out id);
        }

        if (id != _outputId || _output is null)
        {
            ReleaseOutput();
            var iid = typeof(IAudioEndpointVolume).GUID;
            if (id is not null && device!.Activate(ref iid, CoreAudioConstants.CLSCTX_ALL, IntPtr.Zero, out var instance) >= 0 &&
                instance is IAudioEndpointVolume output)
            {
                _outputId = id;
                _output = output;
                _outputClient = new EndpointVolumeClient(this);
                var hr = output.RegisterControlChangeNotify(_outputClient);
                if (hr < 0)
                {
                    Log.Info($"RegisterControlChangeNotify hr=0x{hr:X8}");
                }
            }
        }

        ReadOutput();
    }

    private void ReleaseOutput()
    {
        if (_output is not null && _outputClient is not null)
        {
            try
            {
                _output.UnregisterControlChangeNotify(_outputClient);
            }
            catch
            {
                // Device gone.
            }
        }

        _output = null;
        _outputClient = null;
        _outputId = null;
    }

    internal void ReadOutput()
    {
        SystemOutput? now = null;
        if (_output is not null && _output.GetMute(out var muted) >= 0 && _output.GetMasterVolumeLevelScalar(out var level) >= 0)
        {
            now = new SystemOutput(muted, level);
        }

        if (now != _lastOutput)
        {
            _lastOutput = now;
            OutputChanged?.Invoke(now);
        }
    }

    private void AddDevice(string id, IMMDevice device)
    {
        var iid = typeof(IAudioSessionManager2).GUID;
        if (device.Activate(ref iid, CoreAudioConstants.CLSCTX_ALL, IntPtr.Zero, out var instance) < 0 ||
            instance is not IAudioSessionManager2 manager)
        {
            return;
        }

        var notification = new SessionNotificationClient(this, id);
        if (manager.RegisterSessionNotification(notification) < 0)
        {
            Log.Info($"RegisterSessionNotification failed for {id}");
        }

        _devices[id] = new DeviceEntry(id, NameOf(device), device, manager, notification);

        // Enumerating once is also required before Windows starts delivering OnSessionCreated.
        if (manager.GetSessionEnumerator(out var enumerator) >= 0 && enumerator is not null)
        {
            try
            {
                enumerator.GetCount(out var sessionCount);
                for (var i = 0; i < sessionCount; i++)
                {
                    if (enumerator.GetSession(i, out var control) >= 0 && control is not null)
                    {
                        AddSession(id, control);
                    }
                }
            }
            finally
            {
                Marshal.ReleaseComObject(enumerator);
            }
        }
    }

    private void RemoveDevice(string id)
    {
        if (!_devices.Remove(id, out var entry))
        {
            return;
        }

        try
        {
            entry.Manager.UnregisterSessionNotification(entry.Notification);
        }
        catch
        {
            // Device gone.
        }

        foreach (var key in _sessions.Values.Where(s => s.DeviceId == id).Select(s => s.Key).ToList())
        {
            RemoveSession(key);
        }
    }

    internal void AddSession(string deviceId, IAudioSessionControl control)
    {
        // NOTE: session RCWs are never explicitly released — the runtime may hand back the same
        // RCW for the same native object, and ReleaseComObject on a duplicate would kill the live one.
        if (!_devices.ContainsKey(deviceId) || control is not IAudioSessionControl2 control2)
        {
            return;
        }

        if (control2.IsSystemSoundsSession() == 0)
        {
            return;
        }

        control2.GetProcessId(out var pid);
        if (control2.GetSessionInstanceIdentifier(out var instance) < 0 || string.IsNullOrEmpty(instance))
        {
            return;
        }

        var key = deviceId + "|" + instance;
        if (_sessions.ContainsKey(key))
        {
            return;
        }

        SessionVolume? volume = control switch
        {
            ISimpleAudioVolume simple => new SimpleSessionVolume(simple),
            IChannelAudioVolume channels => new ChannelSessionVolume(channels),
            _ => null,
        };
        if (volume is null)
        {
            return;
        }

        control.GetState(out var state);
        if (state == AudioSessionState.Expired)
        {
            return;
        }

        var (level, muted) = volume.Read();

        var process = ProcessInfoQuery.Query(pid);
        var entry = new SessionEntry(key, deviceId, control, volume, pid, process)
        {
            Level = level,
            Muted = muted,
            State = state,
        };
        entry.Events = new SessionEventsSink(this, key);
        control.RegisterAudioSessionNotification(entry.Events);
        ApplyWanted(entry);

        _sessions[key] = entry;
        QueueNotify();
    }

    /// <summary>
    /// Some players open a fresh audio session for every track, which starts at full volume. Re-apply the
    /// level the user chose in the widget for that process.
    /// </summary>
    private void ApplyWanted(SessionEntry entry)
    {
        if (!_wanted.TryGetValue(entry.ProcessId, out var wanted))
        {
            return;
        }

        if (wanted.Level is float level && Math.Abs(entry.Level - level) > 0.005f && entry.Volume.SetLevel(level))
        {
            entry.Level = level;
        }

        if (wanted.Muted is bool muted && entry.Muted != muted && entry.Volume.SetMute(muted))
        {
            entry.Muted = muted;
        }
    }

    internal void OnVolumeChanged(string key, float level, bool muted)
    {
        if (_sessions.TryGetValue(key, out var session))
        {
            // Changed outside the widget (e.g. the Windows mixer): that is now what the user wants.
            if (_wanted.ContainsKey(session.ProcessId))
            {
                _wanted[session.ProcessId] = (level, muted);
            }

            session.Level = level;
            session.Muted = muted;
            QueueNotify();
        }
    }

    /// <summary>Someone else changed per-channel volumes: re-read sessions that use them as their volume.</summary>
    internal void OnChannelVolumeChanged(string key)
    {
        if (_sessions.TryGetValue(key, out var session) && session.Volume is ChannelSessionVolume)
        {
            var (level, muted) = session.Volume.Read();
            OnVolumeChanged(key, level, muted);
        }
    }

    internal void OnStateChanged(string key, AudioSessionState state)
    {
        if (state == AudioSessionState.Expired)
        {
            RemoveSession(key);
            return;
        }

        if (_sessions.TryGetValue(key, out var session) && session.State != state)
        {
            session.State = state;
            QueueNotify();
        }
    }

    private void UpdateMetering()
    {
        var needed = _sessions.Values.Any(s => s.State == AudioSessionState.Active && _listenTo.Contains(s.ProcessId));
        if (needed != _metering)
        {
            _metering = needed;
            _meterTimer.Change(needed ? TimeSpan.Zero : Timeout.InfiniteTimeSpan, needed ? SoundMeter.Interval : Timeout.InfiniteTimeSpan);
        }
    }

    private void ReadMeters()
    {
        var changed = false;
        foreach (var session in _sessions.Values.Where(s => _listenTo.Contains(s.ProcessId)))
        {
            float? peak = session.Control is IAudioMeterInformation meter && meter.GetPeakValue(out var value) >= 0 ? value : null;
            changed |= session.Sound.Update(session.State == AudioSessionState.Active, peak, session.Muted || session.Level < 0.005f, DateTime.UtcNow);
        }

        if (changed)
        {
            QueueNotify();
        }
    }

    private static bool IsProcessAlive(uint processId)
    {
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById((int)processId);
            return !process.HasExited;
        }
        catch
        {
            return false;
        }
    }

    internal void RemoveSession(string key)
    {
        if (!_sessions.Remove(key, out var session))
        {
            return;
        }

        try
        {
            if (session.Events is not null)
            {
                session.Control.UnregisterAudioSessionNotification(session.Events);
            }
        }
        catch
        {
            // Session already torn down.
        }

        if (_wanted.ContainsKey(session.ProcessId) && !IsProcessAlive(session.ProcessId))
        {
            _wanted.Remove(session.ProcessId); // its id may be reused by an unrelated process
        }

        QueueNotify();
    }

    private void QueueNotify()
    {
        if (_notifyQueued)
        {
            return;
        }

        _notifyQueued = true;
        _worker.Post(() =>
        {
            _notifyQueued = false;
            UpdateMetering();
            var snapshot = _sessions.Values
                .Select(s => new AudioSessionSnapshot(
                    s.Key,
                    s.ProcessId,
                    s.Process.Name,
                    s.Process.PackageFamilyName,
                    s.Process.ExePath,
                    s.Level,
                    s.Muted,
                    s.State == AudioSessionState.Active)
                {
                    IsSounding = s.State == AudioSessionState.Active && s.Sound.IsSounding,
                })
                .ToList();
            AudioUpdated?.Invoke(snapshot);
        });
    }

    private void ForgetAll()
    {
        ReleaseOutput();
        foreach (var key in _sessions.Keys.ToList())
        {
            RemoveSession(key);
        }

        foreach (var id in _devices.Keys.ToList())
        {
            RemoveDevice(id);
        }
    }

    private void Cleanup()
    {
        ForgetAll();
        if (_enumerator is not null && _deviceClient is not null)
        {
            try
            {
                _enumerator.UnregisterEndpointNotificationCallback(_deviceClient);
            }
            catch
            {
                // Ignore.
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _meterTimer.Dispose();
        _worker.Post(Cleanup);
        _disposed = true;
        _worker.Dispose();
    }

    // ---------------------------------------------------------------- state holders

    private sealed record DeviceEntry(string Id, string Name, IMMDevice Device, IAudioSessionManager2 Manager, SessionNotificationClient Notification);

    private sealed class SessionEntry
    {
        public SessionEntry(string key, string deviceId, IAudioSessionControl control, SessionVolume volume, uint processId, ProcessInfo process)
        {
            Key = key;
            DeviceId = deviceId;
            Control = control;
            Volume = volume;
            ProcessId = processId;
            Process = process;
        }

        public string Key { get; }

        public string DeviceId { get; }

        public IAudioSessionControl Control { get; }

        public SessionVolume Volume { get; }

        public uint ProcessId { get; }

        public ProcessInfo Process { get; }

        public float Level { get; set; }

        public bool Muted { get; set; }

        public AudioSessionState State { get; set; }

        public SoundMeter Sound { get; } = new();

        public SessionEventsSink? Events { get; set; }
    }

    // ---------------------------------------------------------------- session volume access

    /// <summary>A session's app volume, through whichever interface the session control exposes.</summary>
    internal abstract class SessionVolume
    {
        public abstract (float Level, bool Muted) Read();

        public abstract bool SetLevel(float level);

        public abstract bool SetMute(bool muted);
    }

    /// <summary>The usual route: the same per-app volume the Windows volume mixer shows.</summary>
    internal sealed class SimpleSessionVolume(ISimpleAudioVolume volume) : SessionVolume
    {
        public override (float Level, bool Muted) Read()
        {
            volume.GetMasterVolume(out var level);
            volume.GetMute(out var muted);
            return (level, muted);
        }

        public override bool SetLevel(float level) => volume.SetMasterVolume(level, ref s_eventContext) >= 0;

        public override bool SetMute(bool muted) => volume.SetMute(muted, ref s_eventContext) >= 0;
    }

    /// <summary>
    /// Fallback for Windows builds whose session controls refuse ISimpleAudioVolume: scales the session's
    /// channel volumes (keeping their balance). Channels have no mute flag, so mute is "level 0" and the
    /// previous level is remembered for unmute.
    /// </summary>
    internal sealed class ChannelSessionVolume(IChannelAudioVolume channels) : SessionVolume
    {
        private bool _muted;
        private float _restoreLevel = 1f;

        public override (float Level, bool Muted) Read()
        {
            var levels = GetAll();
            var level = levels.Length == 0 ? 1f : levels.Max();
            if (_muted && level > 0.001f)
            {
                _muted = false; // raised elsewhere since we muted
            }

            return (_muted ? _restoreLevel : level, _muted);
        }

        public override bool SetLevel(float level)
        {
            if (_muted)
            {
                _restoreLevel = level; // applied on unmute, like a muted mixer slider
                return true;
            }

            return SetAll(level);
        }

        public override bool SetMute(bool muted)
        {
            if (muted == _muted)
            {
                return true;
            }

            if (muted)
            {
                var levels = GetAll();
                _restoreLevel = levels.Length == 0 ? 1f : Math.Max(levels.Max(), 0.01f);
                _muted = SetAll(0f);
                return _muted;
            }

            _muted = false;
            return SetAll(_restoreLevel);
        }

        private float[] GetAll()
        {
            if (channels.GetChannelCount(out var count) < 0 || count == 0 || count > 32)
            {
                return Array.Empty<float>();
            }

            var levels = new float[count];
            return channels.GetAllVolumes(count, levels) >= 0 ? levels : Array.Empty<float>();
        }

        private bool SetAll(float level)
        {
            var current = GetAll();
            if (current.Length == 0)
            {
                return false;
            }

            var max = current.Max();
            var target = new float[current.Length];
            for (var i = 0; i < target.Length; i++)
            {
                target[i] = Math.Clamp(max > 0.001f ? current[i] / max * level : level, 0f, 1f);
            }

            return channels.SetAllVolumes((uint)target.Length, target, ref s_eventContext) >= 0;
        }
    }

    // ---------------------------------------------------------------- COM callback sinks
    // Callbacks arrive on arbitrary MTA threads; each one just posts to the worker.

    [ComVisible(true)]
    [ClassInterface(ClassInterfaceType.None)]
    internal sealed class SessionEventsSink : IAudioSessionEvents
    {
        private readonly AudioMixerService _owner;
        private readonly string _key;

        public SessionEventsSink(AudioMixerService owner, string key)
        {
            _owner = owner;
            _key = key;
        }

        public int OnDisplayNameChanged(string newDisplayName, ref Guid eventContext) => 0;

        public int OnIconPathChanged(string newIconPath, ref Guid eventContext) => 0;

        public int OnSimpleVolumeChanged(float newVolume, bool newMute, ref Guid eventContext)
        {
            if (eventContext != s_eventContext)
            {
                _owner.Post(() => _owner.OnVolumeChanged(_key, newVolume, newMute));
            }

            return 0;
        }

        public int OnChannelVolumeChanged(uint channelCount, IntPtr newChannelVolumeArray, uint changedChannel, ref Guid eventContext)
        {
            if (eventContext != s_eventContext)
            {
                _owner.Post(() => _owner.OnChannelVolumeChanged(_key));
            }

            return 0;
        }

        public int OnGroupingParamChanged(ref Guid newGroupingParam, ref Guid eventContext) => 0;

        public int OnStateChanged(AudioSessionState newState)
        {
            _owner.Post(() => _owner.OnStateChanged(_key, newState));
            return 0;
        }

        public int OnSessionDisconnected(AudioSessionDisconnectReason disconnectReason)
        {
            _owner.Post(() => _owner.RemoveSession(_key));
            return 0;
        }
    }

    [ComVisible(true)]
    [ClassInterface(ClassInterfaceType.None)]
    internal sealed class SessionNotificationClient : IAudioSessionNotification
    {
        private readonly AudioMixerService _owner;
        private readonly string _deviceId;

        public SessionNotificationClient(AudioMixerService owner, string deviceId)
        {
            _owner = owner;
            _deviceId = deviceId;
        }

        public int OnSessionCreated(IAudioSessionControl newSession)
        {
            _owner.Post(() => _owner.AddSession(_deviceId, newSession));
            return 0;
        }
    }

    [ComVisible(true)]
    [ClassInterface(ClassInterfaceType.None)]
    internal sealed class EndpointVolumeClient : IAudioEndpointVolumeCallback
    {
        private readonly AudioMixerService _owner;

        public EndpointVolumeClient(AudioMixerService owner) => _owner = owner;

        // Windows doesn't allow calling back into the endpoint from here, so read it on the worker.
        public int OnNotify(IntPtr notificationData)
        {
            _owner.Post(_owner.ReadOutput);
            return 0;
        }
    }

    [ComVisible(true)]
    [ClassInterface(ClassInterfaceType.None)]
    internal sealed class DeviceNotificationClient : IMMNotificationClient
    {
        private readonly AudioMixerService _owner;

        public DeviceNotificationClient(AudioMixerService owner) => _owner = owner;

        public int OnDeviceStateChanged(string deviceId, uint newState) => Refresh();

        public int OnDeviceAdded(string deviceId) => Refresh();

        public int OnDeviceRemoved(string deviceId) => Refresh();

        public int OnDefaultDeviceChanged(EDataFlow flow, ERole role, string? defaultDeviceId) => Refresh();

        public int OnPropertyValueChanged(string deviceId, PropertyKey key) => 0;

        private int Refresh()
        {
            _owner.Post(_owner.RefreshDevices);
            return 0;
        }
    }
}

/// <summary>Turns the level readings of one audio session into "there is something to hear".</summary>
internal sealed class SoundMeter
{
    public static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(250);

    /// <summary>Speech and music have short gaps, also between two readings.</summary>
    public static readonly TimeSpan Hold = TimeSpan.FromSeconds(1);

    private const float Threshold = 0.00001f; // -100 dB: digital silence reads as exactly 0
    private DateTime _heard;

    public bool IsSounding { get; private set; }

    /// <summary>Takes a reading (null: this session cannot be measured). True if the answer changed.</summary>
    public bool Update(bool active, float? peak, bool silenced, DateTime now)
    {
        var before = IsSounding;
        if (!active)
        {
            IsSounding = false;
        }
        else if (peak is null)
        {
            IsSounding = true; // an open stream is all there is to go by
        }
        else if (peak > Threshold)
        {
            _heard = now;
            IsSounding = true;
        }
        else if (!silenced)
        {
            IsSounding = IsSounding && now - _heard < Hold;
        }
        else if (IsSounding)
        {
            _heard = now; // muted: it stays what it was, or its row would go and it could not be unmuted
        }

        return IsSounding != before;
    }
}
