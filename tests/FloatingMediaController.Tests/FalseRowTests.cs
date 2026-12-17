using Xunit;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FloatingMediaController.Services;
using FloatingMediaController.ViewModels;

namespace FloatingMediaController.Tests;

/// <summary>Rows only for what can be heard or played, and no letter behind an icon. Time is passed in, nothing waits.</summary>
public class SoundMeterTests
{
    private static readonly DateTime T0 = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private static DateTime At(double seconds) => T0.AddSeconds(seconds);

    [Fact]
    public void AnOpenButSilentStream_IsNotSounding()
    {
        var meter = new SoundMeter(); // Opera with WhatsApp open: active all day, level exactly 0
        for (var i = 0; i < 1000; i++)
        {
            Assert.False(meter.Update(active: true, peak: 0, silenced: false, At(i * 0.25)));
            Assert.False(meter.IsSounding);
        }
    }

    [Fact]
    public void ShortGaps_DoNotCount_LongOnesDo()
    {
        var meter = new SoundMeter();
        Assert.True(meter.Update(true, 0.1f, false, At(0)));
        Assert.False(meter.Update(true, 0, false, At(0.75)));
        Assert.True(meter.IsSounding);
        Assert.True(meter.Update(true, 0, false, At(1)));
        Assert.False(meter.IsSounding);
    }

    [Fact]
    public void Muted_StaysWhatItWas()
    {
        var heard = new SoundMeter();
        heard.Update(true, 0.1f, false, At(0));
        var silent = new SoundMeter();
        for (var i = 1; i < 100; i++)
        {
            heard.Update(true, 0, silenced: true, At(i));
            silent.Update(true, 0, silenced: true, At(i));
        }

        Assert.True(heard.IsSounding);
        Assert.False(silent.IsSounding);
        heard.Update(false, 0, true, At(100));
        Assert.False(heard.IsSounding); // the stream was closed
    }

    [Fact]
    public void WithoutAMeter_AnOpenStreamIsBelieved()
    {
        var meter = new SoundMeter();
        meter.Update(true, null, false, At(0));
        Assert.True(meter.IsSounding);
    }
}

public class SoundingAppsTests
{
    private static readonly DateTime T0 = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private static bool Update(SoundingApps apps, double at, bool sounding, bool open = true,
        SourceCategory category = SourceCategory.App, bool browser = false) =>
        apps.Update("app:x", sounding, open, category, browser, T0.AddSeconds(at));

    [Fact]
    public void SilentBrowser_IsNeverListed_AndNeedsNoTimer()
    {
        var apps = new SoundingApps();
        for (var i = 0; i < 100; i++)
        {
            Assert.False(Update(apps, i, sounding: false, browser: true));
        }

        Assert.Equal(0, apps.Count);
    }

    [Fact]
    public void NotificationSound_IsNotListed()
    {
        var apps = new SoundingApps();
        for (var i = 0; i < 10; i++)
        {
            Assert.False(Update(apps, i * 5, true)); // a one-second ping, held for one more
            Assert.False(Update(apps, i * 5 + 1, true));
            Assert.False(Update(apps, i * 5 + 2, true));
            Assert.False(Update(apps, i * 5 + 2.2, false));
        }
    }

    [Theory]
    [InlineData(SourceCategory.App, true, 15)]
    [InlineData(SourceCategory.App, false, 6)]
    [InlineData(SourceCategory.Call, true, 60)]
    [InlineData(SourceCategory.Call, false, 6)]
    [InlineData(SourceCategory.Virtual, true, 60)]
    public void SoundingApp_IsListed_UntilItHasBeenSilentForAWhile(SourceCategory category, bool streamOpen, double linger)
    {
        var apps = new SoundingApps();
        Update(apps, 0, true, category: category);
        Assert.True(Update(apps, 3, true, category: category));
        Assert.True(Update(apps, 3 + linger - 0.1, false, streamOpen, category));
        Assert.False(Update(apps, 3 + linger, false, streamOpen, category));
        Assert.Equal(0, apps.Count);
    }
}

public class CallOverTests
{
    private static BrowserTabSnapshot Tab(string json)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        return BrowserBridgeServer.ToSnapshot(1, "Opera", BrowserBridgeServer.ParseTab(doc.RootElement)!);
    }

    [Theory]
    // What extension 1.6.1 and older keep sending after a missed call on WhatsApp Web.
    [InlineData("{\"tabId\":1,\"url\":\"https://web.whatsapp.com/\",\"paused\":true,\"duration\":null}", true)]
    [InlineData("{\"tabId\":1,\"url\":\"https://example.com/\",\"paused\":true,\"kind\":\"call\"}", true)]
    // A call that goes on, a voice message, and an ordinary paused live stream stay.
    [InlineData("{\"tabId\":1,\"url\":\"https://web.whatsapp.com/\",\"paused\":false,\"kind\":\"call\"}", false)]
    [InlineData("{\"tabId\":1,\"url\":\"https://web.whatsapp.com/\",\"paused\":true,\"position\":3,\"duration\":40}", false)]
    [InlineData("{\"tabId\":1,\"url\":\"https://radio.example/\",\"paused\":true,\"duration\":null}", false)]
    public void IsCallOver(string json, bool expected) => Assert.Equal(expected, AudioSourceCatalog.IsCallOver(Tab(json)));
}

public class MonogramTests
{
    private static SessionViewModel Row() => new("tab:1", SessionKind.BrowserTab, null!) { ThumbnailsEnabled = true };

    private static BitmapSource Picture()
    {
        var picture = BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgra32, null, new byte[] { 1, 2, 3, 255 }, 4);
        picture.Freeze();
        return picture;
    }

    [Fact]
    public void Letter_OnlyWithoutAPicture()
    {
        var row = Row();
        Assert.True(row.ShowMonogram);
        row.Icon = Picture();
        Assert.False(row.ShowMonogram);
        row.Icon = null;
        Assert.True(row.ShowMonogram);
        row.Artwork = Picture();
        Assert.False(row.ShowMonogram);
        row.ThumbnailsEnabled = false;
        Assert.True(row.ShowMonogram);
    }
}
