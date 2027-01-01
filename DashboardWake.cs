using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Windows;
using Microsoft.Win32;
using Ui = System.Windows.Controls;

namespace WindowRelay;

internal sealed partial class Dashboard
{
    internal sealed record WakeSettings(string Adapter, string Target, bool Automatic, bool Boot = false,
        bool SyncSleep = false, string? LocalMac = null, string? PairKey = null, bool SyncShutdown = false)
    {
        [System.Text.Json.Serialization.JsonIgnore]
        internal PowerAction Actions => (SyncSleep ? PowerAction.Sleep : 0) | (SyncShutdown ? PowerAction.Shutdown : 0);
    }
    WakeSettings? wake;
    string? wakeAdapter;
    int wakeGeneration;

    internal static string SignInCommand(string path) => $"\"{path}\" --tray";

    static void UpdateSignIn(bool enabled)
    {
        const string key = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string name = "WindowRelayWake";
        using var run = Registry.CurrentUser.CreateSubKey(key);
        if (!enabled) { run.DeleteValue(name, false); return; }
        string command = SignInCommand(System.Windows.Forms.Application.ExecutablePath);
        if (command.Length > 260) throw new IOException("Startup command too long.");
        run.SetValue(name, command, RegistryValueKind.String);
    }

    void WireWake()
    {
        View.WakeAdapter.Click += (_, _) => SelectWakeAdapter(true);
        View.WakeNow.Click += (_, _) => WakeNow();
        View.WakeTest.Click += (_, _) => WakeNow();
        View.AutoWake.Checked += (_, _) => WakeControls();
        View.AutoWake.Unchecked += (_, _) => WakeControls();
        View.WakeTarget.TextChanged += (_, _) =>
        {
            View.WakeNotice.Visibility = Visibility.Collapsed;
            WakeControls();
        };
        WakeControls();
    }

    void WakeControls()
    {
        bool valid = WakeLan.Normalize(View.WakeTarget.Text) != "";
        View.WakeTest.IsEnabled = View.AutoWake.IsEnabled = valid;
        if (!valid) View.AutoWake.IsChecked = false;
        View.BootWake.IsEnabled = valid && View.AutoWake.IsChecked == true;
        View.SyncShutdown.IsEnabled = View.SyncSleep.IsEnabled = valid;
        if (!valid) View.SyncShutdown.IsChecked = View.SyncSleep.IsChecked = false;
        if (!View.BootWake.IsEnabled) View.BootWake.IsChecked = false;
    }

    WakeLan[] WakeAdapters()
    {
        if (preview) return [new("test", "Ethernet", "02-AA-BB-CC-DD-EE",
            IPAddress.Parse("192.168.1.24"), IPAddress.Parse("192.168.1.255"))];
        try { return WakeLan.Adapters(); }
        catch (Exception e) when (e is NetworkInformationException or SocketException) { return []; }
    }

    void SelectWakeAdapter(bool menu)
    {
        var adapters = WakeAdapters();
        void Select(WakeLan? route)
        {
            if (route != null) wakeAdapter = route.Id;
            View.WakeLocal.Text = route?.Mac ?? "Choose Ethernet";
            View.WakeNetwork.Text = route?.Name ?? "Offline";
            View.WakeNotice.Visibility = Visibility.Collapsed;
        }
        Select(wakeAdapter == null ? adapters.FirstOrDefault(r => r.Local.ToString() == View.LocalAddress) ??
            adapters.FirstOrDefault() : adapters.FirstOrDefault(r => r.Id == wakeAdapter));
        if (!menu) return;
        if (adapters.Length == 0) { WakeFeedback("Connect to a private Ethernet network, then try again.", true); return; }
        var options = new Ui.ContextMenu
        {
            PlacementTarget = View.WakeAdapter,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom,
            MinWidth = View.WakeAdapter.ActualWidth
        };
        foreach (var route in adapters)
        {
            var item = new Ui.MenuItem { Header = $"{route.Name.Replace("_", "__")}    {route.Local}    {route.Mac}", IsChecked = route.Id == wakeAdapter };
            item.Click += (_, _) => Select(route);
            options.Items.Add(item);
        }
        options.IsOpen = true;
    }

    void WakeFeedback(string message, bool error)
    {
        if (View.Step == ScreenStep.Connect)
        {
            View.Feedback(message, error);
            View.Notice.BringIntoView();
        }
        else if (View.Step == ScreenStep.Options)
        {
            View.WakeNotice.Text = message;
            View.WakeNotice.SetResourceReference(Ui.TextBlock.ForegroundProperty, error ? "Error" : "Good");
            View.WakeNotice.Visibility = Visibility.Visible;
            View.WakeNotice.BringIntoView();
        }
    }

    WakeSettings? ReadWake()
    {
        var mac = WakeLan.Normalize(View.WakeTarget.Text);
        if (mac == "") WakeFeedback("Enter a MAC address such as 02-1A-2B-3C-4D-5E, or clear the field.", true);
        else if (wakeAdapter == null) WakeFeedback("Choose an Ethernet adapter first.", true);
        else if (WakeAdapters().Any(a => a.Mac == mac)) WakeFeedback("Use the other PC’s address, not this PC’s.", true);
        else
        {
            bool sync = View.SyncSleep.IsChecked == true;
            bool shutdown = View.SyncShutdown.IsChecked == true;
            var existing = (sync || shutdown) && wake?.Adapter == wakeAdapter && wake.Target == mac &&
                wake.SyncSleep == sync && wake.SyncShutdown == shutdown ? wake : null;
            return new(wakeAdapter, mac, View.AutoWake.IsChecked == true, View.BootWake.IsChecked == true, sync,
                existing?.LocalMac, existing?.PairKey, shutdown);
        }
        View.WakeTarget.Focus();
        return null;
    }

    bool ApplyWake()
    {
        bool clear = string.IsNullOrWhiteSpace(View.WakeTarget.Text);
        var next = clear ? null : ReadWake();
        if (!clear && next == null) return false;
        if (next != wake) wakeGeneration++;
        wake = next;
        View.WakeTarget.Text = wake?.Target ?? "";
        return true;
    }

    static bool BootChanged(WakeSettings? old, WakeSettings? next) =>
        (old?.Boot == true || next?.Boot == true) &&
        (old?.Boot != next?.Boot || old?.Adapter != next?.Adapter || old?.Target != next?.Target);

    void WakeNow()
    {
        var target = View.Step == ScreenStep.Options ? ReadWake() : wake;
        if (target == null) return;
        wakeGeneration++;
        TryWake(target, true);
    }

    bool TryWake(WakeSettings target, bool reportFailure)
    {
        var route = WakeAdapters().FirstOrDefault(a => a.Id == target.Adapter);
        if (route != null)
        {
            try
            {
                if (!preview) route.Send(target.Target);
                WakeFeedback("Wake request sent. Allow time for the other PC to start.", false);
                return true;
            }
            catch (Exception e) when (e is SocketException or ArgumentException)
            {
                if (reportFailure) WakeFeedback("Couldn’t send the wake request. Check the adapter and MAC address.", true);
            }
        }
        else if (reportFailure) WakeFeedback("Saved Ethernet adapter unavailable. Check Wake-on-LAN in Settings.", true);
        return false;
    }

    internal async void AutomaticWake()
    {
        if (wake is not { Automatic: true } target) return;
        int generation = ++wakeGeneration;
        // Ethernet can take several seconds to regain a lease after resume.
        for (int attempt = 0; attempt <= 10; attempt++)
        {
            if (attempt != 0) await Task.Delay(2000);
            if (exiting || IsDisposed || generation != wakeGeneration || session != null && !reconnecting) return;
            if (TryWake(target, attempt == 10)) return;
        }
    }
}
