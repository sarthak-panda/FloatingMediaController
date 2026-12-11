using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Windows.Automation;
using FloatingMediaController.Infrastructure;
using FloatingMediaController.Interop;

namespace FloatingMediaController.Services;

/// <summary>
/// Play/pause/next/previous for local players that have no system media controls.
/// <para>
/// First choice is the player's own on-screen button, found through UI Automation and invoked exactly as a
/// click would: that works for players that ignore <c>WM_APPCOMMAND</c>. When the player exposes no such button
/// (or the lookup is slow), the command goes out as <c>WM_APPCOMMAND</c> to every top-level window of the
/// process, not just the one .NET calls the main window.
/// </para>
/// </summary>
internal static class PlayerCommander
{
    private static readonly TimeSpan LookupBudget = TimeSpan.FromMilliseconds(1500);

    // Exact (case-insensitive) button names per command; deliberately strict so a "Play" link inside a
    // playlist or web view is not mistaken for the transport button.
    private static readonly Dictionary<int, string[]> ButtonNames = new()
    {
        [AppCommandSender.PlayPause] = new[] { "Play/Pause", "Play / Pause", "Play/pause", "Play", "Pause", "Resume" },
        [AppCommandSender.Pause] = new[] { "Pause" },
        [AppCommandSender.Play] = new[] { "Play", "Resume" },
        [AppCommandSender.NextTrack] = new[] { "Next", "Next track", "Next Track", "Skip forward", "Next media" },
        [AppCommandSender.PreviousTrack] = new[] { "Previous", "Previous track", "Previous Track", "Skip back", "Previous media" },
    };

    // Last button found per (process, command): re-validated on use, so a stale entry just triggers a new search.
    private static readonly ConcurrentDictionary<(uint Pid, int Command), AutomationElement> Cache = new();

    /// <summary>Sends the command without blocking the caller (UI Automation is cross-process and can be slow).</summary>
    public static void Send(IReadOnlyCollection<uint> pids, int command)
    {
        var targets = pids.Distinct().ToArray();
        _ = Task.Run(() =>
        {
            foreach (var pid in targets)
            {
                SendTo(pid, command);
            }
        });
    }

    private static void SendTo(uint pid, int command)
    {
        var lookup = Task.Run(() => FindButton(pid, command));
        if (lookup.Wait(LookupBudget) && lookup.Result is { } button && TryInvoke(button))
        {
            Cache[(pid, command)] = button;
            return;
        }

        // A lookup still running past its budget is abandoned: its result is never invoked, so the player
        // cannot receive the same command twice.
        PostAppCommand(pid, command);
    }

    internal static IReadOnlyList<string> NamesFor(int command) =>
        ButtonNames.TryGetValue(command, out var names) ? names : Array.Empty<string>();

    private static AutomationElement? FindButton(uint pid, int command)
    {
        if (Cache.TryGetValue((pid, command), out var cached) && IsAlive(cached))
        {
            return cached;
        }

        var names = NamesFor(command);
        if (names.Count == 0)
        {
            return null;
        }

        var nameConditions = names
            .Select(n => (Condition)new PropertyCondition(AutomationElement.NameProperty, n, PropertyConditionFlags.IgnoreCase))
            .ToArray();
        var condition = new AndCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
            new PropertyCondition(AutomationElement.IsEnabledProperty, true),
            new OrCondition(nameConditions));

        foreach (var hwnd in TopLevelWindows(pid))
        {
            try
            {
                var window = AutomationElement.FromHandle(hwnd);
                var match = window.FindFirst(TreeScope.Descendants, condition);
                if (match is not null)
                {
                    return match;
                }
            }
            catch
            {
                // Window closed or refuses automation.
            }
        }

        return null;
    }

    private static bool IsAlive(AutomationElement element)
    {
        try
        {
            return element.Current.IsEnabled && !element.Current.IsOffscreen;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryInvoke(AutomationElement element)
    {
        try
        {
            if (element.TryGetCurrentPattern(InvokePattern.Pattern, out var pattern))
            {
                ((InvokePattern)pattern).Invoke();
                return true;
            }

            if (element.TryGetCurrentPattern(TogglePattern.Pattern, out pattern))
            {
                ((TogglePattern)pattern).Toggle();
                return true;
            }
        }
        catch
        {
            // Element went away between lookup and invoke.
        }

        return false;
    }

    private static void PostAppCommand(uint pid, int command)
    {
        foreach (var hwnd in TopLevelWindows(pid))
        {
            NativeMethods.PostMessage(hwnd, NativeMethods.WM_APPCOMMAND, hwnd, new IntPtr(command << 16));
        }
    }

    /// <summary>Visible top-level windows of a process, largest first (the player's main window, usually).</summary>
    internal static List<IntPtr> TopLevelWindows(uint pid)
    {
        var found = new List<(IntPtr Hwnd, long Area)>();
        EnumWindows((hwnd, _) =>
        {
            GetWindowThreadProcessId(hwnd, out var owner);
            if (owner == pid && IsWindowVisible(hwnd) && GetWindowRect(hwnd, out var r))
            {
                found.Add((hwnd, (long)(r.Right - r.Left) * (r.Bottom - r.Top)));
            }

            return true;
        }, IntPtr.Zero);

        return found.OrderByDescending(f => f.Area).Select(f => f.Hwnd).ToList();
    }

    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left, Top, Right, Bottom;
    }

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hwnd, out Rect rect);
}
