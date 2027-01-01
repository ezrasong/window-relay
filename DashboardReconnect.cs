using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace WindowRelay;

internal sealed partial class Dashboard
{
    static string TrustPath => Path.ChangeExtension(path, ".pair");
    bool settingsLoaded;
    RememberedPC? remembered;
    bool locked, holdReconnect, reconnecting;
    int reconnectGeneration;

    [DllImport("user32.dll")] static extern nint OpenInputDesktop(uint flags, bool inherit, uint access);
    [DllImport("user32.dll")] static extern bool CloseDesktop(nint desktop);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern bool GetUserObjectInformation(nint obj, int index, StringBuilder name, int length, out int needed);

    internal static bool Interactive()
    {
        const int ReadObjects = 1, Name = 2;
        var desktop = OpenInputDesktop(0, false, ReadObjects);
        if (desktop == 0) return false;
        try
        {
            var name = new StringBuilder(256);
            return GetUserObjectInformation(desktop, Name, name, name.Capacity * 2, out _) &&
                name.ToString().Equals("Default", StringComparison.OrdinalIgnoreCase);
        }
        finally { CloseDesktop(desktop); }
    }

    void SetupReconnect()
    {
        View.Reconnect.Click += (_, _) =>
        {
            holdReconnect = false;
            ScheduleReconnect();
        };
        View.Forget.Click += (_, _) => ForgetPC();
        if (preview || !File.Exists(TrustPath)) return;
        try
        {
            if (!settingsLoaded) throw new InvalidDataException();
            DisplayRemembered(RememberedPC.Open(File.ReadAllText(TrustPath)));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException or
            CryptographicException or AuthenticationException or InvalidDataException or JsonException)
        {
            View.SavedPair.Visibility = System.Windows.Visibility.Visible;
            View.SavedAddress.Text = "Pair again";
            View.Reconnect.IsEnabled = false;
            View.Feedback(settingsLoaded ? "Couldn’t verify the saved identity. Forget it and pair both PCs again." :
                "Settings missing or damaged. Forget this PC, review blocked apps and pair again.", true);
        }
    }

    void DisplayRemembered(RememberedPC? pc)
    {
        remembered = pc;
        View.SavedPair.Visibility = pc == null ? System.Windows.Visibility.Collapsed : System.Windows.Visibility.Visible;
        View.SavedAddress.Text = pc == null ? "" : (pc.Hosting ? "Host · " : "Join · ") + pc.Address;
        View.Reconnect.IsEnabled = pc != null;
    }

    void ForgetPC()
    {
        if (session != null) return;
        holdReconnect = true;
        reconnectGeneration++;
        try
        {
            if (!preview) File.Delete(TrustPath);
            DisplayRemembered(null);
            if (!preview && wake?.Automatic != true) UpdateSignIn(false);
            View.Feedback("Automatic pairing removed. Power sync has separate settings.");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        { View.Feedback("Couldn’t remove all saved settings. Check file and startup permissions.", true); }
    }

    void RememberPC(DeviceTrust trust, bool host, IPAddress address, string? adapter)
    {
        bool restore = View.RestoreAccess.IsChecked == true;
        var pc = new RememberedPC(trust, host, address.ToString(), View.Only,
            restore && View.Switcher.IsChecked == true, restore && View.AllowInput, adapter);
        SavePair(pc, enrolling: true);
    }

    void SavePair(RememberedPC pc, bool enrolling)
    {
        string temp = TrustPath + ".tmp";
        try
        {
            if (!preview)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(TrustPath)!);
                File.WriteAllText(temp, pc.Protect());
                File.Move(temp, TrustPath, true);
            }
            DisplayRemembered(pc);
            if (!enrolling) return;
            holdReconnect = false;
            if (!preview) UpdateSignIn(true);
            View.Feedback("PC remembered. Window Relay will reconnect at sign-in and unlock.");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException or System.Security.SecurityException)
        {
            View.Feedback(!enrolling ? "Connected, but couldn’t save the new host address." :
                remembered == pc ? "PC saved, but Windows startup couldn’t be enabled." :
                "Couldn’t save this PC. Pair again to enable reconnect.", true);
        }
    }

    void RestoreAccess(RememberedPC pc)
    {
        // A stricter local receive-only setting always takes priority.
        View.Receive.IsChecked = View.Only || pc.ReceiveOnly;
        View.Switcher.IsChecked = pc.AltTab && pc.ReceiveOnly == View.Only;
        View.Input.IsChecked = !View.Only && pc.Control;
        View.BrowserMenus.IsChecked = false;
    }

    async void ScheduleReconnect(int delay = 0)
    {
        if (preview || remembered == null || holdReconnect || locked || suspending || exiting) return;
        int generation = ++reconnectGeneration;
        if (delay != 0) await Task.Delay(delay);
        if (generation != reconnectGeneration || exiting || IsDisposed || locked || suspending || holdReconnect ||
            session != null || View.Step != ScreenStep.Connect || remembered is not { } pc || !CheckBlocklist()) return;
        await RunSession(pc.Hosting, IPAddress.Parse(pc.Address), Link.Port, automatic: pc);
    }

    async Task<Link> WaitForPC(RememberedPC pc, IPAddress ip, int port, CancellationToken token)
    {
        View.Heading.Text = "Reconnecting";
        View.Hint.Text = "Looking for the remembered PC on your network.";
        View.PairAddress.Text = "Searching…";
        View.CopyPending.Visibility = System.Windows.Visibility.Collapsed;
        View.PairHelp.Text = "Cancel to stop reconnecting and return to setup.";
        View.Status.Text = "Reconnecting";
        int delay = 1000;
        bool tryLast = true;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            bool fallback = false;
            try
            {
                if (preview || Interactive())
                {
                    var routes = Routes();
                    var route = pc.Hosting ? LanRoute.Host(routes, pc.HostAdapter, ip) : null;
                    var address = pc.Hosting ? route?.Local :
                        await Discovery.Find(routes, pc.Trust.PeerHash, token, preview ? port : Discovery.Port);
                    // Direct TCP still works when broadcasts are blocked. A saved host waits for its own adapter.
                    if (address == null && tryLast && pc.HostAdapter == null)
                    {
                        address = ip;
                        fallback = true;
                    }
                    if (address != null)
                    {
                        View.PairAddress.Text = address.ToString();
                        if (route != null) View.SetAddress(address.ToString(), route.Name);
                        var link = await ConnectRemembered(pc, address, route, port, token);
                        if (!token.IsCancellationRequested && (preview || (!locked && !suspending && Interactive())))
                        {
                            var updated = pc with { Address = address.ToString(), HostAdapter = route?.Id };
                            if (!pc.Hosting && View.Peer.Text.Trim() == pc.Address) View.Peer.Text = updated.Address;
                            if (updated != pc) SavePair(updated, enrolling: false);
                            return link;
                        }
                        link.Dispose();
                    }
                }
            }
            catch (AuthenticationException) when (fallback && !pc.Hosting)
            {
                // DHCP may have given the last address to someone else. Keep looking for the original identity.
                tryLast = false;
                View.PairHelp.Text = "The old address didn’t match. Looking for the remembered PC.";
            }
            catch (SocketException e) when (e.SocketErrorCode is SocketError.ConnectionRefused or SocketError.TimedOut or
                SocketError.HostUnreachable or SocketError.NetworkUnreachable or SocketError.AddressNotAvailable or
                SocketError.NetworkDown or SocketError.ConnectionReset)
            { }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
            catch (IOException e) when (e is EndOfStreamException || e.InnerException is SocketException) { }
            View.PairAddress.Text = "Searching…";
            await Task.Delay(delay, token);
            delay = Math.Min(delay * 2, 10_000);
        }
    }

    static async Task<Link> ConnectRemembered(RememberedPC pc, IPAddress address, LanRoute? route, int port, CancellationToken token)
    {
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
        void Changed(object? sender, EventArgs e)
        {
            // An accept on the previous lease can otherwise wait forever.
            try { attempt.Cancel(); }
            catch (ObjectDisposedException) { }
        }
        if (pc.Hosting) NetworkChange.NetworkAddressChanged += Changed;
        else attempt.CancelAfter(4000);
        try
        {
            return await Link.Pair(pc.Hosting, address, _ => Task.FromResult(false), attempt.Token, port: port,
                trusted: pc.Trust, advertise: route);
        }
        finally { if (pc.Hosting) NetworkChange.NetworkAddressChanged -= Changed; }
    }
}
