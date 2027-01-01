using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows.Forms.Integration;
using Microsoft.Win32;
using Ui = System.Windows.Controls;

namespace WindowRelay;

internal sealed partial class Dashboard : Form
{
    internal sealed record Prefs(string Peer, string Denied, int Edge, bool Park, bool ReceiveOnly = false, bool Join = false,
        int FrameRate = 120, bool PinCpu = false, WakeSettings? Wake = null);
    static readonly string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WindowRelay", "settings.json");
    internal readonly PanelView View = new();
    readonly NotifyIcon tray = new();
    readonly bool preview;
    CancellationTokenSource? session;
    TaskCompletionSource<bool>? confirmation;
    Relay? relay;
    bool exiting;
    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(nint hwnd, int attribute, ref int value, int size);

    public Dashboard(bool preview = false)
    {
        this.preview = preview;
        AutoScaleMode = AutoScaleMode.Dpi;
        Text = "Window Relay";
        StartPosition = FormStartPosition.CenterScreen;
        Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath) ?? SystemIcons.Application;
        ClientSize = new Size(528, 608);
        MinimumSize = new Size(440, 424);
        var host = new ElementHost { Dock = DockStyle.Fill, Child = View };
        Controls.Add(host);
        AutoScaleDimensions = new SizeF(96, 96);
        PerformAutoScale();

        if (preview) View.SetAddress("192.168.1.24", "Ethernet");
        else
        {
            Networks(false);
            try
            {
                if (File.Exists(path) && JsonSerializer.Deserialize<Prefs>(File.ReadAllText(path)) is { } p) LoadPrefs(p);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                View.Receive.IsChecked = true;
                View.Feedback("Couldn’t load settings. Receive only is on. Check blocked apps in Settings before pairing.", true);
            }
        }
        View.Next += Advance;
        View.Cancel += CancelOrBack;
        WireWake();
        SetupReconnect();
        View.OpenSettings += () => { View.Present(ScreenStep.Options); SelectWakeAdapter(false); PowerStatus(); };
        View.PickAddress += () => Networks(true);
        View.Reload += Scan;
        View.SendPage = page => relay?.SendPage(page) == true;
        tray.Text = "Window Relay";
        tray.Icon = Icon;
        var menu = tray.ContextMenuStrip = new ContextMenuStrip();
        menu.Items.Add("Show Window Relay", null, (_, _) => Reveal());
        var wakeItem = menu.Items.Add("Wake other PC", null, (_, _) => { Reveal(); WakeNow(); });
        var powerItem = menu.Items.Add("Pause power sync", null, (_, _) =>
        {
            powerPaused = !powerPaused;
            powerGeneration++;
        });
        var returnItem = menu.Items.Add("Return window", null, (_, _) => Return());
        var pauseItem = menu.Items.Add("Pause sharing", null, (_, _) =>
        {
            if (relay == null) return;
            relay.Pause(!relay.Paused);
            holdReconnect = relay.Paused;
        });
        var leaveItem = menu.Items.Add("Disconnect", null, (_, _) => Stop());
        menu.Opening += (_, _) =>
        {
            wakeItem.Visible = View.Step == ScreenStep.Connect && wake != null;
            powerItem.Visible = powerLink != null;
            powerItem.Text = powerPaused ? "Resume power sync" : "Pause power sync";
            returnItem.Enabled = relay is { Sharing: true } or { Viewing: true };
            pauseItem.Enabled = relay != null;
            pauseItem.Text = relay?.Paused == true ? "Resume sharing" : "Pause sharing";
            leaveItem.Enabled = session != null;
        };
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => Close());
        tray.DoubleClick += (_, _) => Reveal();
        Resize += (_, _) => { if (WindowState == FormWindowState.Minimized) { tray.Visible = true; Hide(); } };
        Load += (_, _) =>
        {
            ApplyTheme();
            if (!preview)
            {
                SystemEvents.SessionSwitch += SessionChanged;
                SystemEvents.PowerModeChanged += PowerChanged;
                SystemEvents.UserPreferenceChanged += ColorsChanged;
                RefreshPower();
                AutomaticWake();
                ScheduleReconnect();
            }
        };
    }

    internal void LoadPrefs(Prefs p)
    {
        View.Peer.Text = p.Peer ?? "";
        if (p.Join) View.Join.IsChecked = true;
        else View.Host.IsChecked = true;
        if (p.Edge == 1) View.LeftEdge.IsChecked = true;
        else View.RightEdge.IsChecked = true;
        View.Park.IsChecked = p.Park;
        View.Receive.IsChecked = p.ReceiveOnly;
        View.FrameRate = p.FrameRate;
        View.PinCpu.IsChecked = p.PinCpu;
        View.Blocklist.Text = p.Denied ?? "";
        wake = p.Wake is { } w && !string.IsNullOrWhiteSpace(w.Adapter) && WakeLan.Normalize(w.Target) != "" ? w : null;
        View.WakeTarget.Text = wake?.Target ?? "";
        View.AutoWake.IsChecked = wake?.Automatic == true;
        View.BootWake.IsChecked = wake?.Boot == true && wake.Automatic;
        View.SyncSleep.IsChecked = wake?.SyncSleep == true;
        View.SyncShutdown.IsChecked = wake?.SyncShutdown == true;
        wakeAdapter = wake?.Adapter;
        settingsLoaded = p.Denied != null;
        View.Present(ScreenStep.Connect);
    }
    internal string[] Blocked()
    {
        return View.Blocklist.Text.Split([',', ';', '\n', '\r'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(Windows.Normalize).Distinct(StringComparer.OrdinalIgnoreCase).Select(n => n + ".exe").ToArray();
    }
    bool CheckBlocklist()
    {
        if (Blocked().All(name => Offer.Valid(Windows.Normalize(name)))) return true;
        View.Present(ScreenStep.Options);
        View.Feedback("Enter executable names separated by commas. Remove wildcards or empty names.", true);
        View.Blocklist.Focus();
        return false;
    }
    bool Save()
    {
        if (preview) return true;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var p = new Prefs(View.Peer.Text.Trim(), string.Join(", ", Blocked()), (int)View.Side,
                View.Park.IsChecked == true, View.Only, !View.Hosting, View.FrameRate, View.PinCpu.IsChecked == true, wake);
            File.WriteAllText(path, JsonSerializer.Serialize(p));
            settingsLoaded = true;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (!exiting) View.Feedback("Couldn’t save settings. Changes apply until you close the app.", true);
            return false;
        }
    }

    void ApplyTheme()
    {
        bool dark = PanelView.IsDark;
        View.Theme(dark);
        int value = dark ? 1 : 0;
        _ = DwmSetWindowAttribute(Handle, 20, ref value, sizeof(int));
    }
    void ColorsChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (!exiting && IsHandleCreated) BeginInvoke((Action)ApplyTheme);
    }
    void SessionChanged(object sender, SessionSwitchEventArgs e)
    {
        if (e.Reason is SessionSwitchReason.SessionLock or SessionSwitchReason.ConsoleDisconnect or SessionSwitchReason.RemoteDisconnect)
        {
            locked = true;
            Stop(system: true);
        }
        else if (e.Reason is SessionSwitchReason.SessionUnlock or SessionSwitchReason.ConsoleConnect or SessionSwitchReason.RemoteConnect)
        {
            locked = false;
            ScheduleReconnect(600);
        }
    }
    void PowerChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Suspend) Suspending();
        else if (e.Mode == PowerModes.Resume) Resumed();
    }
    internal void StartInTray() { tray.Visible = true; Hide(); }
    void Reveal() { ShowInTaskbar = true; Show(); WindowState = FormWindowState.Normal; Activate(); tray.Visible = false; }

    void Networks(bool menu)
    {
        try
        {
            var adapters = NetworkInterface.GetAllNetworkInterfaces();
            var addresses = Link.Addresses();
            if (addresses.Length == 0) { View.SetAddress("", ""); return; }
            string Name(IPAddress ip) => adapters.FirstOrDefault(n => n.GetIPProperties().UnicastAddresses.Any(a => a.Address.Equals(ip)))?.Name ?? "";
            if (!addresses.Any(ip => ip.ToString() == View.LocalAddress)) View.SetAddress(addresses[0].ToString(), Name(addresses[0]));
            if (!menu) return;
            var options = new Ui.ContextMenu { PlacementTarget = View.Address, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom, MinWidth = View.Address.ActualWidth };
            foreach (var ip in addresses)
            {
                var adapter = Name(ip);
                var item = new Ui.MenuItem { Header = ip + "    " + adapter.Replace("_", "__"), IsChecked = ip.ToString() == View.LocalAddress };
                item.Click += (_, _) => View.SetAddress(ip.ToString(), adapter);
                options.Items.Add(item);
            }
            options.IsOpen = true;
        }
        catch (NetworkInformationException) { View.SetAddress("", ""); }
    }
    void Advance()
    {
        switch (View.Step)
        {
            case ScreenStep.Connect: Connect(); break;
            case ScreenStep.Options: CancelOrBack(); break;
            case ScreenStep.Verify:
                View.Present(ScreenStep.Waiting);
                confirmation?.TrySetResult(true);
                break;
            case ScreenStep.Choose: SendSelected(); break;
            case ScreenStep.Share:
            case ScreenStep.View: Return(); break;
            default: Stop(); break;
        }
    }
    bool saving;
    async void CancelOrBack()
    {
        if (saving) return;
        if (View.Step == ScreenStep.Options)
        {
            var previous = wake;
            if (!CheckBlocklist() || !ApplyWake()) return;
            if (!preview)
            {
                bool changed = BootChanged(previous, wake);
                bool signIn = remembered != null || wake?.Automatic == true || previous?.Automatic == true;
                saving = true;
                View.IsEnabled = false;
                try
                {
                    if (!Save()) { wake = previous; return; }
                    if (signIn) UpdateSignIn(remembered != null || wake?.Automatic == true);
                    if (changed) await BootWake.Update(wake);
                }
                catch (Exception e) when (e is UnauthorizedAccessException or IOException or System.Security.SecurityException
                    or System.ComponentModel.Win32Exception or InvalidOperationException or ArgumentException)
                {
                    wake = previous;
                    Save();
                    if (signIn)
                    {
                        try { UpdateSignIn(remembered != null || previous?.Automatic == true); }
                        catch (Exception) { WakeFeedback("Check Window Relay in Windows Startup Apps. Couldn’t restore sign-in settings.", true); return; }
                    }
                    WakeFeedback(changed ? "Boot task unchanged. Approve the administrator prompt or undo the change." :
                        "Couldn’t change Windows startup. Check permissions and the app location.", true);
                    return;
                }
                finally { saving = false; View.IsEnabled = true; }
            }
            View.Present(ScreenStep.Connect);
            if (previous != wake) RefreshPower();
            View.Settings.Focus();
        }
        else Stop();
    }
    void Return() { relay?.Recall(); relay?.ReturnViewer(); }
    void Stop(bool system = false)
    {
        reconnectGeneration++;
        if (!system) holdReconnect = true;
        confirmation?.TrySetResult(false);
        session?.Cancel();
        relay?.Close();
    }

    [DllImport("user32.dll")] static extern bool EnumWindows(Func<nint, nint, bool> callback, nint data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(nint w, System.Text.StringBuilder buf, int count);
    static List<WindowRow> Available(string[] blocked, bool titles)
    {
        var rows = new List<WindowRow>();
        EnumWindows((w, _) =>
        {
            if (!Windows.IsWindowVisible(w) || Windows.IsIconic(w)) return true;
            if (Windows.Identify(w, blocked) is { } key)
            {
                var s = new System.Text.StringBuilder(256);
                if (titles) GetWindowText(w, s, s.Capacity);
                rows.Add(new(key, s.Length == 0 ? "Untitled" : s.ToString()));
            }
            return true;
        }, 0);
        return rows;
    }
    void Scan()
    {
        if (View.Only || relay == null || relay.Paused) return;
        View.UpdateChoices(Available(Blocked(), true));
        View.Feedback("");
    }
    void SendSelected()
    {
        if (View.Choices.SelectedItem is not WindowRow row) return;
        if (Windows.Identify(row.Key.Handle, Blocked()) != row.Key)
        {
            Scan();
            View.Feedback("That window is no longer available. Choose another one.", true);
            return;
        }
        relay?.Share(row.Key.Handle);
    }
    void UpdateState(string message = "")
    {
        if (exiting || relay == null || session?.IsCancellationRequested != false) return;
        if (relay.Paused)
        {
            View.Present(ScreenStep.Receive);
            View.DisplayPages(false);
            View.Heading.Text = "Sharing paused";
            View.Hint.Text = "This PC won’t send or receive windows.";
            View.Route.Visibility = System.Windows.Visibility.Collapsed;
            View.LiveName.Text = "To resume";
            View.LiveDetail.Text = "Minimize this window, right-click the tray icon and choose Resume sharing.";
        }
        else if (relay.Sharing) View.Present(ScreenStep.Share, relay.SharedApp, relay.AwaitingFrame);
        else if (relay.Viewing) View.Present(ScreenStep.View, relay.ViewedApp);
        else
        {
            View.Present(View.Only ? ScreenStep.Receive : ScreenStep.Choose);
            Scan();
            if (message != "") View.Feedback(message, message != "Window returned.");
        }
    }

    internal static bool TryAddress(string text, out IPAddress ip)
    {
        ip = IPAddress.None;
        var input = text.Trim();
        if (!IPAddress.TryParse(input, out var address) || address.ToString() != input ||
            address.AddressFamily != AddressFamily.InterNetwork || !Link.Local(address) || IPAddress.IsLoopback(address)) return false;
        ip = address; return true;
    }
    async void Connect()
    {
        if (session != null) return;
        bool server = View.Hosting;
        bool find = !server && string.IsNullOrWhiteSpace(View.Peer.Text);
        if (!TryAddress(server ? View.LocalAddress : View.Peer.Text, out var ip) && !find)
        {
            if (server) View.Feedback("Choose a private network adapter to host a session.", true);
            else View.AddressFeedback("Leave blank to find the host or enter its private IPv4 address.");
            return;
        }
        if (!CheckBlocklist()) return;
        if (preview) return;
        if (!Save()) return;
        await RunSession(server, find ? null : ip, Link.Port);
    }
    internal Task RunTestPeer(bool server, int port, TaskCompletionSource? ready = null)
    {
        if (!preview || !View.Only) throw new InvalidOperationException("Only test receive-only previews on loopback.");
        return RunSession(server, server ? IPAddress.Loopback : null, port, ready);
    }
    internal Task TestReconnect(int port, bool staleAddress = false)
    {
        if (!preview || remembered is not { ReceiveOnly: true } pc || session != null) throw new InvalidOperationException();
        if (staleAddress)
        {
            pc = pc with { Address = "127.0.0.2" };
            DisplayRemembered(pc);
        }
        return RunSession(pc.Hosting, IPAddress.Parse(pc.Address), port, automatic: pc);
    }
    LanRoute[] Routes() => preview ? [LanRoute.Loopback] : LanRoute.Available();

    async Task<IPAddress?> FindHost(int port, CancellationToken token)
    {
        View.Heading.Text = "Finding the host";
        View.PairAddress.Text = "Searching…";
        View.PairHelp.Text = "Choose Host session on the other PC.";
        for (int attempt = 0; attempt < 6; attempt++)
        {
            token.ThrowIfCancellationRequested();
            var found = await Discovery.Find(Routes(), null, token, preview ? port : Discovery.Port);
            if (found != null)
            {
                View.PairAddress.Text = found.ToString();
                View.Heading.Text = "Connecting…";
                View.PairHelp.Text = "Compare the codes on both PCs before accepting.";
                return found;
            }
            await Task.Delay(500, token);
        }
        return null;
    }

    async Task RunSession(bool server, IPAddress? ip, int port, TaskCompletionSource? ready = null, RememberedPC? automatic = null)
    {
        using var cancelSession = new CancellationTokenSource();
        session = cancelSession;
        reconnecting = automatic != null;
        bool retry = false;
        string reason = "The other PC disconnected.";
        try
        {
            View.Present(ScreenStep.Pairing);
            ip ??= await FindHost(port, cancelSession.Token);
            if (ip == null)
            {
                reason = "No host found. Start Host session on the other PC or enter its address to join directly.";
                return;
            }
            var peer = automatic == null ? SelectedPeer() : null;
            var route = server && automatic == null ? Routes().FirstOrDefault(r => r.Local.Equals(ip)) : null;
            using var link = automatic == null
                ? await Link.Pair(server, ip, Confirm, cancelSession.Token, ready, port, peer, () => View.Remember.IsChecked == true, advertise: route)
                : await WaitForPC(automatic, ip, port, cancelSession.Token);
            if (cancelSession.IsCancellationRequested || exiting) return;
            reconnecting = false;
            if (automatic != null) RestoreAccess(automatic);
            View.RemoteIp = link.PeerAddress;
            using var scheduling = View.Only && !preview ? new ReceiverScheduling(View.PinCpu.IsChecked == true) : null;
            var blocked = Blocked();
            relay = new Relay(this, link, View.Side, blocked, View.AllowInput, View.Park.IsChecked == true, UpdateState, View.Only,
                frameRate: View.FrameRate, enumerate: () => Available(blocked, false).Select(row => row.Key),
                browserPopups: View.BrowserMenus.IsChecked == true);
            relay.PageReceived += View.ReceivePage;
            if (View.Switcher.IsChecked == true)
            {
                if (View.Only) relay.ShowRemoteWindows(true);
                else relay.OfferAll(true);
            }
            UpdateState();
            LinkPower(peer, link.PowerKey);
            if (link.Approved != null) RememberPC(link.Approved, server, ip, route?.Id);
            retry = automatic != null || link.Approved != null && remembered?.Trust == link.Approved;
            await relay.Listen(cancelSession.Token);
        }
        catch (Exception ex)
        {
            reason = ex switch
            {
                System.Security.Authentication.AuthenticationException when automatic != null =>
                    "Couldn’t verify the remembered PC. Check the host address and pair both PCs again.",
                IOException when relay == null && ex.Message.Contains("Remember this PC") => ex.Message,
                IOException when automatic != null && relay == null => "Reconnect interrupted. Check both PCs and try again.",
                OperationCanceledException => "Pairing timed out. Start a new session on both PCs.",
                SocketException { SocketErrorCode: SocketError.AddressAlreadyInUse } => "Another session is using this address. Close it and try again.",
                SocketException when !server => "Can’t reach the host. Check the address and make sure it’s waiting for you.",
                SocketException => "Can’t host on this address. Choose another network adapter and try again.",
                IOException or ObjectDisposedException when relay != null => "The connection ended. Reconnect to share again.",
                IOException => "Pairing ended. Start a new session on both PCs.",
                _ => "Connection failed. " + ex.Message
            };
        }
        finally
        {
            relay?.Close(); relay = null; session = null; confirmation = null;
            reconnecting = false;
            if (!exiting)
            {
                View.Remember.IsChecked = View.RestoreAccess.IsChecked = false;
                View.Input.IsChecked = View.Switcher.IsChecked = View.BrowserMenus.IsChecked = false;
                View.UpdateChoices([]);
                View.Codes("\n");
                View.Present(ScreenStep.Connect);
                if (!cancelSession.IsCancellationRequested) View.Feedback(reason, true);
                if (retry && !cancelSession.IsCancellationRequested) ScheduleReconnect(1500);
            }
        }
    }
    Task<bool> Confirm(string codes)
    {
        if (exiting || session?.IsCancellationRequested != false) return Task.FromResult(false);
        confirmation = new(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!preview) Reveal();
        View.Codes(codes); View.Present(ScreenStep.Verify);
        return confirmation.Task;
    }
    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (saving && e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; return; }
        // A session query can still be cancelled by another program.
        if (e.CloseReason != CloseReason.WindowsShutDown) { exiting = true; Stop(); if (settingsLoaded) Save(); }
        base.OnFormClosing(e);
    }
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            powerGeneration++;
            powerLink?.Dispose();
            SystemEvents.SessionSwitch -= SessionChanged;
            SystemEvents.PowerModeChanged -= PowerChanged;
            SystemEvents.UserPreferenceChanged -= ColorsChanged;
            tray.Dispose();
        }
        base.Dispose(disposing);
    }
}
