using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using W = System.Windows;
using Ui = System.Windows.Controls;

namespace WindowRelay;

internal sealed partial class Dashboard
{
    DateTime endQuery;
    bool shutdownPending;

    protected override void WndProc(ref Message m)
    {
        const int QueryEnd = 0x11, EndSession = 0x16;
        if (m.Msg == QueryEnd)
        {
            endQuery = DateTime.UtcNow;
            powerGeneration++;
        }
        else if (m.Msg == EndSession)
        {
            var query = endQuery;
            endQuery = default;
            if (m.WParam != 0)
            {
                if (!preview && !exiting && !saving && !powerPaused && !shutdownPending &&
                    powerLink != null && wake is { SyncShutdown: true } settings &&
                    ShutdownSignal.IsPowerOff(true, m.LParam, query))
                {
                    var route = WakeAdapters().FirstOrDefault(a => a.Id == settings.Adapter);
                    if (route != null)
                    {
                        try { powerLink.Send(route, action: PowerAction.Shutdown); }
                        catch (Exception e) when (e is SocketException or InvalidOperationException) { }
                    }
                }
                exiting = true;
                Stop();
                Save();
            }
        }
        base.WndProc(ref m);
    }

    internal static bool ShutdownAllowed(uint before, uint current, bool fullscreen, bool paused,
        long elapsed, long sinceResume) =>
        before == current && !fullscreen && !paused && elapsed is >= 0 and <= 35_000 && sinceResume >= 60_000;

    bool CanShutDown(uint before, long start)
    {
        var input = new LastInput { Size = (uint)Marshal.SizeOf<LastInput>() };
        return !preview && !exiting && !saving && !suspending && !following && !IsDisposed &&
            endQuery == default && wake?.SyncShutdown == true && powerLink != null &&
            View.Step is not (ScreenStep.Options or ScreenStep.Verify) && GetLastInputInfo(ref input) &&
            ShutdownAllowed(before, input.Time, Windows.Fullscreen(), powerPaused,
                Environment.TickCount64 - start, Environment.TickCount64 - lastResume);
    }

    internal const string ShutdownArguments = "/s /t 0";

    internal (W.Window Window, Ui.TextBlock Title, Ui.Button Cancel) ShutdownNotice()
    {
        var title = new Ui.TextBlock { Text = "Shutting down in 30 seconds", FontSize = 21, FontWeight = W.FontWeights.SemiBold };
        var hint = new Ui.TextBlock
        {
            Text = "The other PC is shutting down. Move the mouse or press any key to keep this PC on.",
            Margin = new W.Thickness(0, 10, 0, 20),
            TextWrapping = W.TextWrapping.Wrap
        };
        var cancel = new Ui.Button { Content = "Keep this PC on", HorizontalAlignment = W.HorizontalAlignment.Right };
        var stack = new Ui.StackPanel { Margin = new W.Thickness(24) };
        stack.Children.Add(title);
        stack.Children.Add(hint);
        stack.Children.Add(cancel);
        var window = new W.Window
        {
            Title = "Window Relay",
            Width = 410,
            SizeToContent = W.SizeToContent.Height,
            Content = stack,
            ShowActivated = false,
            Topmost = true,
            WindowStartupLocation = W.WindowStartupLocation.CenterScreen,
            ResizeMode = W.ResizeMode.NoResize,
            Background = View.Background,
            Foreground = View.Foreground,
            FontFamily = View.FontFamily,
            FontSize = 14
        };
        window.Resources.MergedDictionaries.Add(View.Resources);
        cancel.Click += (_, _) => window.Close();
        return (window, title, cancel);
    }

    async void FollowShutdown()
    {
        var input = new LastInput { Size = (uint)Marshal.SizeOf<LastInput>() };
        long start = Environment.TickCount64;
        if (shutdownPending || !GetLastInputInfo(ref input) || !CanShutDown(input.Time, start) ||
            SelectedPeer() is not { } peer || peer.Local != wake?.LocalMac) return;

        int generation = ++powerGeneration;
        var (window, title, _) = ShutdownNotice();
        shutdownPending = true;
        try
        {
            window.Show();
            while (window.IsVisible && generation == powerGeneration && CanShutDown(input.Time, start))
            {
                long remaining = 30_000 - (Environment.TickCount64 - start);
                if (remaining <= 0)
                {
                    if (SelectedPeer() != peer || !CanShutDown(input.Time, start)) return;
                    window.Close();
                    // A positive shutdown.exe timeout implies forced app closure.
                    // Keep the countdown in Relay so Windows can honor unsaved work.
                    using var request = Process.Start(new ProcessStartInfo(
                        Path.Combine(Environment.SystemDirectory, "shutdown.exe"), ShutdownArguments)
                    { UseShellExecute = false, CreateNoWindow = true });
                    if (request == null) throw new InvalidOperationException();
                    await request.WaitForExitAsync();
                    if (request.ExitCode != 0 && !exiting) View.Feedback("Windows declined the shutdown request.", true);
                    return;
                }
                long seconds = (remaining + 999) / 1000;
                title.Text = seconds == 1 ? "Shutting down in 1 second" : $"Shutting down in {seconds} seconds";
                await Task.Delay((int)Math.Min(500, remaining));
            }
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        { if (!exiting) View.Feedback("Couldn’t complete the linked shutdown.", true); }
        finally
        {
            if (window.IsVisible) window.Close();
            shutdownPending = false;
        }
    }
}
