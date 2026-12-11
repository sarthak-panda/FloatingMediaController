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
    bool IsActive);

/// <summary>
/// Per-application volume via Windows Core Audio (the same sessions the Windows Volume Mixer shows).
/// All COM objects live on one dedicated MTA thread; notifications are event-driven
/// (IMMNotificationClient, IAudioSessionNotification, IAudioSessionEvents) — nothing polls.
/// </summary>
public sealed class AudioMixerService : IDisposable
{
    // Tags our own SetMasterVolume/SetMute calls so their echo events can be ignored.
    private static Guid s_eventContext = Guid.NewGuid();

    private readonly MtaWorker _worker = new("FMC.CoreAudio");
    private readonly Dictionary<string, DeviceEntry> _devices = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SessionEntry> _sessions = new(StringComparer.Ordinal);
    private IMMDeviceEnumerator? _enumerator;
    private DeviceNotificationClient? _deviceClient;
    private bool _notifyQueued; // worker thread only
    private volatile bool _disposed;

    /// <summary>Raised on the audio worker thread with a full snapshot after any change.</summary>
    public event Action<IReadOnlyList<AudioSessionSnapshot>>? AudioUpdated;

    public void Start() => Post(Initialize);

    public void SetVolume(IReadOnlyCollection<uint> processIds, float level)
    {
        if (processIds.Count == 0)
        {
            return;
        }

        level = Math.Clamp(level, 0f, 1f);
        Post(() =>
        {
            foreach (var session in _sessions.Values)
            {
                if (!processIds.Contains(session.ProcessId))
                {
                    continue;
                }

                if (session.Volume.SetMasterVolume(level, ref s_eventContext) >= 0)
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
            foreach (var session in _sessions.Values)
            {
                if (processIds.Contains(session.ProcessId) && session.Volume.SetMute(muted, ref s_eventContext) >= 0)
                {
                    session.Muted = muted;
                }
            }

            QueueNotify();
        });
    }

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

        QueueNotify();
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

        _devices[id] = new DeviceEntry(id, device, manager, notification);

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
        if (_sessions.ContainsKey(key) || control is not ISimpleAudioVolume volume)
        {
            return;
        }

        control.GetState(out var state);
        if (state == AudioSessionState.Expired)
        {
            return;
        }

        volume.GetMasterVolume(out var level);
        volume.GetMute(out var muted);

        var process = ProcessInfoQuery.Query(pid);
        var entry = new SessionEntry(key, deviceId, control, volume, pid, process)
        {
            Level = level,
            Muted = muted,
            State = state,
        };
        entry.Events = new SessionEventsSink(this, key);
        control.RegisterAudioSessionNotification(entry.Events);

        _sessions[key] = entry;
        QueueNotify();
    }

    internal void OnVolumeChanged(string key, float level, bool muted)
    {
        if (_sessions.TryGetValue(key, out var session))
        {
            session.Level = level;
            session.Muted = muted;
            QueueNotify();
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
            var snapshot = _sessions.Values
                .Select(s => new AudioSessionSnapshot(
                    s.Key,
                    s.ProcessId,
                    s.Process.Name,
                    s.Process.PackageFamilyName,
                    s.Process.ExePath,
                    s.Level,
                    s.Muted,
                    s.State == AudioSessionState.Active))
                .ToList();
            AudioUpdated?.Invoke(snapshot);
        });
    }

    private void Cleanup()
    {
        foreach (var key in _sessions.Keys.ToList())
        {
            RemoveSession(key);
        }

        foreach (var id in _devices.Keys.ToList())
        {
            RemoveDevice(id);
        }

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

        _worker.Post(Cleanup);
        _disposed = true;
        _worker.Dispose();
    }

    // ---------------------------------------------------------------- state holders

    private sealed record DeviceEntry(string Id, IMMDevice Device, IAudioSessionManager2 Manager, SessionNotificationClient Notification);

    private sealed class SessionEntry
    {
        public SessionEntry(string key, string deviceId, IAudioSessionControl control, ISimpleAudioVolume volume, uint processId, ProcessInfo process)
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

        public ISimpleAudioVolume Volume { get; }

        public uint ProcessId { get; }

        public ProcessInfo Process { get; }

        public float Level { get; set; }

        public bool Muted { get; set; }

        public AudioSessionState State { get; set; }

        public SessionEventsSink? Events { get; set; }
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

        public int OnChannelVolumeChanged(uint channelCount, IntPtr newChannelVolumeArray, uint changedChannel, ref Guid eventContext) => 0;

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
