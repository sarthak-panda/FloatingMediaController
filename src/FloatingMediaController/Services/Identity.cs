using System.Collections.Concurrent;
using System.Diagnostics;

namespace FloatingMediaController.Services;

/// <summary>
/// Maps GSMTC <c>SourceAppUserModelId</c> values onto WASAPI audio sessions
/// (process name / package family name).
/// </summary>
internal static class AppMatcher
{
    // Some apps publish opaque hashes as their AUMID.
    private static readonly Dictionary<string, string> Aliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["308046B0AF4A39CB"] = "firefox",
    };

    // Some apps publish a vendor-prefixed AUMID that never names their executable,
    // e.g. Opera GX: "OperaSoftware.OperaGXWebBrowser.1752584845" for opera.exe.
    private static readonly (string Prefix, string Process)[] PrefixAliases =
    {
        ("OperaSoftware.Opera", "opera"),
        ("Mozilla.Firefox", "firefox"), // Microsoft Store build: "Mozilla.Firefox_n80bbvh6b1yt2!App"
    };

    /// <summary>All the names an AUMID could correspond to, most specific first.</summary>
    public static IReadOnlyList<string> Tokens(string? appId)
    {
        var list = new List<string>(4);
        if (string.IsNullOrWhiteSpace(appId))
        {
            return list;
        }

        var id = appId.Trim();
        if (Aliases.TryGetValue(id, out var alias))
        {
            list.Add(alias);
        }

        foreach (var (prefix, process) in PrefixAliases)
        {
            if (id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                list.Add(process);
            }
        }

        list.Add(id);

        var bang = id.IndexOf('!');
        if (bang > 0)
        {
            // Packaged app: "PackageFamilyName!AppId"
            list.Add(id[..bang]);
        }
        else if (id.Contains('\\') || id.Contains('/'))
        {
            // Full exe path used as AUMID.
            list.Add(Path.GetFileNameWithoutExtension(id));
        }
        else if (id.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            list.Add(id[..^4]);
        }
        else
        {
            // "Chrome._crx_abcdef" (PWA) or "Brave.XYZ" -> "Chrome" / "Brave"
            var dot = id.IndexOf('.');
            if (dot > 0)
            {
                list.Add(id[..dot]);
            }
        }

        return list;
    }

    public static bool Matches(string? appId, string processName, string? packageFamilyName, string? exePath = null)
    {
        foreach (var token in Tokens(appId))
        {
            if (token.Equals(processName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (packageFamilyName is not null && token.Equals(packageFamilyName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        // Packaged (Store) app whose package family could not be read from the process:
        // fall back to its install folder, "Name_Version_Arch__PublisherId" for family "Name_PublisherId".
        return IsInPackageFolder(appId, exePath);
    }

    internal static bool IsInPackageFolder(string? appId, string? exePath)
    {
        if (appId is null || exePath is null)
        {
            return false;
        }

        var bang = appId.IndexOf('!');
        var family = bang > 0 ? appId[..bang] : null;
        var split = family?.LastIndexOf('_') ?? -1;
        if (family is null || split <= 0)
        {
            return false;
        }

        var name = family[..split];
        var publisher = family[(split + 1)..];
        var folder = Path.GetFileName(Path.GetDirectoryName(exePath)) ?? string.Empty;
        return folder.StartsWith(name + "_", StringComparison.OrdinalIgnoreCase) &&
               folder.EndsWith("__" + publisher, StringComparison.OrdinalIgnoreCase);
    }
}

internal static class BrowserIdentity
{
    /// <summary>Browser name reported by the extension -> executable stem.</summary>
    public static string? ProcessStem(string? browser) => browser?.Trim().ToLowerInvariant() switch
    {
        "chrome" or "chromium" => "chrome",
        "edge" => "msedge",
        "brave" => "brave",
        "opera" => "opera",
        "vivaldi" => "vivaldi",
        "firefox" => "firefox",
        _ => null,
    };

    /// <summary>True when a connected extension already exposes this browser's tabs individually.</summary>
    public static bool IsCoveredByExtension(string? appId, IEnumerable<string> connectedBrowsers)
    {
        var tokens = AppMatcher.Tokens(appId);
        foreach (var browser in connectedBrowsers)
        {
            var stem = ProcessStem(browser);
            if (stem is not null && tokens.Any(t => t.Equals(stem, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }
}

internal static class SiteNames
{
    private static readonly Dictionary<string, string> Known = new(StringComparer.OrdinalIgnoreCase)
    {
        ["youtube.com"] = "YouTube",
        ["m.youtube.com"] = "YouTube",
        ["youtu.be"] = "YouTube",
        ["music.youtube.com"] = "YouTube Music",
        ["open.spotify.com"] = "Spotify",
        ["soundcloud.com"] = "SoundCloud",
        ["twitch.tv"] = "Twitch",
        ["netflix.com"] = "Netflix",
        ["vimeo.com"] = "Vimeo",
        ["primevideo.com"] = "Prime Video",
        ["disneyplus.com"] = "Disney+",
        ["hotstar.com"] = "Hotstar",
        ["music.apple.com"] = "Apple Music",
        ["tidal.com"] = "TIDAL",
        ["deezer.com"] = "Deezer",
        ["bandcamp.com"] = "Bandcamp",
        ["dailymotion.com"] = "Dailymotion",
        ["jiosaavn.com"] = "JioSaavn",
        ["gaana.com"] = "Gaana",
        ["web.whatsapp.com"] = "WhatsApp",
        ["web.telegram.org"] = "Telegram",
        ["discord.com"] = "Discord",
        ["app.slack.com"] = "Slack",
        ["x.com"] = "X",
    };

    public static string FromUrl(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return "Web";
        }

        if (uri.IsFile)
        {
            return "Local file";
        }

        var host = uri.Host;
        if (host.StartsWith("www.", StringComparison.OrdinalIgnoreCase))
        {
            host = host[4..];
        }

        if (host.Length == 0)
        {
            return "Web";
        }

        if (Known.TryGetValue(host, out var name))
        {
            return name;
        }

        var parts = host.Split('.');
        if (parts.Length > 2 && Known.TryGetValue(string.Join('.', parts[^2..]), out name))
        {
            return name;
        }

        return host;
    }
}

/// <summary>Friendly display names for apps (VLC, Spotify, Media Player, …).</summary>
internal static class AppIdentity
{
    private static readonly ConcurrentDictionary<string, string> Cache = new(StringComparer.OrdinalIgnoreCase);

    private static readonly Dictionary<string, string> Known = new(StringComparer.OrdinalIgnoreCase)
    {
        ["chrome"] = "Chrome",
        ["msedge"] = "Edge",
        ["brave"] = "Brave",
        ["firefox"] = "Firefox",
        ["opera"] = "Opera",
        ["vivaldi"] = "Vivaldi",
        ["vlc"] = "VLC",
        ["spotify"] = "Spotify",
        ["SpotifyAB.SpotifyMusic_zpdnekdrzrea0"] = "Spotify",
        ["Microsoft.ZuneMusic_8wekyb3d8bbwe"] = "Media Player",
        ["Microsoft.ZuneVideo_8wekyb3d8bbwe"] = "Movies & TV",
        ["wmplayer"] = "Windows Media Player",
        ["mpc-hc"] = "MPC-HC",
        ["mpc-hc64"] = "MPC-HC",
        ["mpc-be"] = "MPC-BE",
        ["mpc-be64"] = "MPC-BE",
        ["potplayer"] = "PotPlayer",
        ["potplayer64"] = "PotPlayer",
        ["potplayermini"] = "PotPlayer",
        ["potplayermini64"] = "PotPlayer",
        ["foobar2000"] = "foobar2000",
        ["aimp"] = "AIMP",
        ["musicbee"] = "MusicBee",
        ["winamp"] = "Winamp",
        ["mpv"] = "mpv",
        ["smplayer"] = "SMPlayer",
        ["itunes"] = "iTunes",
        ["kmplayer"] = "KMPlayer",
        ["kmplayer64x"] = "KMPlayer",
    };

    /// <summary>Process names of local players we surface even without SMTC.</summary>
    public static readonly HashSet<string> KnownLocalPlayers = new(StringComparer.OrdinalIgnoreCase)
    {
        "vlc", "wmplayer", "mpc-hc", "mpc-hc64", "mpc-be", "mpc-be64", "potplayer", "potplayer64",
        "potplayermini", "potplayermini64", "foobar2000", "aimp", "musicbee", "winamp", "mpv",
        "smplayer", "itunes", "kmplayer", "kmplayer64x", "spotify",
    };

    public static string DisplayName(string appIdOrProcess, string? exePath)
    {
        if (Cache.TryGetValue(appIdOrProcess, out var cached))
        {
            return cached;
        }

        var (name, authoritative) = Resolve(appIdOrProcess, exePath);
        if (authoritative)
        {
            Cache[appIdOrProcess] = name;
        }

        return name;
    }

    private static (string Name, bool Authoritative) Resolve(string id, string? exePath)
    {
        var tokens = AppMatcher.Tokens(id);
        foreach (var token in tokens)
        {
            if (Known.TryGetValue(token, out var known))
            {
                return (known, true);
            }
        }

        if (id.Contains('!'))
        {
            try
            {
                var info = global::Windows.ApplicationModel.AppInfo.GetFromAppUserModelId(id);
                var name = info?.DisplayInfo?.DisplayName;
                if (!string.IsNullOrWhiteSpace(name))
                {
                    return (name, true);
                }
            }
            catch
            {
                // Not a packaged app or API unavailable.
            }
        }

        if (exePath is not null)
        {
            try
            {
                var description = FileVersionInfo.GetVersionInfo(exePath).FileDescription?.Trim();
                if (!string.IsNullOrWhiteSpace(description))
                {
                    return (description.Length > 28 ? description[..28] : description, true);
                }
            }
            catch
            {
                // Ignore.
            }
        }

        var stem = tokens.Count > 0 ? tokens[^1] : id;
        return (stem.Length > 0 ? char.ToUpperInvariant(stem[0]) + stem[1..] : "App", false);
    }
}

/// <summary>What kind of thing a row stands for; decides its controls and how Pause all / Mute all treat it.</summary>
internal static class TextUtil
{
    /// <summary>Collapses line breaks, tabs and runs of spaces into single spaces.</summary>
    public static string OneLine(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var sb = new System.Text.StringBuilder(text.Length);
        var space = false;
        foreach (var c in text)
        {
            if (char.IsWhiteSpace(c) || char.IsControl(c))
            {
                space = sb.Length > 0;
                continue;
            }

            if (space)
            {
                sb.Append(' ');
                space = false;
            }

            sb.Append(c);
        }

        return sb.ToString();
    }

    /// <summary>
    /// Do a browser tab's title and the browser's system media title describe the same media? Exact match after
    /// normalising, or one contains the other (pages add " - YouTube", "(3) ", "… / X" and the like).
    /// </summary>
    public static bool SameMedia(string? tabTitle, string? mediaTitle)
    {
        var a = OneLine(tabTitle);
        var b = OneLine(mediaTitle);
        if (a.Length == 0 || b.Length == 0)
        {
            return false;
        }

        if (a.Equals(b, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var (shorter, longer) = a.Length <= b.Length ? (a, b) : (b, a);
        return shorter.Length >= 8 && longer.Contains(shorter, StringComparison.OrdinalIgnoreCase);
    }
}

public enum SourceCategory
{
    /// <summary>Media with controls: system media sessions and browser tabs.</summary>
    Media,

    /// <summary>A known local player without system media controls (VLC 3, MPC-HC, classic WMP…).</summary>
    Player,

    /// <summary>Call or meeting audio (Teams, Zoom, Discord, Google Meet tabs…). Never paused or muted in bulk.</summary>
    Call,

    /// <summary>WSL (WSLg), Remote Desktop and virtual machines: the guest's sound arrives through one host process.</summary>
    Virtual,

    /// <summary>Any other app that is making sound (games, chat notifications, tools).</summary>
    App,
}

/// <summary>Classifies apps that play audio without system media controls.</summary>
internal static class AudioSourceCatalog
{
    private static readonly Dictionary<string, string> CallApps = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ms-teams"] = "Microsoft Teams",
        ["msteams"] = "Microsoft Teams",
        ["teams"] = "Microsoft Teams (classic)",
        ["zoom"] = "Zoom",
        ["cpthost"] = "Zoom",
        ["discord"] = "Discord",
        ["slack"] = "Slack",
        ["skype"] = "Skype",
        ["lync"] = "Skype for Business",
        ["webex"] = "Webex",
        ["webexhost"] = "Webex",
        ["ciscocollabhost"] = "Webex",
        ["atmgr"] = "Webex",
        ["whatsapp"] = "WhatsApp",
        ["whatsapp.root"] = "WhatsApp",
        ["signal"] = "Signal",
        ["telegram"] = "Telegram",
    };

    private static readonly Dictionary<string, string> VirtualHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        ["msrdc"] = "Remote Desktop",
        ["mstsc"] = "Remote Desktop",
        ["vmconnect"] = "Hyper-V virtual machine",
        ["virtualboxvm"] = "VirtualBox virtual machine",
        ["vmware-vmx"] = "VMware virtual machine",
        ["vmplayer"] = "VMware virtual machine",
        ["qemu-system-x86_64"] = "QEMU virtual machine",
        ["qemu-system-x86_64w"] = "QEMU virtual machine",
        ["qemu-system-aarch64"] = "QEMU virtual machine",
        ["qemu-system-i386"] = "QEMU virtual machine",
        ["prl_client_app"] = "Parallels virtual machine",
    };

    /// <summary>Processes whose audio is never worth a row (this app, Windows' own audio plumbing).</summary>
    private static readonly HashSet<string> Ignored = new(StringComparer.OrdinalIgnoreCase)
    {
        "FloatingMediaController", "audiodg", "ShellExperienceHost", "StartMenuExperienceHost", "SearchHost",
        "SystemSettings", "LockApp", "TextInputHost",
    };

    /// <summary>Browser processes: their sound is shown per tab (extension) or as their media session.</summary>
    private static readonly HashSet<string> Browsers = new(StringComparer.OrdinalIgnoreCase)
    {
        "chrome", "msedge", "brave", "opera", "vivaldi", "firefox", "librewolf", "waterfox", "arc", "chromium", "yandex",
        "msedgewebview2",
    };

    public static bool IsIgnored(string processName) => Ignored.Contains(processName);

    public static bool IsBrowser(string processName) => Browsers.Contains(processName);

    public static (SourceCategory Category, string Name) Classify(string processName, string? exePath)
    {
        if (CallApps.TryGetValue(processName, out var call))
        {
            return (SourceCategory.Call, call);
        }

        if (VirtualHosts.TryGetValue(processName, out var host))
        {
            // WSLg plays Linux app sound through its own Remote Desktop client (msrdc) from the WSL package.
            if (processName.Equals("msrdc", StringComparison.OrdinalIgnoreCase) && exePath is not null &&
                (exePath.Contains("WindowsSubsystemForLinux", StringComparison.OrdinalIgnoreCase) ||
                 exePath.Contains("\\wslg", StringComparison.OrdinalIgnoreCase) ||
                 exePath.Contains("\\WSL\\", StringComparison.OrdinalIgnoreCase)))
            {
                return (SourceCategory.Virtual, "WSL (Linux apps)");
            }

            return (SourceCategory.Virtual, host);
        }

        return AppIdentity.KnownLocalPlayers.Contains(processName)
            ? (SourceCategory.Player, AppIdentity.DisplayName(processName, exePath))
            : (SourceCategory.App, AppIdentity.DisplayName(processName, exePath));
    }

    /// <summary>
    /// What is left of a call or of its ringtone: nothing plays, and there is nothing to play. Extensions before 1.6.2
    /// keep reporting it for as long as the page is open.
    /// </summary>
    public static bool IsCallOver(BrowserTabSnapshot tab) =>
        tab.Paused && tab.Timeline is null && (tab.IsCall || MeetingSite(tab.Url) is not null);

    /// <summary>Meeting sites, recognised by host name, for browser tabs.</summary>
    public static string? MeetingSite(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return null;
        }

        var host = uri.Host.ToLowerInvariant();
        return host switch
        {
            "meet.google.com" => "Google Meet",
            "teams.microsoft.com" or "teams.live.com" or "teams.cloud.microsoft" => "Microsoft Teams",
            _ when host.EndsWith(".zoom.us", StringComparison.Ordinal) || host == "app.zoom.us" => "Zoom",
            _ when host.EndsWith(".webex.com", StringComparison.Ordinal) => "Webex",
            "discord.com" or "app.slack.com" or "web.whatsapp.com" or "meet.jit.si" or "whereby.com" => SiteNames.FromUrl(url),
            _ => null,
        };
    }
}

/// <summary>
/// Which apps without media controls to list: those that can be heard. They appear after a moment of continuous sound, so
/// that notification sounds never show, and stay for a while after it stops.
/// </summary>
internal sealed class SoundingApps
{
    private readonly Dictionary<string, (DateTime First, DateTime Last, bool Shown)> _apps = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>How many apps are sounding or only just stopped: while there are any, time alone can change the list.</summary>
    public int Count => _apps.Count;

    /// <summary>On top of <see cref="SoundMeter.Hold"/>. A tab is listed by the extension, so a whole browser waits longer.</summary>
    internal static TimeSpan AppearAfter(bool isBrowser) => TimeSpan.FromSeconds(isBrowser ? 5 : 2.5);

    /// <summary>Nobody speaks all the time in a call; a game or a player may pause between two pieces.</summary>
    internal static TimeSpan Linger(SourceCategory category, bool streamOpen) => TimeSpan.FromSeconds(
        !streamOpen ? 6 : category is SourceCategory.Call or SourceCategory.Virtual ? 60 : 15);

    /// <summary>Takes what an app does now and says whether to list it.</summary>
    public bool Update(string key, bool sounding, bool streamOpen, SourceCategory category, bool isBrowser, DateTime now)
    {
        var known = _apps.TryGetValue(key, out var app);
        if (sounding)
        {
            var first = known ? app.First : now;
            _apps[key] = app = (first, now, app.Shown || now - first >= AppearAfter(isBrowser));
            return app.Shown;
        }

        if (known && app.Shown && now - app.Last < Linger(category, streamOpen))
        {
            return true;
        }

        _apps.Remove(key);
        return false;
    }

    public void KeepOnly(IReadOnlySet<string> keys)
    {
        foreach (var gone in _apps.Keys.Where(k => !keys.Contains(k)).ToList())
        {
            _apps.Remove(gone);
        }
    }
}
