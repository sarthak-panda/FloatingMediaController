using System.Text;
using FloatingMediaController.Services;
using Xunit;

namespace FloatingMediaController.Tests;

public class BridgeHandshakeTests
{
    [Fact]
    public void AcceptKey_MatchesRfc6455Example()
    {
        // RFC 6455 §1.3 sample handshake.
        Assert.Equal("s3pPLMBiTxaQ9kYGzzhZRbK+xOo=", BrowserBridgeServer.ComputeAcceptKey("dGhlIHNhbXBsZSBub25jZQ=="));
    }

    [Fact]
    public async Task RequestHead_IsParsedAndAcceptedFromExtensionOrigin()
    {
        const string raw =
            "GET / HTTP/1.1\r\n" +
            "Host: 127.0.0.1:47321\r\n" +
            "Upgrade: websocket\r\n" +
            "Connection: Upgrade\r\n" +
            "Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n" +
            "Sec-WebSocket-Version: 13\r\n" +
            "Origin: chrome-extension://abcdefghijklmnopabcdefghijklmnop\r\n\r\n";

        using var stream = new MemoryStream(Encoding.ASCII.GetBytes(raw + "trailing-frame-bytes"));
        var head = await BrowserBridgeServer.ReadRequestHeadAsync(stream, CancellationToken.None);

        Assert.NotNull(head);
        Assert.Equal("GET", head!.Method);
        Assert.Null(BrowserBridgeServer.Validate(head, out var key));
        Assert.Equal("dGhlIHNhbXBsZSBub25jZQ==", key);

        // Reader must stop exactly at the end of the headers.
        Assert.Equal(raw.Length, stream.Position);
    }

    [Theory]
    [InlineData("https://evil.example")]
    [InlineData("null")]
    [InlineData(null)]
    public void WebPageOrigins_AreRejected(string? origin)
    {
        var headers = "GET / HTTP/1.1\r\nUpgrade: websocket\r\nSec-WebSocket-Key: x\r\nSec-WebSocket-Version: 13\r\n" +
                      (origin is null ? string.Empty : $"Origin: {origin}\r\n") + "\r\n";
        var head = BrowserBridgeServer.ParseRequestHead(headers);
        Assert.Equal("403 Forbidden", BrowserBridgeServer.Validate(head, out _));
    }

    [Theory]
    [InlineData("chrome-extension://abc", true)]
    [InlineData("moz-extension://abc", true)]
    [InlineData("http://localhost", false)]
    public void OriginPolicy(string origin, bool allowed) =>
        Assert.Equal(allowed, BrowserBridgeServer.IsAllowedOrigin(origin));

    [Fact]
    public void Matching_OperaGxAndStoreApps()
    {
        Assert.True(AppMatcher.Matches("OperaSoftware.OperaGXWebBrowser.1752584845", "opera", null));
        Assert.True(AppMatcher.Matches(
            "15571neosonne.Musbox_qxsn2b5e40q52!App", "Musbox", null,
            @"C:\Program Files\WindowsApps\15571neosonne.Musbox_2.0.2.0_x64__qxsn2b5e40q52\Musbox.exe"));
        Assert.False(AppMatcher.Matches(
            "15571neosonne.Musbox_qxsn2b5e40q52!App", "Other", null,
            @"C:\Program Files\WindowsApps\Someone.Other_1.0.0.0_x64__abcdef\Other.exe"));
    }

    [Theory]
    [InlineData(42L)]
    [InlineData(2100250257L)] // seen from Edge
    [InlineData(3000000000L)] // beyond Int32: must not be dropped
    public void ParseTab_AcceptsLargeTabIds(long tabId)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(
            $"{{\"tabId\":{tabId},\"title\":\"T\",\"url\":\"https://www.youtube.com/\",\"paused\":false,\"volume\":0.5}}");
        var tab = BrowserBridgeServer.ParseTab(doc.RootElement);
        Assert.NotNull(tab);
        Assert.Equal(tabId, tab!.TabId);
        Assert.False(tab.Paused);
        Assert.Equal(0.5, tab.Volume);
        Assert.Null(tab.Timeline);
    }

    [Fact]
    public void ParseTab_ReadsTimeline_AndSkipsLiveStreams()
    {
        using var vod = System.Text.Json.JsonDocument.Parse("{\"tabId\":1,\"position\":83.5,\"duration\":225}");
        var tab = BrowserBridgeServer.ParseTab(vod.RootElement);
        Assert.NotNull(tab!.Timeline);
        Assert.Equal(83.5, tab.Timeline!.Position.TotalSeconds);
        Assert.Equal(225, tab.Timeline.Duration.TotalSeconds);

        using var live = System.Text.Json.JsonDocument.Parse("{\"tabId\":1,\"position\":10,\"duration\":null}");
        Assert.Null(BrowserBridgeServer.ParseTab(live.RootElement)!.Timeline);
    }

    [Fact]
    public void ParseTab_ReadsSkipAvailability_DefaultingToEnabled()
    {
        using var none = System.Text.Json.JsonDocument.Parse("{\"tabId\":1,\"canPrevious\":false,\"canNext\":true}");
        var tab = BrowserBridgeServer.ParseTab(none.RootElement)!;
        Assert.False(tab.CanPrevious);
        Assert.True(tab.CanNext);

        using var old = System.Text.Json.JsonDocument.Parse("{\"tabId\":1}");
        var legacy = BrowserBridgeServer.ParseTab(old.RootElement)!;
        Assert.True(legacy.CanPrevious && legacy.CanNext);
    }

    [Theory]
    [InlineData("{\"tabId\":1}", TabSleep.Awake)]
    [InlineData("{\"tabId\":1,\"asleep\":true}", TabSleep.Asleep)]
    [InlineData("{\"tabId\":1,\"asleep\":false,\"waking\":true}", TabSleep.Waking)]
    [InlineData("{\"tabId\":1,\"asleep\":true,\"needsTab\":true}", TabSleep.NeedsTab)]
    [InlineData("{\"tabId\":1,\"asleep\":\"yes\"}", TabSleep.Awake)] // wrong type: ignored, not fatal
    public void ParseTab_ReadsSleepState(string json, TabSleep expected)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        Assert.Equal(expected, BrowserBridgeServer.ParseTab(doc.RootElement)!.Sleep);
    }
}

public class AppMatcherTests
{
    [Theory]
    [InlineData("Chrome", "chrome", null, true)]
    [InlineData("Chrome._crx_abcdef", "chrome", null, true)]
    [InlineData("MSEdge", "msedge", null, true)]
    [InlineData("Spotify.exe", "Spotify", null, true)]
    [InlineData("vlc.exe", "vlc", null, true)]
    [InlineData("308046B0AF4A39CB", "firefox", null, true)]
    [InlineData("SpotifyAB.SpotifyMusic_zpdnekdrzrea0!Spotify", "Spotify", "SpotifyAB.SpotifyMusic_zpdnekdrzrea0", true)]
    [InlineData("Microsoft.ZuneMusic_8wekyb3d8bbwe!Microsoft.ZuneMusic", "Microsoft.Media.Player", "Microsoft.ZuneMusic_8wekyb3d8bbwe", true)]
    [InlineData("Chrome", "msedge", null, false)]
    [InlineData("", "chrome", null, false)]
    public void Matches(string appId, string process, string? family, bool expected) =>
        Assert.Equal(expected, AppMatcher.Matches(appId, process, family));
}

public class BrowserIdentityTests
{
    [Fact]
    public void ChromeSessions_AreHidden_WhenChromeExtensionConnected()
    {
        Assert.True(BrowserIdentity.IsCoveredByExtension("Chrome", new[] { "Chrome" }));
        Assert.True(BrowserIdentity.IsCoveredByExtension("MSEdge", new[] { "Edge" }));
        Assert.False(BrowserIdentity.IsCoveredByExtension("MSEdge", new[] { "Chrome" }));
        Assert.False(BrowserIdentity.IsCoveredByExtension("308046B0AF4A39CB", new[] { "Chrome", "Edge", "Brave" }));
        Assert.True(BrowserIdentity.IsCoveredByExtension("OperaSoftware.OperaGXWebBrowser.1752584845", new[] { "Opera" }));
        Assert.True(BrowserIdentity.IsCoveredByExtension("308046B0AF4A39CB", new[] { "Firefox" }));
        Assert.True(BrowserIdentity.IsCoveredByExtension("Mozilla.Firefox_n80bbvh6b1yt2!App", new[] { "Firefox" }));
        Assert.False(BrowserIdentity.IsCoveredByExtension("Mozilla.Firefox_n80bbvh6b1yt2!App", new[] { "Chrome" }));
    }
}

public class SiteNameTests
{
    [Theory]
    [InlineData("https://www.youtube.com/watch?v=dQw4w9WgXcQ", "YouTube")]
    [InlineData("https://music.youtube.com/watch?v=1", "YouTube Music")]
    [InlineData("https://open.spotify.com/track/1", "Spotify")]
    [InlineData("https://example.org/video", "example.org")]
    [InlineData("not a url", "Web")]
    public void FromUrl(string url, string expected) => Assert.Equal(expected, SiteNames.FromUrl(url));
}
