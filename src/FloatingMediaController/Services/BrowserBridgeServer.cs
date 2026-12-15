using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using FloatingMediaController.Infrastructure;

namespace FloatingMediaController.Services;

public sealed record BrowserTabSnapshot(
    string Key,
    int ConnectionId,
    long TabId,
    string Browser,
    string Title,
    string Url,
    string? FavIconUrl,
    bool Paused,
    double Volume,
    bool Muted,
    MediaTimeline? Timeline = null,
    bool CanPrevious = true,
    bool CanNext = true,
    TabSleep Sleep = TabSleep.Awake,
    string? Artwork = null,
    bool IsCall = false);

/// <summary>A tab the browser put to sleep (frozen or discarded) is kept listed; a command wakes it.</summary>
public enum TabSleep
{
    Awake,
    Asleep,
    Waking,

    /// <summary>It would not play in the background: the next Play brings the tab to the front.</summary>
    NeedsTab,
}

public sealed record BridgeState(IReadOnlyList<BrowserTabSnapshot> Tabs, IReadOnlyList<string> ConnectedBrowsers)
{
    public static BridgeState Empty { get; } = new(Array.Empty<BrowserTabSnapshot>(), Array.Empty<string>());
}

internal sealed record HttpRequestHead(string Method, string Path, IReadOnlyDictionary<string, string> Headers);

/// <summary>
/// Loopback-only WebSocket server (ws://127.0.0.1:port) for the companion browser extension.
/// Built on a raw TcpListener + <see cref="WebSocket.CreateFromStream(Stream, WebSocketCreationOptions)"/>
/// so it needs no http.sys URL ACL and therefore no admin rights.
/// Only browser-extension origins are accepted, so ordinary web pages cannot drive it.
/// </summary>
public sealed class BrowserBridgeServer : IDisposable
{
    private const string WebSocketGuid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";
    private const int MaxMessageBytes = 1 << 20;

    // Bounds that keep one misbehaving client (or a flood of them) from exhausting memory.
    internal const int MaxConnections = 64; // one per browser profile is the normal case
    internal const int MaxTabsPerConnection = 1000;
    internal const int MaxQueuedCommands = 2048;

    // State fan-out is serialized and coalesced: bursts of messages produce one snapshot, built after the
    // last of them, and snapshots are never delivered out of order.
    private static readonly TimeSpan StateCoalesce = TimeSpan.FromMilliseconds(15);
    private int _stateDirty;
    private int _statePumping;

    private readonly ConcurrentDictionary<int, BridgeConnection> _connections = new();
    private readonly CancellationTokenSource _cts = new();
    private TcpListener? _listener;
    private int _nextConnectionId;

    public event Action<BridgeState>? StateChanged;

    public int Port { get; private set; }

    public bool IsListening => _listener is not null;

    public void Start(int port)
    {
        Port = port;
        var listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start();
        _listener = listener;
        _ = AcceptLoopAsync(listener, _cts.Token);
        Log.Info($"Browser bridge listening on ws://127.0.0.1:{port}");
    }

    /// <summary>The id of the (first) connection that said hello as this browser, or 0. For tests.</summary>
    internal int ConnectionIdOf(string browser) =>
        _connections.Values.Where(c => c.Browser == browser).Select(c => c.Id).DefaultIfEmpty(0).Min();

    /// <summary>Queues a JSON command for one extension connection.</summary>
    public bool Send(int connectionId, object payload)
    {
        if (!_connections.TryGetValue(connectionId, out var connection))
        {
            return false;
        }

        return connection.Enqueue(JsonSerializer.Serialize(payload));
    }

    /// <summary>Queues a JSON command for every connected extension.</summary>
    public void SendToAll(object payload)
    {
        foreach (var id in _connections.Keys)
        {
            Send(id, payload);
        }
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException)
            {
                continue;
            }

            _ = HandleClientAsync(client, ct);
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        using var clientScope = client;
        client.NoDelay = true;
        var stream = client.GetStream();
        WebSocket socket;

        try
        {
            using var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            handshakeCts.CancelAfter(TimeSpan.FromSeconds(5));

            var request = await ReadRequestHeadAsync(stream, handshakeCts.Token);
            var status = Validate(request, out var key);
            if (status is not null)
            {
                await WriteAsciiAsync(stream, $"HTTP/1.1 {status}\r\nConnection: close\r\nContent-Length: 0\r\n\r\n", handshakeCts.Token);
                return;
            }

            await WriteAsciiAsync(
                stream,
                "HTTP/1.1 101 Switching Protocols\r\n" +
                "Upgrade: websocket\r\n" +
                "Connection: Upgrade\r\n" +
                $"Sec-WebSocket-Accept: {ComputeAcceptKey(key!)}\r\n\r\n",
                handshakeCts.Token);

            socket = WebSocket.CreateFromStream(stream, new WebSocketCreationOptions
            {
                IsServer = true,
                KeepAliveInterval = TimeSpan.FromSeconds(30),
            });
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or SocketException)
        {
            return;
        }

        if (_connections.Count >= MaxConnections)
        {
            try
            {
                await socket.CloseAsync(WebSocketCloseStatus.PolicyViolation, "Too many connections", CancellationToken.None);
            }
            catch
            {
                // Ignore.
            }

            socket.Dispose();
            return;
        }

        var connection = new BridgeConnection(Interlocked.Increment(ref _nextConnectionId), socket);
        _connections[connection.Id] = connection;
        var sendLoop = connection.RunSendLoopAsync(ct);

        try
        {
            await ReceiveLoopAsync(connection, ct);
        }
        catch (Exception ex) when (ex is WebSocketException or IOException or OperationCanceledException or InvalidDataException)
        {
            // Disconnected.
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Bridge receive loop failed");
        }
        finally
        {
            _connections.TryRemove(connection.Id, out _);
            connection.Complete();
            try
            {
                await sendLoop;
            }
            catch
            {
                // Ignore.
            }

            socket.Dispose();
            Log.Info($"Browser extension disconnected ({connection.Browser ?? "unknown"})");
            RaiseStateChanged();
        }
    }

    private async Task ReceiveLoopAsync(BridgeConnection connection, CancellationToken ct)
    {
        var socket = connection.Socket;
        var buffer = new byte[16 * 1024];
        using var message = new MemoryStream();

        while (socket.State == WebSocketState.Open && !ct.IsCancellationRequested)
        {
            message.SetLength(0);
            ValueWebSocketReceiveResult result;
            do
            {
                result = await socket.ReceiveAsync(buffer.AsMemory(), ct);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    try
                    {
                        await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, string.Empty, CancellationToken.None);
                    }
                    catch
                    {
                        // Ignore.
                    }

                    return;
                }

                message.Write(buffer, 0, result.Count);
                if (message.Length > MaxMessageBytes)
                {
                    throw new InvalidDataException("Message too large");
                }
            }
            while (!result.EndOfMessage);

            if (result.MessageType == WebSocketMessageType.Text)
            {
                HandleMessage(connection, new ReadOnlyMemory<byte>(message.GetBuffer(), 0, (int)message.Length));
            }
        }
    }

    private void HandleMessage(BridgeConnection connection, ReadOnlyMemory<byte> utf8)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(utf8);
        }
        catch (JsonException)
        {
            return;
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            switch (GetString(root, "type"))
            {
                case "hello":
                    connection.Browser = GetString(root, "browser") ?? "Browser";
                    Log.Info($"Browser extension connected: {connection.Browser} v{GetString(root, "version")}");
                    break;

                case "snapshot":
                    if (root.TryGetProperty("tabs", out var tabs) && tabs.ValueKind == JsonValueKind.Array)
                    {
                        connection.ReplaceTabs(tabs.EnumerateArray().Select(ParseTab).OfType<TabState>());
                    }

                    break;

                case "tab":
                    if (root.TryGetProperty("tab", out var tab) && ParseTab(tab) is { } parsed)
                    {
                        connection.UpsertTab(parsed);
                    }

                    break;

                case "tabRemoved":
                    if (TryGetId(root, out var tabId))
                    {
                        connection.RemoveTab(tabId);
                    }

                    break;

                default:
                    return; // "ping" etc.
            }
        }

        RaiseStateChanged();
    }

    internal static TabState? ParseTab(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object || !TryGetId(element, out var tabId))
        {
            return null;
        }

        var volume = element.TryGetProperty("volume", out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d) ? Math.Clamp(d, 0, 1) : 1.0;

        // Live streams report no finite duration (JSON null): no progress bar for them.
        MediaTimeline? timeline = null;
        if (element.TryGetProperty("duration", out var dur) && dur.ValueKind == JsonValueKind.Number &&
            dur.TryGetDouble(out var seconds) && seconds > 0 && seconds < 7 * 24 * 3600 &&
            element.TryGetProperty("position", out var pos) && pos.ValueKind == JsonValueKind.Number && pos.TryGetDouble(out var at))
        {
            timeline = new MediaTimeline(
                TimeSpan.FromSeconds(Math.Clamp(at, 0, seconds)), TimeSpan.FromSeconds(seconds), DateTimeOffset.UtcNow, CanSeek: true);
        }

        return new TabState(
            tabId,
            GetString(element, "title") ?? string.Empty,
            GetString(element, "url") ?? string.Empty,
            GetString(element, "favIconUrl"),
            GetBool(element, "paused", true),
            volume,
            GetBool(element, "muted", false),
            timeline,
            // Extensions before 1.2 do not report these; keep their buttons enabled.
            GetBool(element, "canPrevious", true),
            GetBool(element, "canNext", true),
            GetBool(element, "waking", false) ? TabSleep.Waking : GetBool(element, "needsTab", false) ? TabSleep.NeedsTab : GetBool(element, "asleep", false) ? TabSleep.Asleep : TabSleep.Awake,
            ImageUrl(GetString(element, "artwork")),
            string.Equals(GetString(element, "kind"), "call", StringComparison.Ordinal));
    }

    /// <summary>
    /// Artwork the widget may load itself: https/http URLs, or small inline (data:) raster images.
    /// Anything else (blob:, javascript:, oversized data) is dropped.
    /// </summary>
    internal static string? ImageUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return null;
        }

        if (url.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase))
        {
            return url.Length <= 512 * 1024 && !url.StartsWith("data:image/svg", StringComparison.OrdinalIgnoreCase) ? url : null;
        }

        return url.Length <= 2048 && Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
               (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
            ? url
            : null;
    }

    /// <summary>
    /// Reads "tabId". The JsonElement number readers throw (instead of failing) on other value kinds, and one
    /// throw would end the whole connection, so check the kind first.
    /// </summary>
    private static bool TryGetId(JsonElement element, out long tabId)
    {
        tabId = 0;
        return element.TryGetProperty("tabId", out var id) && id.ValueKind == JsonValueKind.Number && id.TryGetInt64(out tabId);
    }

    private static string? GetString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool GetBool(JsonElement element, string name, bool fallback) =>
        element.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean()
            : fallback;

    private void RaiseStateChanged()
    {
        Volatile.Write(ref _stateDirty, 1);
        if (Interlocked.CompareExchange(ref _statePumping, 1, 0) == 0)
        {
            _ = Task.Run(PumpStateAsync);
        }
    }

    private async Task PumpStateAsync()
    {
        while (true)
        {
            // At most one snapshot per tick, however fast messages arrive.
            await Task.Delay(StateCoalesce).ConfigureAwait(false);
            if (Interlocked.Exchange(ref _stateDirty, 0) == 1)
            {
                try
                {
                    StateChanged?.Invoke(BuildState());
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "Bridge state handler failed");
                }

                continue; // keep ticking while changes keep coming
            }

            Volatile.Write(ref _statePumping, 0);

            // A change that arrived after the last check but before the flag was cleared: pump again.
            if (Volatile.Read(ref _stateDirty) == 0 || Interlocked.CompareExchange(ref _statePumping, 1, 0) != 0)
            {
                return;
            }
        }
    }

    private BridgeState BuildState()
    {
        var tabs = new List<BrowserTabSnapshot>();
        var browsers = new List<string>();
        foreach (var connection in _connections.Values.OrderBy(c => c.Id))
        {
            var browser = connection.Browser;
            if (browser is null)
            {
                continue; // No hello yet.
            }

            if (!browsers.Contains(browser, StringComparer.OrdinalIgnoreCase))
            {
                browsers.Add(browser);
            }

            foreach (var tab in connection.SnapshotTabs())
            {
                tabs.Add(new BrowserTabSnapshot(
                    $"{connection.Id}:{tab.TabId}",
                    connection.Id,
                    tab.TabId,
                    browser,
                    tab.Title,
                    tab.Url,
                    tab.FavIconUrl,
                    tab.Paused,
                    tab.Volume,
                    tab.Muted,
                    tab.Timeline,
                    tab.CanPrevious,
                    tab.CanNext,
                    tab.Sleep,
                    tab.Artwork,
                    tab.IsCall));
            }
        }

        return new BridgeState(tabs, browsers);
    }

    // ---------------------------------------------------------------- handshake helpers (unit tested)

    internal static async Task<HttpRequestHead?> ReadRequestHeadAsync(Stream stream, CancellationToken ct)
    {
        // Byte-at-a-time read so nothing past the header terminator is consumed.
        var buffer = new byte[8192];
        var length = 0;
        var one = new byte[1];
        while (length < buffer.Length)
        {
            var read = await stream.ReadAsync(one.AsMemory(0, 1), ct);
            if (read == 0)
            {
                return null;
            }

            buffer[length++] = one[0];
            if (length >= 4 &&
                buffer[length - 4] == '\r' && buffer[length - 3] == '\n' &&
                buffer[length - 2] == '\r' && buffer[length - 1] == '\n')
            {
                return ParseRequestHead(Encoding.ASCII.GetString(buffer, 0, length));
            }
        }

        return null;
    }

    internal static HttpRequestHead? ParseRequestHead(string text)
    {
        var lines = text.Split("\r\n");
        var requestLine = lines[0].Split(' ');
        if (requestLine.Length < 3)
        {
            return null;
        }

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.Skip(1))
        {
            var colon = line.IndexOf(':');
            if (colon > 0)
            {
                headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
            }
        }

        return new HttpRequestHead(requestLine[0], requestLine[1], headers);
    }

    /// <summary>Returns null when the upgrade is acceptable, otherwise the HTTP status line to send.</summary>
    internal static string? Validate(HttpRequestHead? request, out string? key)
    {
        key = null;
        if (request is null || !request.Method.Equals("GET", StringComparison.Ordinal))
        {
            return "400 Bad Request";
        }

        if (!request.Headers.TryGetValue("Upgrade", out var upgrade) ||
            !upgrade.Contains("websocket", StringComparison.OrdinalIgnoreCase) ||
            !request.Headers.TryGetValue("Sec-WebSocket-Key", out key) ||
            string.IsNullOrWhiteSpace(key))
        {
            return "400 Bad Request";
        }

        if (!request.Headers.TryGetValue("Sec-WebSocket-Version", out var version) || version.Trim() != "13")
        {
            return "426 Upgrade Required";
        }

        request.Headers.TryGetValue("Origin", out var origin);
        return IsAllowedOrigin(origin) ? null : "403 Forbidden";
    }

    internal static bool IsAllowedOrigin(string? origin) =>
        origin is not null &&
        (origin.StartsWith("chrome-extension://", StringComparison.OrdinalIgnoreCase) ||
         origin.StartsWith("moz-extension://", StringComparison.OrdinalIgnoreCase) ||
         origin.StartsWith("extension://", StringComparison.OrdinalIgnoreCase));

    internal static string ComputeAcceptKey(string key)
    {
        var hash = SHA1.HashData(Encoding.ASCII.GetBytes(key.Trim() + WebSocketGuid));
        return Convert.ToBase64String(hash);
    }

    private static Task WriteAsciiAsync(Stream stream, string text, CancellationToken ct) =>
        stream.WriteAsync(Encoding.ASCII.GetBytes(text), ct).AsTask();

    public void Dispose()
    {
        _cts.Cancel();
        try
        {
            _listener?.Stop();
        }
        catch
        {
            // Ignore.
        }

        foreach (var connection in _connections.Values)
        {
            connection.Socket.Abort();
        }

        _cts.Dispose();
    }

    // ---------------------------------------------------------------- per-connection state

    internal sealed record TabState(
        long TabId, string Title, string Url, string? FavIconUrl, bool Paused, double Volume, bool Muted, MediaTimeline? Timeline = null,
        bool CanPrevious = true, bool CanNext = true, TabSleep Sleep = TabSleep.Awake, string? Artwork = null, bool IsCall = false);

    private sealed class BridgeConnection
    {
        private readonly object _gate = new();
        private readonly List<TabState> _tabs = new();
        // Bounded: an extension that stops reading cannot make the widget queue commands forever.
        private readonly Channel<string> _outbox = Channel.CreateBounded<string>(new BoundedChannelOptions(MaxQueuedCommands)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.Wait, // TryWrite then fails (Send returns false) instead of blocking
        });

        public BridgeConnection(int id, WebSocket socket)
        {
            Id = id;
            Socket = socket;
        }

        public int Id { get; }

        public WebSocket Socket { get; }

        public volatile string? Browser;

        public bool Enqueue(string json) => _outbox.Writer.TryWrite(json);

        internal int QueuedCommands => _outbox.Reader.Count;

        public void Complete() => _outbox.Writer.TryComplete();

        public async Task RunSendLoopAsync(CancellationToken ct)
        {
            await foreach (var json in _outbox.Reader.ReadAllAsync(ct))
            {
                if (Socket.State != WebSocketState.Open)
                {
                    break;
                }

                await Socket.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, ct);
            }
        }

        public void ReplaceTabs(IEnumerable<TabState> tabs)
        {
            lock (_gate)
            {
                _tabs.Clear();
                _tabs.AddRange(tabs.Take(MaxTabsPerConnection));
            }
        }

        public void UpsertTab(TabState tab)
        {
            lock (_gate)
            {
                var index = _tabs.FindIndex(t => t.TabId == tab.TabId);
                if (index >= 0)
                {
                    _tabs[index] = tab;
                }
                else if (_tabs.Count < MaxTabsPerConnection)
                {
                    _tabs.Add(tab);
                }
            }
        }

        public void RemoveTab(long tabId)
        {
            lock (_gate)
            {
                _tabs.RemoveAll(t => t.TabId == tabId);
            }
        }

        public List<TabState> SnapshotTabs()
        {
            lock (_gate)
            {
                return _tabs.ToList();
            }
        }
    }
}
