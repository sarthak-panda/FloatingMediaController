using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using FloatingMediaController.Services;
using Xunit;
using Xunit.Abstractions;

namespace FloatingMediaController.Tests;

/// <summary>
/// Load and abuse tests against a real bridge server on a free loopback port, with real WebSocket clients.
/// </summary>
public sealed class BridgeStressTests : IDisposable
{
    private readonly ITestOutputHelper _output;
    private readonly BrowserBridgeServer _server = new();
    private readonly object _gate = new();
    private BridgeState _state = BridgeState.Empty;
    private int _stateEvents;

    public BridgeStressTests(ITestOutputHelper output)
    {
        _output = output;
        _server.StateChanged += s =>
        {
            lock (_gate)
            {
                _state = s;
                _stateEvents++;
            }
        };
        _server.Start(FreePort());
    }

    public void Dispose() => _server.Dispose();

    private BridgeState State
    {
        get
        {
            lock (_gate)
            {
                return _state;
            }
        }
    }

    private static int FreePort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    private async Task<ClientWebSocket> ConnectAsync(string browser)
    {
        var ws = new ClientWebSocket();
        ws.Options.SetRequestHeader("Origin", "chrome-extension://stresstest");
        await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{_server.Port}"), CancellationToken.None);
        await SendAsync(ws, new { type = "hello", browser, version = "test" });
        return ws;
    }

    private static Task SendAsync(ClientWebSocket ws, object message) =>
        ws.SendAsync(JsonSerializer.SerializeToUtf8Bytes(message), WebSocketMessageType.Text, true, CancellationToken.None);

    private static object Tab(long id, double volume) =>
        new { type = "tab", tab = new { tabId = id, title = $"Tab {id}", url = "https://example.com/", paused = false, volume, muted = false } };

    private static async Task<bool> WaitForAsync(Func<bool> condition, int seconds = 20)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < until)
        {
            if (condition())
            {
                return true;
            }

            await Task.Delay(25);
        }

        return condition();
    }

    [Fact]
    public async Task ManyClientsFloodingUpdates_EndInTheirLatestState()
    {
        const int clients = 20, tabsEach = 100, rounds = 50;
        var watch = Stopwatch.StartNew();

        var sockets = await Task.WhenAll(Enumerable.Range(0, clients).Select(i => ConnectAsync($"Browser{i}")));
        await Task.WhenAll(sockets.Select(async (ws, c) =>
        {
            for (var round = 1; round <= rounds; round++)
            {
                for (var t = 0; t < tabsEach; t++)
                {
                    await SendAsync(ws, Tab((c * 1000) + t, round / (double)rounds));
                }
            }
        }));
        var sent = watch.Elapsed;

        var settled = await WaitForAsync(() =>
        {
            var s = State;
            return s.Tabs.Count == clients * tabsEach && s.Tabs.All(t => Math.Abs(t.Volume - 1.0) < 1e-9);
        });

        _output.WriteLine($"{clients * tabsEach * rounds} messages sent in {sent.TotalMilliseconds:F0} ms, " +
                          $"settled after {watch.ElapsedMilliseconds} ms with {_stateEvents} state snapshots");
        Assert.True(settled, $"final state not reached: {State.Tabs.Count} tabs");
        Assert.Equal(clients, State.ConnectedBrowsers.Count);
        Assert.True(_stateEvents < clients * tabsEach * rounds / 10, "updates were not coalesced");

        foreach (var ws in sockets)
        {
            ws.Abort();
            ws.Dispose();
        }

        Assert.True(await WaitForAsync(() => State.Tabs.Count == 0 && State.ConnectedBrowsers.Count == 0), "tabs of dropped clients were not removed");
    }

    [Fact]
    public async Task MalformedAndHostileTraffic_DoesNotBreakTheServer()
    {
        // Garbage instead of HTTP, plain HTTP, a page origin, and a client that never finishes its handshake.
        foreach (var raw in new[] { "\x16\x03\x01garbage\r\n\r\n", "GET / HTTP/1.1\r\nHost: x\r\n\r\n",
                     "GET / HTTP/1.1\r\nHost: x\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\nSec-WebSocket-Version: 13\r\nOrigin: https://evil.example\r\n\r\n" })
        {
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(IPAddress.Loopback, _server.Port);
            await tcp.GetStream().WriteAsync(Encoding.ASCII.GetBytes(raw));
            var reply = new byte[64];
            var read = await tcp.GetStream().ReadAsync(reply).AsTask().WaitAsync(TimeSpan.FromSeconds(6));
            Assert.DoesNotContain("101", Encoding.ASCII.GetString(reply, 0, read));
        }

        using var stalled = new TcpClient();
        await stalled.ConnectAsync(IPAddress.Loopback, _server.Port);
        await stalled.GetStream().WriteAsync(Encoding.ASCII.GetBytes("GET / HTTP/1.1\r\n"));

        // An extension sending junk: invalid JSON, wrong shapes, deep nesting, binary frames, huge numbers.
        var junk = await ConnectAsync("Junk");
        foreach (var text in new[] { "{", "[]", "42", "null", "{\"type\":\"tab\",\"tab\":42}", "{\"type\":\"tab\",\"tab\":{\"tabId\":\"x\"}}",
                     new string('[', 5000) + new string(']', 5000), "{\"type\":\"tabRemoved\",\"tabId\":1e400}",
                     "{\"type\":\"tab\",\"tab\":{\"tabId\":5,\"volume\":\"loud\",\"position\":\"x\",\"duration\":-1}}" })
        {
            await junk.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, CancellationToken.None);
        }

        await junk.SendAsync(new byte[] { 1, 2, 3 }, WebSocketMessageType.Binary, true, CancellationToken.None);

        // An oversized message closes only that connection.
        var huge = await ConnectAsync("Huge");
        var big = Encoding.UTF8.GetBytes("{\"type\":\"ping\",\"pad\":\"" + new string('x', 3 << 20) + "\"}");
        try
        {
            await huge.SendAsync(big, WebSocketMessageType.Text, true, CancellationToken.None);
        }
        catch (WebSocketException)
        {
            // The server may already have hung up mid-send.
        }

        // ...and a well-behaved extension still works.
        var good = await ConnectAsync("Good");
        await SendAsync(good, Tab(7, 0.5));
        Assert.True(await WaitForAsync(() => State.Tabs.Any(t => t.Browser == "Good" && t.TabId == 7)), "good client not served");
        Assert.True(await WaitForAsync(() => !State.ConnectedBrowsers.Contains("Huge")), "oversized client not dropped");
        Assert.Contains(State.Tabs, t => t.Browser == "Junk" && t.TabId == 5); // junk fields fell back to defaults
        Assert.True(_server.IsListening);

        foreach (var ws in new[] { junk, huge, good })
        {
            ws.Abort();
            ws.Dispose();
        }
    }

    [Fact]
    public async Task CommandsToAnExtension_ArriveInOrder_AndAreBoundedWhenItStopsReading()
    {
        var reader = await ConnectAsync("Reader");
        Assert.True(await WaitForAsync(() => State.ConnectedBrowsers.Contains("Reader")));
        var id = _server.ConnectionIdOf("Reader");

        const int count = 5000;
        var received = new List<int>(count);
        var receiving = Task.Run(async () =>
        {
            var buffer = new byte[4096];
            while (received.Count < count)
            {
                var result = await reader.ReceiveAsync(buffer, CancellationToken.None);
                using var doc = JsonDocument.Parse(buffer.AsMemory(0, result.Count));
                received.Add(doc.RootElement.GetProperty("seq").GetInt32());
            }
        });

        var accepted = 0;
        for (var i = 0; i < count; i++)
        {
            while (!_server.Send(id, new { action = "setVolume", tabId = 1, volume = 0.5, seq = i }))
            {
                await Task.Delay(1); // outbox full: back off, as the widget's next command would
            }

            accepted++;
        }

        await receiving.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(count, accepted);
        Assert.Equal(Enumerable.Range(0, count), received);

        // A client that never reads: the queue stops growing at its bound and Send reports failure.
        var deaf = await ConnectAsync("Deaf");
        Assert.True(await WaitForAsync(() => State.ConnectedBrowsers.Contains("Deaf")));
        var deafId = _server.ConnectionIdOf("Deaf");
        var payload = new { action = "setVolume", tabId = 1, volume = 0.5, pad = new string('x', 2000) };
        var refused = false;
        for (var i = 0; i < 200_000 && !refused; i++)
        {
            refused = !_server.Send(deafId, payload);
        }

        Assert.True(refused, "outbox never filled up: it is unbounded");
        reader.Abort();
        deaf.Abort();
    }

    [Fact]
    public async Task ConnectionAndTabLimits_AreEnforced()
    {
        var sockets = new List<ClientWebSocket>();
        for (var i = 0; i < BrowserBridgeServer.MaxConnections; i++)
        {
            sockets.Add(await ConnectAsync($"B{i}"));
        }

        Assert.True(await WaitForAsync(() => State.ConnectedBrowsers.Count == BrowserBridgeServer.MaxConnections));

        var extra = new ClientWebSocket();
        extra.Options.SetRequestHeader("Origin", "chrome-extension://stresstest");
        await extra.ConnectAsync(new Uri($"ws://127.0.0.1:{_server.Port}"), CancellationToken.None);
        var buffer = new byte[256];
        var closed = await extra.ReceiveAsync(buffer, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(WebSocketMessageType.Close, closed.MessageType);
        Assert.Equal(WebSocketCloseStatus.PolicyViolation, extra.CloseStatus);

        // One client announcing far too many tabs keeps only the first MaxTabsPerConnection.
        var many = sockets[0];
        for (var t = 0; t < BrowserBridgeServer.MaxTabsPerConnection + 300; t++)
        {
            await SendAsync(many, Tab(t, 0.5));
        }

        Assert.True(await WaitForAsync(() => State.Tabs.Count(t => t.Browser == "B0") == BrowserBridgeServer.MaxTabsPerConnection));
        await Task.Delay(300);
        Assert.Equal(BrowserBridgeServer.MaxTabsPerConnection, State.Tabs.Count(t => t.Browser == "B0"));

        foreach (var ws in sockets)
        {
            ws.Abort();
        }
    }

}
