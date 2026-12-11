using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using FloatingMediaController.Infrastructure;
using FloatingMediaController.Services;
using Xunit;

namespace FloatingMediaController.Tests;

/// <summary>
/// Drives a stand-in "player" window (off screen, on its own UI thread) the way the widget drives local players.
/// </summary>
public class PlayerCommanderTests
{
    private sealed class FakePlayer : IDisposable
    {
        private readonly Thread _thread;
        private readonly ManualResetEventSlim _ready = new();
        private Dispatcher? _dispatcher;
        private int _clicks;
        private int _appCommand = -1;

        public FakePlayer(string? buttonName)
        {
            _thread = new Thread(() =>
            {
                var window = new Window
                {
                    Title = "Fake player",
                    Width = 300,
                    Height = 120,
                    Left = -20000,
                    Top = -20000,
                    ShowActivated = false,
                    ShowInTaskbar = false,
                    WindowStartupLocation = WindowStartupLocation.Manual,
                };
                var panel = new StackPanel();
                if (buttonName is not null)
                {
                    var button = new Button { Content = buttonName };
                    button.Click += (_, _) => Interlocked.Increment(ref _clicks);
                    panel.Children.Add(button);
                }

                window.Content = panel;
                window.SourceInitialized += (_, _) =>
                {
                    HwndSource.FromHwnd(new WindowInteropHelper(window).Handle)!.AddHook((IntPtr hwnd, int msg, IntPtr w, IntPtr l, ref bool handled) =>
                    {
                        const int WM_APPCOMMAND = 0x0319;
                        if (msg == WM_APPCOMMAND)
                        {
                            _appCommand = (int)((l.ToInt64() >> 16) & 0x0FFF);
                            handled = true;
                        }

                        return IntPtr.Zero;
                    });
                };
                window.Show();
                _dispatcher = Dispatcher.CurrentDispatcher;
                _ready.Set();
                Dispatcher.Run();
            });
            _thread.SetApartmentState(ApartmentState.STA);
            _thread.IsBackground = true;
            _thread.Start();
            _ready.Wait(TimeSpan.FromSeconds(10));
        }

        public int Clicks => Volatile.Read(ref _clicks);

        public int AppCommand => Volatile.Read(ref _appCommand);

        public void Dispose() => _dispatcher?.InvokeShutdown();
    }

    private static uint OwnPid => (uint)Environment.ProcessId;

    private static bool WaitFor(Func<bool> condition)
    {
        var until = DateTime.UtcNow.AddSeconds(8);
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

        PlayerCommander.Send(new[] { OwnPid }, AppCommandSender.NextTrack);

        Assert.True(WaitFor(() => player.Clicks == 1), "the Next button was not clicked");
        Thread.Sleep(300);
        Assert.Equal(-1, player.AppCommand); // and nothing was sent twice
    }

    [Fact]
    public void FallsBackToAppCommand_WhenThereIsNoButton()
    {
        using var player = new FakePlayer(buttonName: null);

        PlayerCommander.Send(new[] { OwnPid }, AppCommandSender.PreviousTrack);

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
