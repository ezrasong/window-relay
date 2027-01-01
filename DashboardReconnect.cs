using System.Net;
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

    void RememberPC(DeviceTrust trust, bool host, IPAddress address)
    {
        bool restore = View.RestoreAccess.IsChecked == true;
        var pc = new RememberedPC(trust, host, address.ToString(), View.Only,
            restore && View.Switcher.IsChecked == true, restore && View.AllowInput);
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
            holdReconnect = false;
            if (!preview) UpdateSignIn(true);
            View.Feedback("PC remembered. Window Relay will reconnect at sign-in and unlock.");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException or System.Security.SecurityException)
        {
            View.Feedback(remembered == pc ? "PC saved, but Windows startup couldn’t be enabled." :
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

    async Task<Link> WaitForPC(RememberedPC pc, IPAddress ip, int port, TaskCompletionSource? ready, CancellationToken token)
    {
        View.Heading.Text = "Reconnecting";
        View.Hint.Text = "Waiting for the remembered PC. You can minimize this window.";
        View.PairAddress.Text = pc.Address;
        View.CopyPending.Visibility = System.Windows.Visibility.Collapsed;
        View.PairHelp.Text = "Cancel to stop reconnecting and return to setup.";
        View.Status.Text = "Reconnecting";
        int delay = 1000;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (preview || Interactive())
                {
                    var link = await Link.Pair(pc.Hosting, ip, _ => Task.FromResult(false), token, ready, port, trusted: pc.Trust);
                    if (preview || (!locked && !suspending && Interactive())) return link;
                    link.Dispose();
                }
            }
            catch (SocketException e) when (e.SocketErrorCode is SocketError.ConnectionRefused or SocketError.TimedOut or
                SocketError.HostUnreachable or SocketError.NetworkUnreachable or SocketError.AddressNotAvailable or
                SocketError.NetworkDown or SocketError.ConnectionReset)
            { }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
            catch (IOException e) when (e is EndOfStreamException || e.InnerException is SocketException) { }
            await Task.Delay(delay, token);
            delay = Math.Min(delay * 2, 10_000);
        }
    }
}
