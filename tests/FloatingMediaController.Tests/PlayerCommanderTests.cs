using System.Collections.Concurrent;
using System.Diagnostics;
using System.Windows.Automation;
using FloatingMediaController.Infrastructure;
using FloatingMediaController.Services;
using Xunit;

namespace FloatingMediaController.Tests;

/// <summary>
/// Drives a stand-in "player" the way the widget drives local players. The stand-in runs in its own process (a
/// small WinForms window hosted by Windows PowerShell), as a real player does: a UI Automation client talking to
/// windows of its own process can deadlock, which made the earlier in-process stand-in hang now and then on CI.
/// Not run in parallel with other tests, so a busy runner can't starve the stand-in.
/// </summary>
[Collection(nameof(PlayerCommanderTests))]
public class PlayerCommanderTests
{
    private sealed class FakePlayer : IDisposable
    {
        // A window with an optional button. Prints "ready <hwnd>" once shown, "click" when the button is pressed
        // and "appcommand <n>" for each WM_APPCOMMAND it receives.
        private const string Script = """
            $ErrorActionPreference = 'Stop'
            Add-Type -ReferencedAssemblies System.Windows.Forms, System.Drawing -TypeDefinition @'
            using System; using System.Windows.Forms;
            public class FakePlayerForm : Form {
                public FakePlayerForm(string button) {
                    Text = "Fake player"; ShowInTaskbar = false; StartPosition = FormStartPosition.Manual;
                    Left = -20000; Top = -20000; Width = 300; Height = 120;
                    if (!string.IsNullOrEmpty(button)) {
                        var b = new Button(); b.Text = button; b.Click += (s, e) => Console.WriteLine("click"); Controls.Add(b);
                    }
                    Shown += (s, e) => Console.WriteLine("ready " + Handle.ToInt64());
                }
                protected override bool ShowWithoutActivation { get { return true; } }
                protected override void WndProc(ref Message m) {
                    if (m.Msg == 0x0319) { Console.WriteLine("appcommand " + ((m.LParam.ToInt64() >> 16) & 0x0FFF)); m.Result = (IntPtr)1; return; }
                    base.WndProc(ref m);
                }
            }
            '@
            [System.Windows.Forms.Application]::Run([FakePlayerForm]::new([string]$env:FMC_FAKE_BUTTON))
            """;

        private readonly Process _process;
        private readonly ConcurrentQueue<string> _lines = new();

        public FakePlayer(string? buttonName)
        {
            var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"))
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-EncodedCommand", Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(Script)) })
            {
                info.ArgumentList.Add(arg);
            }

            info.Environment["FMC_FAKE_BUTTON"] = buttonName ?? string.Empty;
            _process = Process.Start(info)!;
            _process.OutputDataReceived += (_, e) =>
            {
                if (e.Data is { } line)
                {
                    _lines.Enqueue(line.Trim());
                }
            };
            _process.ErrorDataReceived += (_, e) =>
            {
                if (!string.IsNullOrWhiteSpace(e.Data))
                {
                    _lines.Enqueue("error " + e.Data.Trim());
                }
            };
            _process.BeginOutputReadLine();
            _process.BeginErrorReadLine();

            // Compiling the form takes a few seconds on a cold runner.
            Assert.True(WaitFor(() => Hwnd != IntPtr.Zero || _process.HasExited, 90) && Hwnd != IntPtr.Zero,
                "the stand-in player never appeared: " + string.Join(" | ", _lines));

            // Warm up UI Automation for this window, so the commander's own 1.5 s lookup budget measures the
            // lookup, not the first-use cost on a cold runner.
            Assert.True(WaitFor(() => buttonName is null || HasButton(buttonName), 30), "the stand-in player's button is not visible to UI Automation");
        }

        public uint Pid => (uint)_process.Id;

        private IntPtr Hwnd => _lines.FirstOrDefault(l => l.StartsWith("ready ", StringComparison.Ordinal)) is { } ready
            ? new IntPtr(long.Parse(ready["ready ".Length..]))
            : IntPtr.Zero;

        public int Clicks => _lines.Count(l => l == "click");

        public int AppCommand => _lines.Where(l => l.StartsWith("appcommand ", StringComparison.Ordinal))
            .Select(l => int.Parse(l["appcommand ".Length..]))
            .DefaultIfEmpty(-1)
            .Last();

        private bool HasButton(string name)
        {
            try
            {
                return AutomationElement.FromHandle(Hwnd)
                    .FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.NameProperty, name)) is not null;
            }
            catch (ElementNotAvailableException)
            {
                return false;
            }
        }

        public void Dispose()
        {
            try
            {
                _process.Kill(entireProcessTree: true);
                _process.WaitForExit(5000);
            }
            catch (InvalidOperationException)
            {
                // already gone
            }

            _process.Dispose();
        }
    }

    private static bool WaitFor(Func<bool> condition, int seconds = 15)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < until)
        {
            if (condition())
            {
                return true;
            }

            Thread.Sleep(50);
        }

        return false;
    }

    [Fact]
    public void InvokesThePlayersOwnButton_WhenItHasOne()
    {
        using var player = new FakePlayer("Next");

        PlayerCommander.Send(new[] { player.Pid }, AppCommandSender.NextTrack);

        Assert.True(WaitFor(() => player.Clicks == 1), "the Next button was not clicked");
        Thread.Sleep(300);
        Assert.Equal(-1, player.AppCommand); // and nothing was sent twice
    }

    [Fact]
    public void FallsBackToAppCommand_WhenThereIsNoButton()
    {
        using var player = new FakePlayer(buttonName: null);

        PlayerCommander.Send(new[] { player.Pid }, AppCommandSender.PreviousTrack);

        Assert.True(WaitFor(() => player.AppCommand == AppCommandSender.PreviousTrack), "WM_APPCOMMAND was not received");
    }

    [Fact]
    public void ButtonNames_AreStrictPerCommand()
    {
        Assert.Contains("Pause", PlayerCommander.NamesFor(AppCommandSender.Pause));
        Assert.DoesNotContain("Play", PlayerCommander.NamesFor(AppCommandSender.Pause));
        Assert.Empty(PlayerCommander.NamesFor(12345));
    }
}

[CollectionDefinition(nameof(PlayerCommanderTests), DisableParallelization = true)]
public class PlayerCommanderTestsCollection
{
}
