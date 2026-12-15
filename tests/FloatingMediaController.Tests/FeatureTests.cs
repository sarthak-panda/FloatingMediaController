using System.Text.RegularExpressions;
using System.Windows.Input;
using FloatingMediaController.Infrastructure;
using FloatingMediaController.Services;
using Xunit;

namespace FloatingMediaController.Tests;

public class HotkeyTests
{
    [Theory]
    [InlineData("Ctrl+Alt+M", ModifierKeys.Control | ModifierKeys.Alt, Key.M)]
    [InlineData("ctrl + shift + f9", ModifierKeys.Control | ModifierKeys.Shift, Key.F9)]
    [InlineData("Win+Alt+5", ModifierKeys.Windows | ModifierKeys.Alt, Key.D5)]
    [InlineData("Alt+Num7", ModifierKeys.Alt, Key.NumPad7)]
    [InlineData("Ctrl+Alt+PageDown", ModifierKeys.Control | ModifierKeys.Alt, Key.Next)]
    [InlineData("F13", ModifierKeys.None, Key.F13)]
    public void Parse_ReadsCombinations_AndRoundTrips(string text, ModifierKeys mods, Key key)
    {
        var hotkey = Hotkey.Parse(text);
        Assert.NotNull(hotkey);
        Assert.Equal(mods, hotkey!.Value.Modifiers);
        Assert.Equal(key, hotkey.Value.Key);
        Assert.Equal(hotkey, Hotkey.Parse(hotkey.Value.ToString()));
    }

    [Theory]
    [InlineData("")]
    [InlineData("Ctrl+Alt")]
    [InlineData("Ctrl+Banana")]
    [InlineData("Ctrl+M+K")]
    public void Parse_RejectsNonsense(string text) => Assert.Null(Hotkey.Parse(text));

    [Theory]
    [InlineData("M")] // would swallow typing
    [InlineData("Shift+M")]
    [InlineData("Alt+Tab")] // reserved
    [InlineData("Ctrl+Alt+Delete")]
    [InlineData("Win+L")]
    public void Validate_RejectsUnusableCombinations(string text)
    {
        var hotkey = Hotkey.Parse(text);
        Assert.NotNull(hotkey);
        Assert.NotNull(hotkey!.Value.Validate());
    }

    [Theory]
    [InlineData("Ctrl+Alt+M")]
    [InlineData("Win+Shift+Space")]
    [InlineData("F13")]
    public void Validate_AcceptsGoodCombinations(string text) => Assert.Null(Hotkey.Parse(text)!.Value.Validate());

    [Fact]
    public void NativeModifiers_MatchRegisterHotKeyFlags()
    {
        var hotkey = Hotkey.Parse("Ctrl+Alt+Shift+Win+K")!.Value;
        Assert.Equal(0xFu, hotkey.NativeModifiers);
        Assert.Equal((uint)'K', hotkey.VirtualKey);
    }

    [Fact]
    public void FromKeyPress_UsesSystemKeyForAltCombinations()
    {
        var hotkey = Hotkey.FromKeyPress(Key.System, Key.M, ModifierKeys.Alt | ModifierKeys.Control);
        Assert.Equal("Ctrl+Alt+M", hotkey.ToString());
    }
}

public class SourceCatalogTests
{
    [Theory]
    [InlineData("ms-teams", null, SourceCategory.Call, "Microsoft Teams")]
    [InlineData("Zoom", null, SourceCategory.Call, "Zoom")]
    [InlineData("Discord", null, SourceCategory.Call, "Discord")]
    [InlineData("msrdc", @"C:\Program Files\WSL\msrdc.exe", SourceCategory.Virtual, "WSL (Linux apps)")]
    [InlineData("msrdc", @"C:\Program Files\WindowsApps\MicrosoftCorporationII.WindowsSubsystemForLinux_2.6.1.0_x64__8wekyb3d8bbwe\msrdc.exe", SourceCategory.Virtual, "WSL (Linux apps)")]
    [InlineData("msrdc", @"C:\Program Files\Remote Desktop\msrdc.exe", SourceCategory.Virtual, "Remote Desktop")]
    [InlineData("vmconnect", null, SourceCategory.Virtual, "Hyper-V virtual machine")]
    [InlineData("VirtualBoxVM", null, SourceCategory.Virtual, "VirtualBox virtual machine")]
    [InlineData("vmware-vmx", null, SourceCategory.Virtual, "VMware virtual machine")]
    [InlineData("vlc", null, SourceCategory.Player, null)]
    [InlineData("wmplayer", null, SourceCategory.Player, null)]
    [InlineData("SomeGame", null, SourceCategory.App, null)]
    public void Classify(string process, string? exe, SourceCategory category, string? name)
    {
        var (actual, display) = AudioSourceCatalog.Classify(process, exe);
        Assert.Equal(category, actual);
        if (name is not null)
        {
            Assert.Equal(name, display);
        }
    }

    [Theory]
    [InlineData("https://meet.google.com/abc-defg-hij", "Google Meet")]
    [InlineData("https://teams.microsoft.com/v2/", "Microsoft Teams")]
    [InlineData("https://teams.live.com/meet/123", "Microsoft Teams")]
    [InlineData("https://us05web.zoom.us/wc/123/join", "Zoom")]
    [InlineData("https://www.youtube.com/watch?v=x", null)]
    [InlineData("not a url", null)]
    public void MeetingSite(string url, string? expected) => Assert.Equal(expected, AudioSourceCatalog.MeetingSite(url));

    [Fact]
    public void IgnoresOwnProcess_AndKnowsBrowsers()
    {
        Assert.True(AudioSourceCatalog.IsIgnored("FloatingMediaController"));
        Assert.True(AudioSourceCatalog.IsBrowser("msedge"));
        Assert.True(AudioSourceCatalog.IsBrowser("brave"));
        Assert.False(AudioSourceCatalog.IsBrowser("vlc"));
    }
}

public class ArtworkUrlTests
{
    [Theory]
    [InlineData("https://i.ytimg.com/vi/abc/mqdefault.jpg", true)]
    [InlineData("http://example.com/a.png", true)]
    [InlineData("data:image/png;base64,iVBORw0KGgo=", true)]
    [InlineData("data:image/svg+xml;base64,PHN2Zz4=", false)] // the widget can't draw SVG
    [InlineData("blob:https://open.spotify.com/1234", false)]
    [InlineData("javascript:alert(1)", false)]
    [InlineData("file:///C:/secret.png", false)]
    [InlineData("", false)]
    public void ImageUrl_KeepsOnlyLoadableImages(string url, bool kept) =>
        Assert.Equal(kept, BrowserBridgeServer.ImageUrl(url) is not null);

    [Fact]
    public void ParseTab_ReadsArtworkAndCallKind()
    {
        using var doc = System.Text.Json.JsonDocument.Parse(
            "{\"tabId\":1,\"artwork\":\"https://i.ytimg.com/vi/a/mqdefault.jpg\",\"kind\":\"call\"}");
        var tab = BrowserBridgeServer.ParseTab(doc.RootElement)!;
        Assert.Equal("https://i.ytimg.com/vi/a/mqdefault.jpg", tab.Artwork);
        Assert.True(tab.IsCall);

        using var old = System.Text.Json.JsonDocument.Parse("{\"tabId\":1,\"artwork\":42}");
        var legacy = BrowserBridgeServer.ParseTab(old.RootElement)!;
        Assert.Null(legacy.Artwork);
        Assert.False(legacy.IsCall);
    }
}

public class ThemeTests
{
    private static string RepoFile(string relative)
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "FloatingMediaController.sln")))
        {
            dir = Path.GetDirectoryName(dir);
        }

        return Path.Combine(dir!, relative);
    }

    /// <summary>Every brush a view looks up dynamically must be provided by every theme, or it would keep the old colour.</summary>
    [Fact]
    public void EveryThemeDefinesEveryDynamicBrush()
    {
        var used = new HashSet<string>();
        foreach (var file in new[] { Path.Combine("Themes", "Styles.xaml"), "MainWindow.xaml", "SettingsWindow.xaml" })
        {
            var xaml = File.ReadAllText(RepoFile(Path.Combine("src", "FloatingMediaController", file)));
            foreach (Match m in Regex.Matches(xaml, @"DynamicResource (\w+Brush)"))
            {
                used.Add(m.Groups[1].Value);
            }
        }

        used.Remove("ConnectedBrush");
        used.Remove("DisconnectedBrush");
        Assert.NotEmpty(used);
        foreach (var theme in ThemeService.All)
        {
            var colors = ThemeService.BrushColors(theme);
            var missing = used.Where(k => !colors.ContainsKey(k)).ToList();
            Assert.True(missing.Count == 0, $"{theme.Name} lacks {string.Join(", ", missing)}");
        }

        // Code-behind references (acrylic plates).
        Assert.All(ThemeService.All, t => Assert.True(ThemeService.BrushColors(t).ContainsKey("AcrylicTintBrush")));
    }

    [Fact]
    public void LightThemeHasDarkText_AndUnknownNamesFallBack()
    {
        var light = ThemeService.Find("light");
        Assert.True(light.IsLight);
        Assert.True(light.Text.R < 0x40);
        Assert.Equal("Midnight", ThemeService.Find("no-such-theme").Name);
    }

    [Fact]
    public void Settings_DefaultsAreSensible()
    {
        var s = new AppSettings();
        Assert.Equal(1.0, s.Opacity);
        Assert.True(s.ShowThumbnails);
        Assert.True(s.ShowOtherApps);
        Assert.Equal("Ctrl+Alt+M", s.Hotkey);
        Assert.Equal("Midnight", s.Theme);
        Assert.True(s.CloseToTray); // or the shortcut could not bring a closed widget back
    }

    [Fact]
    public void Settings_FromBeforeCloseToTrayWasTheDefault_AreSwitchedOnce()
    {
        var old = System.Text.Json.JsonSerializer.Deserialize<AppSettings>("{\"CloseToTray\":false,\"Theme\":\"Light\"}")!;
        old.Upgrade();
        Assert.True(old.CloseToTray);

        old.CloseToTray = false; // now the user's own choice
        var again = System.Text.Json.JsonSerializer.Deserialize<AppSettings>(System.Text.Json.JsonSerializer.Serialize(old))!;
        again.Upgrade();
        Assert.False(again.CloseToTray);
    }
}

public class AudioRoutingTests
{
    private const string Id = "{0.0.0.00000000}.{d4b7ad4a-0000-0000-0000-000000000000}";

    [Fact]
    public void PolicyId_RoundTrips() =>
        Assert.Equal(Id, Interop.AudioRouting.FromPolicyId(Interop.AudioRouting.ToPolicyId(Id)));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void NoPolicyId_MeansTheWindowsDefault(string? text) => Assert.Null(Interop.AudioRouting.FromPolicyId(text));

    [Fact]
    public void NoProcess_IsNotASuccess() => Assert.False(Interop.AudioRouting.SetAppDevice(Array.Empty<uint>(), null));
}

public class TitleTests
{
    [Theory]
    [InlineData("Introducing Decoice 1.0.0\n\nGive it a situation\r\n  and options", "Introducing Decoice 1.0.0 Give it a situation and options")]
    [InlineData("  tabs\tand   spaces  ", "tabs and spaces")]
    [InlineData("", "")]
    public void OneLine_CollapsesWhitespace(string input, string expected) =>
        Assert.Equal(expected, TextUtil.OneLine(input));

    [Theory]
    [InlineData("Introducing Decoice 1.0.0, a mo…\n\nGive it", "Introducing Decoice 1.0.0, a mo… Give it", true)]
    [InlineData("(3) Lo-fi beats to study to - YouTube", "Lo-fi beats to study to", true)]
    [InlineData("sourav bera on X: \"Introducing Decoice\" / X", "Introducing Decoice", true)]
    [InlineData("YouTube", "YouTube Music", false)] // too short to count as the same media
    [InlineData("Song A", "Song B", false)]
    [InlineData("", "Anything", false)]
    public void SameMedia(string tab, string media, bool same) =>
        Assert.Equal(same, TextUtil.SameMedia(tab, media));
}

public class SystemOutputTests
{
    [Theory]
    [InlineData(false, 1f, false)]
    [InlineData(false, 0.01f, false)] // Windows shows 1%: quiet, but not silent
    [InlineData(true, 1f, true)]
    [InlineData(false, 0f, true)]
    [InlineData(false, 0.004f, true)] // shown as 0%
    [InlineData(true, 0f, true)]
    public void IsSilent_WhenMutedOrAtZero(bool muted, float volume, bool silent) =>
        Assert.Equal(silent, new SystemOutput(muted, volume).IsSilent);
}
