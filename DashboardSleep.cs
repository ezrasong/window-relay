using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace WindowRelay;

internal sealed partial class Dashboard
{
    PowerSync? sleep;
    bool sleepPaused, suspending, following;
    int sleepGeneration;
    long lastResume;
    long suppressEchoUntil;

    [StructLayout(LayoutKind.Sequential)]
    struct LastInput { public uint Size, Time; }
    [DllImport("user32.dll")] static extern bool GetLastInputInfo(ref LastInput input);

    internal static bool SleepAllowed(uint idle, bool fullscreen, bool paused, long sinceResume) =>
        idle >= 60_000 && !fullscreen && !paused && sinceResume >= 60_000;

    internal static bool CanNotify(bool suspended, bool responding, bool paused, long now, long suppressUntil) =>
        !suspended && !responding && !paused && now >= suppressUntil;

    bool CanFollow()
    {
        var input = new LastInput { Size = (uint)Marshal.SizeOf<LastInput>() };
        return !preview && !exiting && !saving && !suspending && !following && !IsDisposed &&
            View.Step is not (ScreenStep.Verify or ScreenStep.Options) && GetLastInputInfo(ref input) &&
            SleepAllowed(unchecked((uint)Environment.TickCount - input.Time), Windows.Fullscreen(), sleepPaused,
                Environment.TickCount64 - lastResume);
    }

    PowerPeer? SelectedPeer()
    {
        if (wake is not { SyncSleep: true } settings) return null;
        var adapter = WakeAdapters().FirstOrDefault(r => r.Id == settings.Adapter);
        return adapter == null ? null : new PowerPeer(adapter.Mac, settings.Target);
    }

    void RefreshSleep()
    {
        sleepGeneration++;
        sleep?.Dispose();
        sleep = null;
        if (preview || wake is not { SyncSleep: true, PairKey: not null, LocalMac: not null } settings) return;
        string local = WakeLan.Normalize(settings.LocalMac);
        if (local == "") return;
        var peer = new PowerPeer(local, settings.Target);
        if (peer.Open(settings.PairKey) is not { } key) return;
        try
        {
            PowerSync? active = null;
            active = new PowerSync(peer, key, action =>
            {
                long received = Environment.TickCount64;
                if (IsHandleCreated && !exiting)
                    BeginInvoke((Action)(() =>
                    {
                        if (active == sleep && action == PowerAction.Sleep && Environment.TickCount64 - received < 3000) FollowSleep();
                    }));
            });
            sleep = active;
        }
        catch (SocketException)
        {
            View.Feedback("Sleep sync unavailable. Check UDP port 47939 and close any second copy of Window Relay.", true);
        }
    }

    void LinkSleep(PowerPeer? peer, byte[]? shared)
    {
        if (peer == null || wake == null || shared == null) return;
        try
        {
            wake = wake with { LocalMac = peer.Local, PairKey = peer.Protect(shared) };
            RefreshSleep();
            Save();
        }
        catch (CryptographicException) { View.Feedback("Couldn’t protect the sleep key. Pair again to retry.", true); }
        finally { CryptographicOperations.ZeroMemory(shared); }
    }

    void SleepStatus()
    {
        View.SleepHint.Text = wake?.SyncSleep != true ? "Enable on both PCs, then pair once. Works while Window Relay is running, even after disconnecting." :
            sleepPaused ? "Paused in the tray menu." :
            sleep == null ? "Pair both PCs with matching Ethernet addresses. Check UDP port 47939 if already paired." :
            sleep.Error != null ? "Listener stopped. Restart Window Relay to retry." :
            "Linked. Sleep sync stays active after window sharing ends.";
    }

    void Suspending()
    {
        wakeGeneration++;
        sleepGeneration++;
        if (CanNotify(suspending, following, sleepPaused, Environment.TickCount64, suppressEchoUntil) &&
            sleep != null && wake is { SyncSleep: true } settings)
        {
            var route = WakeAdapters().FirstOrDefault(a => a.Id == settings.Adapter);
            if (route != null)
            {
                try { sleep.Send(route); }
                catch (SocketException) { } // The adapter may already be powering down.
            }
        }
        suspending = true;
        Stop();
    }

    void Resumed()
    {
        sleepGeneration++;
        lastResume = Environment.TickCount64;
        suppressEchoUntil = 0;
        suspending = false;
        following = false;
        if (sleep?.Error != null) RefreshSleep();
        AutomaticWake();
    }

    async void FollowSleep()
    {
        if (!CanFollow() || SelectedPeer() is not { } peer || peer.Local != wake?.LocalMac) return;
        int generation = ++sleepGeneration;
        long started = Environment.TickCount64;
        if (tray.Visible) tray.ShowBalloonTip(8000, "Other PC went to sleep",
            "Sleeping in 10 seconds. Move the mouse or press a key to stay awake.", ToolTipIcon.Info);
        else View.Feedback("Sleeping in 10 seconds. Move the mouse or press a key to stay awake.");
        await Task.Delay(10_000);
        if (generation != sleepGeneration || exiting || IsDisposed) return;
        if (!CanFollow() || Environment.TickCount64 - started > 15_000)
        {
            if (!tray.Visible) View.Feedback("Sleep cancelled.");
            return;
        }
        following = true;
        suppressEchoUntil = Environment.TickCount64 + 15_000;
        // Leave the UI thread free to handle the local suspend notification.
        try
        {
            bool ok = await Task.Run(() => Application.SetSuspendState(PowerState.Suspend, false, false));
            if (!ok && !exiting) View.Feedback("Windows declined the sleep request.", true);
            else if (!exiting && View.Notice.Text.StartsWith("Sleeping in ", StringComparison.Ordinal)) View.Feedback("");
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        { if (!exiting) View.Feedback("Windows couldn’t enter sleep.", true); }
        finally { following = false; }
    }
}
