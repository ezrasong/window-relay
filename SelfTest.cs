using System.Net;
using System.Net.Sockets;
using System.Drawing.Imaging;

namespace WindowRelay;

// Runs only on explicit --self-test. No user windows or desktop pixels are read.
internal static class SelfTest
{
    static readonly List<string> report = [];
    static void Check(bool condition, string label)
    {
        if (!condition) throw new InvalidOperationException("Failed: " + label);
        report.Add("PASS  " + label);
    }
    public static int Run(string resultPath, bool fixtures)
    {
        int exit = 0;
        var context = new ApplicationContext();
        var start = new System.Windows.Forms.Timer { Interval = 20 };
        start.Tick += async (_, _) =>
        {
            start.Stop();
            try
            {
                TestWakeLan();
                TestShutdownSignal();
                await TestPowerSync();
                await TestDiscovery();
                await TestRememberedPC();
                await Tests();
                if (fixtures)
                {
                    Check(Dashboard.Interactive(), "Reconnect recognizes the unlocked Windows desktop");
                    await AppTests.Run(report, Path.GetDirectoryName(Path.GetFullPath(resultPath))!);
                }
                using var form = new Dashboard(true) { StartPosition = FormStartPosition.Manual, Location = new Point(-20000, -20000), ShowInTaskbar = false };
                form.Show();
                await Task.Delay(140);
                Check(form.View.ActualWidth > 300 && form.View.ActualHeight > 300, "Dashboard hosted in native window");
                TestPanel(form, resultPath);
                await DashboardPairing(form);
            }
            catch (Exception e) { report.Add(e.ToString()); exit = 1; }
            finally { File.WriteAllLines(resultPath, report); context.ExitThread(); }
        };
        start.Start();
        Application.Run(context);
        return exit;
    }
    static void TestWakeLan()
    {
        Check(Dashboard.SignInCommand(@"D:\Apps\Window Relay\WindowRelay.exe") ==
            "\"D:\\Apps\\Window Relay\\WindowRelay.exe\" --tray", "Sign-in launches the quoted executable in the tray");
        const string mac = "02-1A-2B-3C-4D-5E";
        var adapter = Guid.NewGuid();
        var boot = BootWake.Script(adapter.ToString(), mac);
        Check(boot.Contains(adapter.ToString("B")) && boot.Contains(string.Join(",", WakeLan.Packet(mac))),
            "Boot wake uses the selected adapter and the same magic packet");
        try { BootWake.Script("bad adapter", mac); throw new Exception("Invalid boot adapter accepted"); }
        catch (ArgumentException) { Check(true, "Boot wake requires a typed adapter GUID"); }
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        var task = BootWake.Registration(boot, identity.User!);
        Check(task.Contains("-AtStartup") && task.Contains("S-1-5-19") && task.Contains("-RunLevel Limited") &&
            !task.Contains("WindowRelay.exe") && BootWake.Registration(null, identity.User!).Contains("Unregister-ScheduledTask"),
            "Boot task uses Local Service and can be removed independently of the app path");
        Check(WakeLan.Normalize("02:1a:2b:3c:4d:5e") == mac && WakeLan.Normalize(" 021a2b3c4d5e ") == mac,
            "Wake accepts Windows, colon and plain MAC formats");
        Check(new[] { "", "00-00-00-00-00-00", "ff:ff:ff:ff:ff:ff", "011A2B3C4D5E", "02:1A-2B:3C:4D:5E",
            "021A2B3C4D5", "021A2B3C4D5G" }.All(s => WakeLan.Normalize(s) == ""), "Wake rejects malformed and non-unicast addresses");
        Check(Convert.ToHexString(WakeLan.Packet(mac)) == "FFFFFFFFFFFF" + string.Concat(Enumerable.Repeat("021A2B3C4D5E", 16)),
            "Wake magic packet has a six-byte sync prefix and 16 target copies");
        static string? Broadcast(string ip, int prefix) => WakeLan.SubnetBroadcast(IPAddress.Parse(ip), prefix)?.ToString();
        Check(Broadcast("192.168.1.24", 24) == "192.168.1.255" && Broadcast("10.1.2.42", 23) == "10.1.3.255" &&
            Broadcast("172.16.3.66", 26) == "172.16.3.127", "Wake uses the Ethernet subnet mask");
        Check(Broadcast("192.168.0.1", 12) == null && Broadcast("10.1.1.1", 31) == null &&
            Broadcast("127.0.0.1", 8) == null && Broadcast("203.0.113.1", 24) == null && Broadcast("::1", 64) == null,
            "Wake stays within private broadcast-capable IPv4 networks");
        using var receiver = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        receiver.Client.ReceiveTimeout = 1500;
        var route = new WakeLan("fixture", "Test", "02-AA-BB-CC-DD-EE", IPAddress.Loopback, IPAddress.Loopback);
        int port = ((IPEndPoint)receiver.Client.LocalEndPoint!).Port;
        try { route.Send(route.Mac, port); throw new Exception("Wake targeted this PC."); }
        catch (ArgumentException) { Check(true, "Wake rejects this adapter’s own MAC address"); }
        route.Send(mac, port);
        var sender = new IPEndPoint(IPAddress.Any, 0);
        Check(receiver.Receive(ref sender).SequenceEqual(WakeLan.Packet(mac)) && sender.Address.Equals(route.Local),
            "Wake sends one complete datagram from the selected adapter on loopback");
    }
    static async Task TestDiscovery()
    {
        var old = IPAddress.Parse("192.168.1.10");
        var wired = new LanRoute("eth", "Ethernet", IPAddress.Parse("192.168.1.18"), 24, IPAddress.Parse("192.168.1.255"));
        var other = new LanRoute("wifi", "Wi-Fi", IPAddress.Parse("10.0.0.5"), 24, IPAddress.Parse("10.0.0.255"));
        Check(wired.Contains(old) && !wired.Contains(other.Local) && !wired.Contains(wired.Local) &&
            !wired.Contains(wired.Broadcast) && !wired.Contains(IPAddress.Loopback), "Discovery stays on the local subnet");
        Check(LanRoute.Host([other, wired], null, old) == wired &&
            LanRoute.Host([other, wired], "eth", other.Local) == wired && LanRoute.Host([other], "eth", old) == null,
            "Follow DHCP changes on the selected adapter and migrate address-only profiles");
        var hash = new byte[32];
        var request = Discovery.Query(true);
        Check(Discovery.Reply(request, null) == null && Discovery.Reply(Discovery.Query(false), hash) == null &&
            Discovery.Reply(request[..19], hash) == null && Discovery.Reply([.. request, 1], hash) == null &&
            !Discovery.Reply(request, hash)!.SequenceEqual(Discovery.Reply(Discovery.Query(true), hash)!),
            "Discovery separates first pairing from remembered PCs and rejects malformed or stale probes");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        foreach (var identity in new byte[]?[] { null, hash })
        {
            using var host = Discovery.Advertise(LanRoute.Loopback, identity, 0)!;
            int port = ((IPEndPoint)host.Client.LocalEndPoint!).Port;
            Check(await Discovery.Find([LanRoute.Loopback], identity, timeout.Token, port) is { } found &&
                found.Equals(IPAddress.Loopback), identity == null ? "Find a host for first pairing" : "Find the remembered host over UDP");
            Check(await Discovery.Find([LanRoute.Loopback], Enumerable.Repeat((byte)1, 32).ToArray(), timeout.Token, port, 120) == null,
                "Ignore discovery replies from an unrelated host");
            using var cancel = new CancellationTokenSource();
            var search = Discovery.Find([LanRoute.Loopback], new byte[31], cancel.Token, port);
            cancel.Cancel();
            try { await search; throw new Exception("Search ignored cancellation"); }
            catch (OperationCanceledException) { Check(true, "Cancel discovery while waiting for a peer"); }
        }
    }
    static async Task TestRememberedPC()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        int prompts = 0;
        Task<bool> Approve(string _) { prompts++; return Task.FromResult(true); }
        async Task<(Link Host, Link Join)> Pair(DeviceTrust? host = null, DeviceTrust? join = null, bool both = true)
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            int port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var a = Link.Pair(true, IPAddress.Loopback, Approve, timeout.Token, ready, port, remember: () => true, trusted: host);
            await ready.Task.WaitAsync(timeout.Token);
            var b = Link.Pair(false, IPAddress.Loopback, Approve, timeout.Token, null, port, remember: () => both, trusted: join);
            await Task.WhenAll(a, b);
            return (a.Result, b.Result);
        }
        var first = await Pair();
        using var host = first.Host;
        using var join = first.Join;
        Check(prompts == 2 && host.Approved != null && join.Approved != null, "Remembering a PC requires both approvals");
        var profile = new RememberedPC(host.Approved!, true, "192.168.1.10", false, true, true);
        var saved = profile.Protect();
        var restored = RememberedPC.Open(saved);
        Check(restored.AltTab && restored.Control && restored.Hosting && restored.Address == profile.Address,
            "Remembered identity and selected access survive protected storage");
        Check(restored.HostAdapter == null && RememberedPC.Open((profile with { HostAdapter = "eth" }).Protect()).HostAdapter == "eth",
            "Remember the host adapter without requiring one on older profiles");
        var corrupt = Convert.FromBase64String(saved);
        corrupt[^1] ^= 1;
        try { RememberedPC.Open(Convert.ToBase64String(corrupt)); throw new Exception("Corrupt trust accepted"); }
        catch (System.Security.Cryptography.CryptographicException) { Check(true, "Reject damaged saved trust"); }
        var resumed = await Pair(restored.Trust, join.Approved);
        using var a = resumed.Host;
        using var b = resumed.Join;
        await b.Send(Kind.Ping, Guid.Empty);
        Check((await a.Read()).Type == Kind.Ping && prompts == 2 && a.PowerKey == null && b.PowerKey == null,
            "Mutual TLS reconnects without a prompt and leaves power pairing untouched");
        try
        {
            await Pair(restored.Trust with { PeerHash = new byte[32] }, join.Approved);
            throw new Exception("Wrong certificate was accepted");
        }
        catch (Exception e) when (e is System.Security.Authentication.AuthenticationException or IOException)
        { Check(prompts == 2, "Automatic reconnect rejects a changed identity without a manual fallback"); }
        try { await Pair(both: false); throw new Exception("One-sided trust accepted"); }
        catch (IOException e) when (e.Message.Contains("Remember")) { Check(true, "One-sided opt-in cannot save trust"); }
    }
    static void TestShutdownSignal()
    {
        DateTime now = DateTime.UtcNow;
        bool Follows(string type = "power off", string process = "StartMenuExperienceHost.exe (PC)",
            bool ending = true, int flags = 0, int age = 2) =>
            ShutdownSignal.Confirmed(ending, flags, now.AddSeconds(-1), now, now.AddSeconds(-age), type, process);
        Check(Follows() && Follows(process: @"System32\winlogon.exe (PC)"), "Confirmed Windows power off can sync");
        Check(!Follows("restart") && !Follows("unknown") && !Follows(ending: false) &&
            !Follows(flags: int.MinValue) && !Follows(flags: 1) && !Follows(flags: 0x40000000),
            "Restarts, sign-outs, app servicing and cancelled shutdowns do not sync");
        Check(!Follows(process: "shutdown.exe") && !Follows(process: "TrustedInstaller.exe") &&
            !Follows(age: 20) && !Follows(age: -1) &&
            !ShutdownSignal.Confirmed(true, 0, default, now, now, "power off", "explorer.exe"),
            "Unrelated, echoed and stale shutdown events are ignored");
        Check(Dashboard.ShutdownAllowed(5, 5, false, false, 30_000, 60_000) &&
            !Dashboard.ShutdownAllowed(5, 6, false, false, 30_000, 60_000) &&
            !Dashboard.ShutdownAllowed(5, 5, true, false, 30_000, 60_000) &&
            !Dashboard.ShutdownAllowed(5, 5, false, true, 30_000, 60_000) &&
            !Dashboard.ShutdownAllowed(5, 5, false, false, 36_000, 60_000) &&
            !Dashboard.ShutdownAllowed(5, 5, false, false, 30_000, 59_999),
            "Input, fullscreen, pause, stalled countdown and recent resume cancel shutdown");
        Check(Dashboard.ShutdownArguments == "/s /t 0", "Shutdown never forces applications to close or uses a positive system timeout");
    }
    static async Task TestPowerSync()
    {
        Check(Dashboard.SleepAllowed(60_000, false, false, 60_000) &&
            !Dashboard.SleepAllowed(59_999, false, false, 90_000) &&
            !Dashboard.SleepAllowed(90_000, true, false, 90_000) &&
            !Dashboard.SleepAllowed(90_000, false, true, 90_000) &&
            !Dashboard.SleepAllowed(90_000, false, false, 59_999),
            "Recent input, fullscreen, pause and recent resume block linked sleep");
        Check(Dashboard.CanNotify(false, false, false, 1, 0) &&
            !Dashboard.CanNotify(true, false, false, 1, 0) &&
            !Dashboard.CanNotify(false, true, false, 1, 0) &&
            !Dashboard.CanNotify(false, false, true, 1, 0) &&
            !Dashboard.CanNotify(false, false, false, 1, 2), "Sleep never echoes a remote request or duplicate suspend event");
        var a = new PowerPeer("02-AA-AA-AA-AA-AA", "02-BB-BB-BB-BB-BB");
        var b = new PowerPeer(a.Target, a.Local);
        var key = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        string saved = a.Protect(key);
        Check(a.Open(saved)!.SequenceEqual(key) && b.Open(saved) == null && a.Open("bad data") == null,
            "Sleep key storage is protected for the local user and bound to the selected pair");
        var left = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var right = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int count = 0;
        using var sender = new PowerSync(a, key, _ => left.TrySetResult(), 0);
        using var receiver = new PowerSync(b, key, _ => { Interlocked.Increment(ref count); right.TrySetResult(); }, 0);
        using var stranger = new PowerSync(a, new byte[32], _ => { }, 0);
        var packet = sender.Packet(100);
        Check(!receiver.Accept(packet[..49], 100) && !receiver.Accept(packet, 116) && !receiver.Accept(packet, 84) &&
            !receiver.Accept(stranger.Packet(100), 100) && !sender.Accept(packet, 100),
            "Sleep rejects truncated, stale, future, unauthenticated and reflected requests");
        Check(receiver.Accept(packet, 101) && !receiver.Accept(packet, 101), "Sleep ignores replayed requests");
        var route = new WakeLan("test", "Loopback", a.Local, IPAddress.Loopback, IPAddress.Loopback);
        sender.Send(route, receiver.LocalPort);
        await right.Task.WaitAsync(TimeSpan.FromSeconds(2));
        receiver.Send(route with { Mac = b.Local }, sender.LocalPort);
        await left.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Check(count == 1, "Bidirectional sleep requests over UDP deliver repeated copies only once");
        const PowerAction both = PowerAction.Sleep | PowerAction.Shutdown;
        Check((a with { Actions = both }).Open(saved) == null, "Sleep-only credentials cannot authorize shutdown");
        var shutdown = new TaskCompletionSource<PowerAction>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var powerA = new PowerSync(a with { Actions = both }, key, _ => { }, 0);
        using var powerB = new PowerSync(b with { Actions = both }, key, action => shutdown.TrySetResult(action), 0);
        var changed = powerA.Packet(200);
        changed[2] = (byte)'D';
        Check(!powerB.Accept(changed, 200) && !receiver.Accept(powerA.Packet(DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 1,
            PowerAction.Shutdown), DateTimeOffset.UtcNow.ToUnixTimeSeconds()), "Shutdown requires a signed action and explicit permission");
        powerA.Send(route, powerB.LocalPort, PowerAction.Shutdown);
        Check(await shutdown.Task.WaitAsync(TimeSpan.FromSeconds(2)) == PowerAction.Shutdown,
            "Signed shutdown request reaches the paired loopback listener without executing a shutdown");
        foreach (var (local, remote) in new (PowerPeer, PowerPeer?)[]
        {
            (a, null), (a, new(b.Local, "02-00-00-00-00-01")), (a, b with { Actions = both }),
            (a with { Actions = PowerAction.Shutdown }, b with { Actions = PowerAction.Shutdown }),
            (a with { Actions = both }, b with { Actions = both })
        })
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            int port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var host = Link.Pair(true, IPAddress.Loopback, _ => Task.FromResult(true), limit.Token, ready, port, local);
            await ready.Task.WaitAsync(limit.Token);
            using var join = await Link.Pair(false, IPAddress.Loopback, _ => Task.FromResult(true), limit.Token, null, port, remote);
            using var paired = await host;
            if (local.Actions.HasFlag(PowerAction.Shutdown))
            {
                Check(paired.PowerKey is { Length: 32 } && paired.PowerKey.SequenceEqual(join.PowerKey!),
                    local.Actions == both ? "Verified peers can link shutdown and sleep together" :
                    "Verified peers can link shutdown alone");
                continue;
            }
            Check(join.PowerKey == null && paired.PowerKey == null, remote == null ?
                "One-sided sleep opt-in cannot create a sleep key" : remote.Actions == both ?
                "Power pairing requires matching shutdown permissions" : "An unrelated Ethernet peer cannot link sleep");
        }
    }
    static void Press(System.Windows.Controls.Button b)
    {
        if (!b.IsEnabled || !b.IsVisible) throw new InvalidOperationException("Button unavailable: " + b.Name);
        b.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
    }
    static int DashboardPort()
    {
        // The loopback dashboard uses one number for both protocols. Windows reserves different
        // ephemeral ranges for TCP and UDP, so a free TCP port alone may not support discovery.
        for (int attempt = 0; attempt < 32; attempt++)
        {
            using var tcp = new TcpListener(IPAddress.Loopback, 0);
            tcp.Start();
            int port = ((IPEndPoint)tcp.LocalEndpoint).Port;
            using var udp = Discovery.Advertise(LanRoute.Loopback, null, port);
            if (udp != null) return port;
        }
        throw new IOException("No shared TCP and UDP loopback port available for the dashboard test.");
    }

    static async Task DashboardPairing(Dashboard form)
    {
        using var other = new Dashboard(true) { StartPosition = FormStartPosition.Manual, Location = new Point(-20000, -20000), ShowInTaskbar = false };
        other.Show();
        var a = form.View;
        var b = other.View;
        var (warning, title, cancel) = form.ShutdownNotice();
        warning.WindowStartupLocation = System.Windows.WindowStartupLocation.Manual;
        warning.Left = warning.Top = -20000;
        warning.ShowInTaskbar = false;
        warning.Show();
        Check(warning.IsVisible && !warning.ShowActivated && title.Text.Contains("30 seconds"),
            "Shutdown warning shows the countdown without taking focus");
        Press(cancel);
        Check(!warning.IsVisible, "Keep this PC on closes the shutdown warning");
        void PressKey(System.Windows.UIElement element, System.Windows.Input.Key key)
        {
            var evt = new System.Windows.Input.KeyEventArgs(System.Windows.Input.Keyboard.PrimaryDevice,
                System.Windows.PresentationSource.FromVisual(element), Environment.TickCount, key)
            { RoutedEvent = System.Windows.Input.Keyboard.PreviewKeyDownEvent };
            element.RaiseEvent(evt);
        }
        PressKey(a.Host, System.Windows.Input.Key.Right);
        Check(!a.Hosting, "Keyboard picks Join with the right arrow");
        PressKey(a.Join, System.Windows.Input.Key.Left);
        Check(a.Hosting, "Keyboard returns to Host with the left arrow");
        Press(a.Settings);
        Check(a.Step == ScreenStep.Options, "Open settings from host screen");
        Check(!a.WakeTest.IsEnabled && !a.AutoWake.IsEnabled && a.WakeLocal.Text == "02-AA-BB-CC-DD-EE",
            "Wake controls start off and display this PC’s Ethernet address");
        a.WakeTarget.Text = a.WakeLocal.Text;
        Press(a.WakeTest);
        Check(a.WakeNotice.Text.Contains("other PC") && a.Step == ScreenStep.Options, "Wake setup rejects a local address");
        a.WakeTarget.Text = "02:11:22:33:44:55";
        Check(a.SyncSleep.IsEnabled && a.SyncSleep.IsChecked != true, "Sleep sync needs opt-in even with a wake address");
        a.SyncSleep.IsChecked = true;
        Check(a.SyncShutdown.IsEnabled && a.SyncShutdown.IsChecked != true, "Sleep sync leaves shutdown off");
        a.SyncShutdown.IsChecked = true;
        a.AutoWake.IsChecked = true;
        Check(a.BootWake.IsEnabled && a.BootWake.IsChecked != true, "Boot wake needs separate opt-in");
        a.BootWake.IsChecked = true;
        a.AutoWake.IsChecked = false;
        Check(!a.BootWake.IsEnabled && a.BootWake.IsChecked != true, "Disabling automatic wake clears the boot task option");
        a.AutoWake.IsChecked = true;
        PressKey(a.Back, System.Windows.Input.Key.Escape);
        Check(a.Step == ScreenStep.Connect, "Escape closes settings");
        Check(a.WakeNow.IsVisible && a.WakeTarget.Text == "02-11-22-33-44-55", "Wake target is normalized on save");
        form.AutomaticWake();
        Check(a.Notice.Text.Contains("request sent") && a.Step == ScreenStep.Connect, "Automatic wake stays separate from pairing");
        a.Feedback("");
        Press(a.WakeNow);
        Check(a.Notice.Text.Contains("request sent"), "Manual wake uses the saved Ethernet adapter");
        form.LoadPrefs(new("", "", 0, true, Wake: new("missing", "02-11-22-33-44-55", true)));
        Press(a.WakeNow);
        Check(a.Notice.Text.Contains("unavailable"), "Wake does not switch to a different network when the adapter is missing");
        Press(a.Settings);
        a.WakeTarget.Text = "";
        Press(a.Back);
        form.AutomaticWake();
        Check(!a.WakeNow.IsVisible && !a.AutoWake.IsEnabled && a.Notice.Text == "" && !a.SyncSleep.IsEnabled &&
            a.SyncSleep.IsChecked != true, "Clearing the target disables automatic wake and sleep sync");
        var saved = new Dashboard.Prefs("", "", 0, true, Wake: new("test", "02-11-22-33-44-55", true, SyncShutdown: true));
        form.LoadPrefs(System.Text.Json.JsonSerializer.Deserialize<Dashboard.Prefs>(System.Text.Json.JsonSerializer.Serialize(saved))!);
        Check(a.SyncShutdown.IsChecked == true && a.SyncSleep.IsChecked != true, "Shutdown can be paired without sleep");
        form.AutomaticWake();
        Check(a.AutoWake.IsChecked == true && a.Notice.Text.Contains("request sent") && a.Step == ScreenStep.Connect,
            "A saved automatic wake target works after restart without a click");
        form.LoadPrefs(new("", "", 0, true));
        form.AutomaticWake();
        Check(a.AutoWake.IsChecked == false && !a.WakeNow.IsVisible && a.Notice.Text == "", "Older settings leave startup wake off");
        Check(a.Step == ScreenStep.Connect, "Back restores connection controls");
        a.Receive.IsChecked = true;
        b.Join.IsChecked = true;
        b.Receive.IsChecked = true;
        a.Switcher.IsChecked = b.Switcher.IsChecked = true;
        b.Peer.Text = "127.0.0.1";
        Press(b.Primary);
        Check(b.Step == ScreenStep.Connect && b.AddressError.IsVisible && b.AddressError.Text.Contains("IPv4"), "Inline feedback for invalid address");
        b.Peer.Text = "";
        Check(!b.AddressError.IsVisible, "Address feedback clears on edit");
        Press(b.Primary);
        Check(!b.AddressError.IsVisible && b.Placeholder.IsVisible, "Blank host address selects automatic discovery");
        int port = DashboardPort();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task hosting = form.RunTestPeer(true, port, ready);
        await ready.Task.WaitAsync(timeout.Token);
        Task joining = other.RunTestPeer(false, port);
        async Task Until(ScreenStep step)
        {
            while (a.Step != step || b.Step != step)
            {
                if (hosting.IsCompleted || joining.IsCompleted)
                    throw new Exception("Unexpected pairing end. " + a.Notice.Text + " " + b.Notice.Text);
                await Task.Delay(30, timeout.Token);
            }
        }
        await Until(ScreenStep.Verify);
        Check(b.Peer.Text == "" && b.PairAddress.Text == "127.0.0.1", "Discover the host before asking for the pairing codes");
        Check(a.HostCode.Text.Length == 29 && a.HostCode.Text == b.HostCode.Text &&
              a.JoinCode.Text == b.JoinCode.Text && a.JoinCode.Text != a.HostCode.Text, "Both dashboards display matching TLS fingerprints");
        Check(a.Remember.IsChecked != true && b.Remember.IsChecked != true, "Remembering a PC starts off on both sides");
        a.Remember.IsChecked = b.Remember.IsChecked = true;
        a.RestoreAccess.IsChecked = true;
        Press(a.Primary);
        Check(a.Step == ScreenStep.Waiting && b.Step == ScreenStep.Verify, "Peer must independently approve");
        Press(b.Primary);
        await Until(ScreenStep.Receive);
        Check(a.Status.Text == "Connected" && b.Status.Text == "Connected", "Two receive-only dashboards connect");
        Press(b.Primary);
        await Task.WhenAll(hosting, joining).WaitAsync(timeout.Token);
        Check(a.Step == ScreenStep.Connect && b.Step == ScreenStep.Connect && a.HostCode.Text == "" &&
              !a.AllowInput && !b.AllowInput && a.Switcher.IsChecked == false && b.Switcher.IsChecked == false, "Disconnect clears the session and returns both dashboards");
        Check(a.SavedPair.IsVisible && b.SavedPair.IsVisible, "Both dashboards show the remembered connection");
        joining = other.TestReconnect(port, staleAddress: true);
        await Task.Delay(150, timeout.Token);
        hosting = form.TestReconnect(port, staleAddress: true);
        await Until(ScreenStep.Receive);
        Check(a.SavedAddress.Text.EndsWith("127.0.0.1") && b.SavedAddress.Text.EndsWith("127.0.0.1"),
            "Both dashboards replace stale addresses after authenticated discovery");
        Check(a.HostCode.Text == "" && b.JoinCode.Text == "" && !a.AllowInput && !b.AllowInput &&
            a.Switcher.IsChecked == true && b.Switcher.IsChecked == false,
            "Late host reconnects without codes and restores only expressly saved permissions");
        using (var blocked = new UdpClient(new IPEndPoint(IPAddress.Loopback, port)))
        {
            Check(blocked.Client.IsBound, "Release the UDP discovery port during an active session");
            Press(b.Primary);
            await Task.WhenAll(hosting, joining).WaitAsync(timeout.Token);
            hosting = form.TestReconnect(port);
            joining = other.TestReconnect(port);
            await Until(ScreenStep.Receive);
            Check(a.HostCode.Text == "" && b.JoinCode.Text == "", "Direct TLS reconnect works when discovery is unavailable");
        }
        Press(b.Primary);
        await Task.WhenAll(hosting, joining).WaitAsync(timeout.Token);
        hosting = form.TestReconnect(port);
        Press(a.Primary);
        await hosting.WaitAsync(timeout.Token);
        Check(a.Step == ScreenStep.Connect && a.SavedPair.IsVisible, "Cancelling reconnect leaves the saved PC available");
        Press(a.Forget);
        Press(b.Forget);
        Check(!a.SavedPair.IsVisible && !b.SavedPair.IsVisible, "Forget removes automatic pairing");
    }

    static void TestPanel(Dashboard form, string resultPath)
    {
        // Use a detached WPF visual for simulated widths so ElementHost cannot
        // force its actual monitor size back onto the render target.
        var panel = new PanelView();
        Check(panel.FrameRate == 120 && panel.PinCpu.IsChecked != true, "120 fps default with unrestricted affinity");
        panel.FrameRate = 144;
        Check(panel.FrameRate == 144 && Video.Rate(0) == 60, "Frame rate selection and invalid setting fallback");
        panel.SetAddress("192.168.1.24", "Ethernet");
        string prefix = Path.ChangeExtension(resultPath, null)!;
        panel.Theme(true);
        panel.Render(prefix + ".png", 1);
        panel.Join.IsChecked = true;
        Check(panel.Primary.Content.ToString() == "Join session" && panel.Remote.Visibility == System.Windows.Visibility.Visible && panel.Local.Visibility == System.Windows.Visibility.Collapsed, "Join tab and action");
        Check(panel.Switcher.IsChecked == false, "Cross-PC Alt+Tab defaults to off");
        panel.Switcher.IsChecked = true;
        panel.Input.IsChecked = true;
        panel.Receive.IsChecked = true;
        Check(panel.Switcher.IsChecked == false, "Changing sharing direction resets Alt+Tab permission");
        Check(!panel.AllowInput && !panel.Input.IsEnabled, "Receive only clears remote control");
        panel.Theme(false);
        panel.Render(prefix + "-join.png", 1.25);
        form.LoadPrefs(new Dashboard.Prefs("", "Code.exe,other.exe", 1, true, false));
        Check(Windows.Allowed("chrome", form.Blocked()) && !Windows.Allowed("code", form.Blocked()) && form.View.Side == Edge.Left &&
            form.Blocked().Contains("other.exe"), "Previous block list and edge migrated");
        form.View.Blocklist.Text = " Test.App.exe, TEST.APP ; another\nMy Player.exe ";
        Check(form.Blocked().SequenceEqual(new[] { "test.app.exe", "another.exe", "my player.exe" }) &&
            !Windows.Allowed("test.app", form.Blocked()) && Windows.Allowed("test", form.Blocked()), "Blocklist preserves spaces and dotted names");
        form.View.Blocklist.Text = "";
        panel.Receive.IsChecked = false;
        panel.Blocklist.Text = "Discord.exe, steam.exe";
        panel.LeftEdge.IsChecked = true;
        panel.Host.IsChecked = true;
        panel.Present(ScreenStep.Options);
        panel.Render(prefix + "-options.png", 1);
        panel.Render(prefix + "-performance.png", 1, 528, 838);
        panel.WakeLocal.Text = "02-AA-BB-CC-DD-EE";
        panel.WakeNetwork.Text = "Ethernet";
        panel.WakeTarget.Text = "02-11-22-33-44-55";
        panel.AutoWake.IsChecked = true;
        panel.BootWake.IsChecked = true;
        panel.SyncSleep.IsChecked = true;
        panel.SyncShutdown.IsChecked = true;
        panel.SleepHint.Text = "Linked. Power sync stays active after window sharing ends.";
        panel.Scroll.ScrollToEnd();
        panel.Render(prefix + "-wake.png", 1, 528, 794);
        panel.SyncShutdown.IsChecked = false;
        panel.SyncSleep.IsChecked = false;
        panel.Present(ScreenStep.Connect);
        panel.Render(prefix + "-wake-home.png", 1, 440, 424);
        panel.WakeTarget.Text = "";
        panel.Present(ScreenStep.Pairing);
        panel.Render(prefix + "-pending.png", 1);
        panel.Codes("0123456789ABCDEF01234567\nABCDEF0123456789ABCDEF01");
        panel.Switcher.IsChecked = true;
        panel.Input.IsChecked = true;
        panel.Present(ScreenStep.Verify);
        panel.Remember.IsChecked = true;
        panel.RestoreAccess.IsChecked = true;
        panel.Render(prefix + "-remember.png", 1, 528, 672);
        panel.Remember.IsChecked = panel.Switcher.IsChecked = panel.Input.IsChecked = false;
        panel.Present(ScreenStep.Verify);
        Check(panel.HostCode.Text == "0123 4567 89AB CDEF 0123 4567" && panel.JoinCode.Text == "ABCD EF01 2345 6789 ABCD EF01", "Full comparison codes grouped, no truncation");
        panel.Theme(true);
        panel.Render(prefix + "-verify.png", 1.5, 438, 480);
        Check(panel.HostCode.ActualWidth >= 300 && panel.JoinCode.ActualWidth >= 300 &&
              panel.Primary.TranslatePoint(new(0, 0), panel).Y + panel.Primary.ActualHeight <= 480 &&
              panel.Secondary.TranslatePoint(new(0, 0), panel).X > 0 && Math.Abs(panel.ActualWidth - 438) < 1,
              "Verification codes and controls fit the compact layout");
        panel.RemoteIp = "192.168.1.25";
        panel.Present(ScreenStep.Choose);
        PageLink? sent = null;
        panel.SendPage = p => { sent = p; return true; };
        panel.SendAddress("file:///private");
        Check(sent == null, "Link drop ignores local file addresses");
        panel.SendAddress("https://example.com/path");
        Check(sent?.Host == "example.com", "Link drop sends one web address");
        panel.ReceivePage(sent);
        Check(panel.PageTitle.Text == sent?.Address, "Received link is available for browser drag");
        panel.DisplayPages(false);
        Check(panel.PageTitle.Text == "" && panel.PageInbox.Visibility == System.Windows.Visibility.Collapsed,
            "Ending the session clears the received address");
        panel.DisplayPages(true);
        panel.PageNote.Text = "Drop a web address here to send it.";
        panel.UpdateChoices([]);
        Check(!panel.Primary.IsEnabled && panel.Empty.Visibility == System.Windows.Visibility.Visible, "No eligible windows state");
        Check(panel.Empty.Text.Contains("Blocked apps"), "Empty picker points to blocklist");
        var chrome = new WindowRow(new(1, 1, "chrome"), "Design reference – Google Chrome");
        var code = new WindowRow(new(2, 2, "code"), "README.md – Window Relay – Visual Studio Code");
        var other = new WindowRow(new(3, 3, "charmap"), "Character Map");
        Check(other.App == "charmap.exe", "Picker identifies other apps by executable name");
        panel.UpdateChoices([chrome, code]);
        Check(!panel.Primary.IsEnabled && panel.Choices.SelectedIndex == -1, "Sharing requires an explicit selection");
        panel.Choices.SelectedIndex = 0;
        panel.UpdateChoices([code, chrome]);
        Check(panel.Primary.IsEnabled && panel.Choices.SelectedIndex == 1, "Refresh keeps the selected window after reordering");
        panel.UpdateChoices([code]);
        Check(!panel.Primary.IsEnabled && panel.Choices.SelectedIndex == -1, "Refresh does not substitute another window");
        panel.UpdateChoices([chrome, code]);
        panel.Choices.SelectedIndex = 0;
        panel.UpdateChoices([chrome, code, other]);
        panel.Render(prefix + "-choose.png", 1);
        panel.Present(ScreenStep.Share, "Google Chrome");
        panel.Render(prefix + "-sharing.png", 1);
        Check(panel.Primary.Content.ToString() == "Return window" && panel.Connected.Visibility == System.Windows.Visibility.Collapsed, "Return action replaces sharing controls");
        panel.Render(prefix + "-large.png", 2);
        Check(System.Windows.Controls.Grid.GetColumn(panel.TherePC) == 0 && panel.Direction.Text == "\uE72B" &&
              panel.ThereWindow.Visibility == System.Windows.Visibility.Visible, "Diagram sends to the configured left edge");
        panel.Present(ScreenStep.View, "Google Chrome");
        Check(panel.Direction.Text == "\uE72A" && panel.HereWindow.Visibility == System.Windows.Visibility.Visible,
            "Diagram reverses for a received window");
        panel.RightEdge.IsChecked = true;
        panel.Present(ScreenStep.Share, "Google Chrome", true);
        Check(System.Windows.Controls.Grid.GetColumn(panel.TherePC) == 2 && panel.Direction.Text == "\uE72A" &&
              panel.ThereWindow.Visibility == System.Windows.Visibility.Collapsed, "Right-edge diagram waits for first frame");
        Check(!Dashboard.TryAddress("127.0.0.1", out _) && !Dashboard.TryAddress("192.168.1", out _) &&
            Dashboard.TryAddress("192.168.1.24", out _), "Host address validation");
    }
    static async Task Tests()
    {
        TestStill();
        using (var process = System.Diagnostics.Process.GetCurrentProcess())
        {
            var mask = process.ProcessorAffinity;
            var priority = process.PriorityClass;
            using (var scheduling = new ReceiverScheduling(true))
            {
                process.Refresh();
                Check(System.Numerics.BitOperations.PopCount((ulong)(nuint)process.ProcessorAffinity) == 1,
                    "Pinned session runs on one allowed logical processor");
            }
            process.Refresh();
            Check(process.ProcessorAffinity == mask && process.PriorityClass == priority, "Session restores affinity and priority");
        }
        try { Video.ReadSize([1, 255, 255, 1, 0, 0, 0, 0, 1, 5]); throw new Exception("Accepted invalid dimensions"); }
        catch (InvalidDataException) { Check(true, "Rejected invalid hardware video dimensions"); }
        Check(Video.ReadSize([1, 112, 13, 160, 5, 0, 0, 0, 1, 5]) == new Size(3440, 1440) &&
            Video.Supported(new(3840, 2160)) && !Video.Supported(new(3842, 2160)) && !Video.Supported(new(3840, 2162)),
            "Hardware video accepts ultrawide and UHD but bounds both dimensions");
        Check(Video.StreamSize(3440, 1440) == new Size(3440, 1440) &&
            Video.StreamSize(5120, 1440) == new Size(3840, 1080) &&
            Video.StreamSize(2560, 2880) == new Size(1920, 2160), "Only oversized frames scale down, preserving aspect ratio");
        static byte[] JpegHeader(int w, int h) =>
            [255, 216, 255, 192, 0, 8, 8, (byte)(h >> 8), (byte)h, (byte)(w >> 8), (byte)w, 0];
        Check(Viewer.ValidFrame(JpegHeader(3440, 1440)) && Viewer.ValidFrame(JpegHeader(3840, 2160)) &&
            !Viewer.ValidFrame(JpegHeader(3841, 2160)) && !Viewer.ValidFrame(JpegHeader(3440, 2161)),
            "JPEG headers enforce the same resolution limits before decode");
        Check(Windows.Allowed("chrome", []) && Windows.Allowed("code", []), "Chrome and VS Code allowed");
        Check(!Windows.Allowed("chrome", ["CHROME.Exe"]) && !Windows.Allowed("code", ["code"]), "Block list takes precedence");
        Check(!Windows.Allowed("valorant", []) && !Windows.Allowed("cs2", []) && !Windows.Allowed("r5apex", []) &&
            !Windows.Allowed("VALORANT-Win64-Shipping", []) && !Windows.Allowed("r5apex_dx12", []), "Competitive games excluded");
        Check(Windows.Allowed("charmap", []) && Windows.Allowed("my.app", []) && !Windows.Allowed("charmap", ["CHARMAP.EXE"]), "Other apps follow the executable blocklist");
        var r = new Rectangle(-1920, -100, 1920, 1080);
        Check(Windows.Covers(r, r) && Windows.Covers(Rectangle.Inflate(r, 8, 8), r) &&
            !Windows.Covers(new Rectangle(-1900, 0, 800, 800), r), "Fullscreen and overscan on secondary display");
        var area = new Rectangle(-1920, 30, 1920, 1020);
        Check(Viewer.FitInside(new(1820, 990), new(1920, 1040)) == new Size(1820, 990) &&
            Viewer.FitInside(new(1920, 1200), new(1440, 900)) == new Size(1440, 900) &&
            Viewer.FitInside(new(1920, 1080), new(1600, 840)) == new Size(1493, 840),
            "Preserve frame pixels when possible and fit smaller displays without cropping");
        Check(Enumerable.Range(0, 1919).All(i => Viewer.Coordinate(i + 7, 7, 1919) * 1919 / 65536 == i),
            "Pointer positions round-trip exactly across the entire tab strip");
        Check(Viewer.HitTest(new(80, 16), area.Size, 4, false) == 1 &&
            Viewer.HitTest(new(80, 16), area.Size, 4, true) == 2 &&
            Viewer.HitTest(new(1, 1), area.Size, 4, false) == 13 &&
            Viewer.HitTest(new(1919, 1019), area.Size, 4, false) == 17,
            "Tab clicks, Alt+drag and corner resizing have distinct hit targets");
        Check(Viewer.Landing(area, new Size(800, 600), Edge.Left, 0) == area.Location &&
            Viewer.Landing(area, new Size(800, 600), Edge.Right, 255) == new Point(-800, 450),
            "Edge placement accounts for negative coordinates and the taskbar");
        Check(Windows.AtEdge(Edge.Left, r, new Point(-1911, 100)) && !Windows.AtEdge(Edge.Right, r, new Point(-1911, 100))
            && !Windows.AtEdge(Edge.Left, r, new Point(-1911, -90)), "Edge bands exclude corners");
        Check(!Link.Local(IPAddress.Parse("1.1.1.1")) && Link.Local(IPAddress.Parse("192.168.0.2")), "Private IPv4 scope");
        Check(!ActionData.Navigation((int)Keys.LWin) && !ActionData.Navigation((int)Keys.F4), "Limited keys");
        Check(!Viewer.ValidFrame([255, 216, 255, 192, 0, 8, 8, 0, 10, 255, 255, 0]) &&
            !Viewer.ValidFrame([255, 216, 255, 192, 0, 8]), "Oversized and incomplete frame headers rejected");
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        int port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(18));
        string? a = null, b = null;
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sleep = new PowerPeer("02-01-02-03-04-05", "02-06-07-08-09-10");
        var t = Link.Pair(true, IPAddress.Loopback, s => { a = s; return Task.FromResult(true); }, timeout.Token, ready, port, sleep);
        await ready.Task.WaitAsync(timeout.Token);
        var u = Link.Pair(false, IPAddress.Loopback, s => { b = s; return Task.FromResult(true); }, timeout.Token, null, port,
            new PowerPeer(sleep.Target, sleep.Local));
        await Task.WhenAll(t, u);
        using var left = t.Result;
        using var right = u.Result;
        Check(left.PowerKey is { Length: 32 } && left.PowerKey.SequenceEqual(right.PowerKey!),
            "Reciprocal sleep peers exchange the same key after both pairing approvals");
        Check(a != null && a == b && a.Split('\n')[0] != a.Split('\n')[1], "Mutual TLS with identical pairing display");
        Guid id = Guid.NewGuid();
        var offer = new Offer("sample.app 日本", true);
        await left.Send(Kind.Start, id, offer.Pack());
        var request = await right.Read();
        Check(request.Type == Kind.Start && Offer.Read(request.Data) == offer, "Window offer preserves Unicode and dotted app names");
        var layout = new WindowLayout(new(2500, 1500), 120);
        await left.Send(Kind.Layout, id, layout.Pack());
        var sizing = await right.Read();
        Check(sizing.Type == Kind.Layout && sizing.Id == id && WindowLayout.Read(sizing.Data) == layout,
            "Source size before video downscaling and DPI travel together over TLS");
        Check(layout.At(96) == new Size(2000, 1200) && layout.At(144) == new Size(3000, 1800) &&
            layout.At(120) == layout.Pixels && layout.ToSource(new(1200, 900), 144) == new Size(1000, 750),
            "100%, 125% and 150% display sizes and reverse resize mapping");
        Check(new WindowLayout(new(941, 501), 96).At(144) == new Size(1412, 752) &&
            Viewer.FitInside(layout.At(192), new(1920, 1080)) == new Size(1800, 1080),
            "Fractional sizes round once and 200% windows fit smaller screens");
        foreach (var bad in new byte[][] { [1], [1, 0, 2, 0, 0, 0], [1, 0, 2, 0, 255, 255], [0, 32, 0, 32, 96, 0] })
        {
            try { WindowLayout.Read(bad); throw new Exception("Invalid window layout accepted"); }
            catch (InvalidDataException) { }
        }
        Check(true, "Truncated, oversized and invalid DPI data rejected");
        foreach (var bad in new byte[][] { [1], [2, 97], [1, 0xff], [1, 47, 97], [0, 0] })
        {
            try { Offer.Read(bad); throw new Exception("Invalid window offer accepted"); }
            catch (InvalidDataException) { }
        }
        Check(!Offer.Valid("folder\\app") && !Offer.Valid(new string('a', 256)), "Invalid app paths and oversized offers rejected");
        var page = PageLink.Parse("https://example.org/docs?q=test#section")!;
        await left.Send(Kind.Page, Guid.Empty, page.Pack());
        var address = await right.Read();
        Check(address.Type == Kind.Page && PageLink.Read(address.Data) == page, "Page URL preserves query and fragment over TLS");
        Check(new[] { "file:///C:/example", "javascript:alert(1)", "data:text/plain,hi", "chrome://settings",
            "https://name:password@example.org/", "https://example.org/\nhttps://example.com", "just text",
            "https://example.org/" + new string('a', PageLink.Limit) }.All(t => PageLink.Parse(t) == null),
            "Page transfer rejects credentials, private browser schemes, non-web text and oversized data");
        var catalog = new WindowCatalog();
        var one = new WindowKey(1, 22, "discord");
        Check(Windows.AppName(one.App) == "Discord" && !Windows.Allowed(one.App, ["Discord.exe"]),
            "Discord switcher label keeps the executable blocklist");
        var two = new WindowKey(2, 22, "discord");
        Check(catalog.Refresh([one, two], true).Length == 0, "No Alt+Tab disclosure by default");
        catalog.Toggle(one);
        var entry = catalog.Refresh([one, two], true).Single();
        Check(catalog.Resolve(entry.Token) == one && !catalog.Contains(two), "Only the approved window is selectable");
        var packed = WindowEntry.Encode([entry]);
        await left.Send(Kind.Catalog, Guid.Empty, packed);
        var list = await right.Read();
        Check(list.Type == Kind.Catalog && WindowEntry.Decode(list.Data).Single() == entry, "Alt+Tab entry over TLS");
        foreach (var bad in new byte[][] { [], [25], packed[..^1], [.. packed, 1], WindowEntry.Encode([entry, entry]) })
        {
            try { WindowEntry.Decode(bad); throw new Exception("Invalid Alt+Tab entry accepted"); }
            catch (InvalidDataException) { }
        }
        catalog.Refresh([two], false);
        Check(catalog.Resolve(entry.Token) == null, "Closed windows revoke old selection tokens");
        catalog.SetAll(true);
        var both = catalog.Refresh([one, two], false);
        Check(both.Length == 2 && both[0].Token != both[1].Token && !both[0].Offer.Control,
            "Multiple windows of the same app have separate view-only entries");
        Check(Viewer.MoveDue(System.Diagnostics.Stopwatch.Frequency / 120) &&
            !Viewer.MoveDue(System.Diagnostics.Stopwatch.Frequency / 240), "120 Hz pointer pacing threshold");
        Check(BrowserKeys.Map(Keys.Control | Keys.L) == BrowserAction.Address &&
            BrowserKeys.Map(Keys.Control | Keys.D9) == BrowserAction.LastTab &&
            BrowserKeys.Map(Keys.Control | Keys.Shift | Keys.Tab) == BrowserAction.Previous,
            "Address and tab shortcuts map to browser actions");
        Check(BrowserKeys.Map(Keys.Alt | Keys.Tab) == BrowserAction.None &&
            BrowserKeys.Map(Keys.Alt | Keys.F4) == BrowserAction.None &&
            BrowserKeys.MenuCommand((BrowserAction)34014) == 0 && !BrowserKeys.Supports("code"),
            "System shortcuts stay local and raw commands are rejected");
        var input = new ActionData(ActionCode.LeftDown, 12542, 5791);
        await right.Send(Kind.Input, id, input.Pack());
        var p = await left.Read();
        Check(p.Id == id && p.Type == Kind.Input && input == ActionData.Read(p.Data), "Return input packet");
        using var sample = new SampleWindow();
        sample.Show();
        await Task.Delay(180);
        Check(Windows.Bounds(sample.Handle).Width > 100, "Synthetic test window created");
        Check(Windows.Identify(sample.Handle, []) == null, "Relay cannot share itself");
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 26100))
        {
            using var popup = new Form
            {
                ShowInTaskbar = false,
                StartPosition = FormStartPosition.Manual,
                FormBorderStyle = FormBorderStyle.FixedToolWindow,
                BackColor = Color.Red,
                Bounds = new Rectangle(sample.Left + 25, sample.Top + 10, sample.Width - 50, sample.Height - 20)
            };
            popup.Show(sample);
            await Task.Delay(180);
            var secondary = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var withMenus = new Capture(sample.Handle, () => true, bytes =>
            {
                using var stream = new MemoryStream(bytes);
                using var shot = new Bitmap(stream);
                var pixel = shot.GetPixel(shot.Width / 2, shot.Height / 2);
                if (pixel.R > 180 && pixel.G < 80) secondary.TrySetResult();
                return Task.CompletedTask;
            }, s => secondary.TrySetException(new Exception(s)), popups: true);
            Check(withMenus.IncludesPopups, "Optional popup capture enabled");
            await secondary.Task.WaitAsync(TimeSpan.FromSeconds(4));
            Check(true, "An owned popup is included in the shared image");
        }
        var first = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        using (var capture = new Capture(sample.Handle, () => true, bytes => { first.TrySetResult(bytes); return Task.CompletedTask; },
            msg => first.TrySetException(new Exception(msg))))
        {
            sample.Invalidate();
            var bytes = await first.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await left.Send(Kind.Frame, id, bytes);
            var msg = await right.Read();
            Check(msg.Type == Kind.Frame && msg.Id == id && bytes.SequenceEqual(msg.Data), "One-window GPU capture and TLS frame");
            using var img = new Bitmap(new MemoryStream(msg.Data));
            var color = img.GetPixel(img.Width / 2, img.Height / 2);
            Check(color.G > 120 && color.B > 110 && color.R < 90, "Captured test pixels");
            using var viewer = new Viewer("Test", false, _ => throw new Exception());
            viewer.Display(msg.Data);
            Check(viewer.ClientSize.Width > 100, "Viewer decode");
            viewer.Show();
            Check(viewer.ClientSize == img.Size && viewer.Size == img.Size,
                $"Single visible frame for JPEG ({img.Size}, client {viewer.ClientSize}, outer {viewer.Size})");
            viewer.ToggleCaption();
            Check(viewer.ClientSize == img.Size && viewer.Height > img.Height, "Local controls keep the shared image size");
            viewer.ToggleCaption();
            Check(viewer.Size == img.Size && viewer.ClientSize == img.Size, "Hiding controls restores the single frame");
            viewer.WindowState = FormWindowState.Maximized;
            Check(viewer.RectangleToScreen(viewer.ClientRectangle) == Screen.FromControl(viewer).WorkingArea,
                "Maximized frame respects the taskbar");
            using var scaled = new Viewer("Mixed DPI", false, _ => throw new Exception());
            var source = new WindowLayout(new(600, 300), 144);
            scaled.SetLayout(source);
            scaled.Display(msg.Data);
            scaled.Show();
            var wanted = Viewer.FitInside(source.At(WindowLayout.DpiOf(scaled.Handle)), Screen.FromControl(scaled).WorkingArea.Size);
            Check(scaled.ClientSize == wanted, $"Viewer uses the source layout and local DPI ({wanted})");
            int initialDpi = WindowLayout.DpiOf(scaled.Handle);
            foreach (var display in Screen.AllScreens)
            {
                var areaOnDisplay = display.WorkingArea;
                if (areaOnDisplay.Width < 850 || areaOnDisplay.Height < 520) continue;
                scaled.Location = new Point(areaOnDisplay.Left + 10, areaOnDisplay.Top + 10);
                int currentDpi = WindowLayout.DpiOf(scaled.Handle);
                var logical = source.At(currentDpi);
                if (currentDpi == initialDpi) continue;
                Check(Math.Abs(scaled.Width - logical.Width) <= 1 && Math.Abs(scaled.Height - logical.Height) <= 1,
                    $"Moving across monitors keeps the logical size ({initialDpi} -> {currentDpi} DPI, expected {logical}, got {scaled.Size})");
                break;
            }
        }
        if (Video.Installed) await TestVideo(sample);
        sample.Close();
        await TestUltrawide(left, right, id);
        await left.Send(Kind.End, id);
        Check((await right.Read()).Type == Kind.End, "Return window packet");
        left.Dispose();
        try { await right.Read(); throw new Exception("Unexpected data"); }
        catch (IOException) { Check(true, "Disconnect detection"); }
        await TestInterruptedStill();
    }

    static async Task TestInterruptedStill()
    {
        using var sample = new SampleWindow { ClientSize = new Size(640, 360) };
        sample.Show();
        int blocks = 0;
        var full = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var motion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Capture? active = null;
        using var capture = new Capture(sample.Handle, () => true, _ =>
        {
            active?.Acknowledge();
            if (Volatile.Read(ref blocks) >= 2) motion.TrySetResult();
            return Task.CompletedTask;
        }, error => full.TrySetException(new Exception(error)), 120, flowControl: true, detail: _ =>
        {
            // Simulate a busy receiver. Withhold all detail acknowledgements.
            if (Interlocked.Increment(ref blocks) == 2) full.TrySetResult();
            return Task.CompletedTask;
        });
        active = capture;
        await full.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(80);
        Check(Volatile.Read(ref blocks) == 2, "Only two lossless blocks can queue behind a slow peer");
        sample.BackColor = Color.Navy;
        sample.Refresh();
        await motion.Task.WaitAsync(TimeSpan.FromMilliseconds(600));
        Check(Volatile.Read(ref blocks) == 2, "New motion preempts a stalled lossless transfer without waiting for acknowledgements");
    }
    static void TestStill()
    {
        var size = new Size(3440, 1440);
        var rgb = new byte[size.Width * size.Height * 4];
        new Random(37).NextBytes(rgb.AsSpan(0, 200000));
        rgb[^1] = 255;
        var still = new StillFrame(size);
        byte[]? complete = null;
        int total = 0;
        foreach (var packet in StillFrame.Packets(rgb))
        {
            if (complete != null || packet.Length > StillFrame.MaxPacket) throw new Exception("Partial frame exposed.");
            total += packet.Length;
            complete = still.Append(packet);
        }
        Check(total < rgb.Length && complete != null && rgb.AsSpan().SequenceEqual(complete),
            "Ultrawide BGRA round trip with compressed, raw and partial final blocks");
        foreach (var invalid in new byte[][] { [0], [1, 0, 0, 0, 1], [0, 0, 0, 0, 0], new byte[StillFrame.MaxPacket + 1] })
        {
            try { new StillFrame(new Size(64, 64)).Append(invalid); throw new Exception("Accepted invalid detail block."); }
            catch (InvalidDataException) { }
        }
        Check(true, "Lossless updates reject invalid offsets, truncated data and excessive sizes");
    }

    static async Task TestVideo(SampleWindow sample)
    {
        using var viewer = new Viewer("Video test", false, _ => { });
        var shown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var capture = new Capture(sample.Handle, () => true, data =>
        {
            sample.BeginInvoke(() =>
            {
                if (shown.Task.IsCompleted) return;
                try
                {
                    if (!viewer.Display(data)) return;
                    viewer.Show();
                    shown.TrySetResult();
                }
                catch (Exception e) { shown.TrySetException(e); }
            });
            return Task.CompletedTask;
        }, error => shown.TrySetException(new Exception(error)), 120);
        for (int i = 0; !shown.Task.IsCompleted && i < 40; i++) { sample.Invalidate(); await Task.Delay(50); }
        await shown.Task.WaitAsync(TimeSpan.FromSeconds(2));
        if (!viewer.Hardware) { report.Add("INFO  Hardware video unavailable. Used JPEG."); return; }
        var pixels = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var readback = new Capture(viewer.Handle, () => true, data =>
        {
            using var image = new Bitmap(new MemoryStream(data));
            var c = image.GetPixel(image.Width / 2, image.Height / 2);
            if (c.G > 115 && c.B > 100 && c.R < 100) pixels.TrySetResult(true);
            return Task.CompletedTask;
        }, error => pixels.TrySetException(new Exception(error)));
        Check(await pixels.Task.WaitAsync(TimeSpan.FromSeconds(4)), "Direct3D viewer renders the expected test pixels");
    }

    static async Task TestUltrawide(Link sender, Link receiver, Guid id)
    {
        var size = new Size(3440, 1440);
        var location = Screen.AllScreens.MaxBy(s => s.WorkingArea.Width)!.WorkingArea.Location + new Size(0, 10);
        using var large = new SampleWindow { FormBorderStyle = FormBorderStyle.None, Location = location };
        large.Paint += (_, e) =>
        {
            for (int i = 0; i < 16; i++)
                e.Graphics.FillRectangle(i % 2 == 0 ? Brushes.Red : Brushes.Blue, 900 + i, 500, 1, 24);
            foreach (int x in new[] { 32, 1700, 3376 })
                for (int i = 0; i < 32; i++)
                    e.Graphics.FillRectangle(i % 2 == 0 ? Brushes.White : Brushes.Black, x + i, 700, 1, 40);
        };
        large.Show();
        Windows.SetWindowPos(large.Handle, 1, location.X, location.Y, size.Width, size.Height, 0x10);
        large.Refresh();
        await Task.Delay(180);
        var captured = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var snapshot = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        StillFrame? assembled = null;
        using var wide = new Capture(large.Handle, () => true, data =>
        {
            assembled = null;
            captured.TrySetResult(data);
            return Task.CompletedTask;
        }, error => captured.TrySetException(new Exception(error)), 120, detail: part =>
        {
            if ((assembled ??= new StillFrame(size)).Append(part) is { } pixels) snapshot.TrySetResult(pixels);
            return Task.CompletedTask;
        });
        var packet = await captured.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var received = receiver.Read();
        await sender.Send(Kind.Frame, id, packet);
        var frame = await received;
        bool hardware = frame.Data[0] == 1;
        if (!hardware && Video.Installed) report.Add("INFO  Ultrawide fallback: " + wide.FallbackReason);
        using var output = new Viewer("Ultrawide", false, _ => { })
        { StartPosition = FormStartPosition.Manual, Location = location };
        Check(frame.Id == id && frame.Type == Kind.Frame && output.Display(frame.Data) &&
            (hardware ? Video.ReadSize(frame.Data) == size : JpegSize(frame.Data) == size),
            $"3440 x 1440 {(hardware ? "hardware" : "JPEG")} encode, TLS transfer and decode");
        output.Show();
        Windows.SetWindowPos(output.Handle, 1, 0, 0, 0, 0, 0x13);
        output.Update();
        if (output.ClientSize != size)
        {
            report.Add("SKIP  Native stripe readback needs a 3440 x 1440 work area. Viewer " + output.ClientSize);
            return;
        }
        var sharp = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var readback = new Capture(output.Handle, () => true, data =>
        {
            using var stream = new MemoryStream(data);
            using var image = new Bitmap(stream);
            if (image.Size == size && new[] { 32, 1700, 3376 }.All(x =>
                Enumerable.Range(0, 16).All(i => image.GetPixel(x + 2 * i, 720).G - image.GetPixel(x + 2 * i + 1, 720).G > 100)))
                sharp.TrySetResult();
            return Task.CompletedTask;
        }, error => sharp.TrySetException(new Exception(error)));
        await sharp.Task.WaitAsync(TimeSpan.FromSeconds(4));
        Check(true, "One-pixel stripes survive at the left, middle and right of the 3440 x 1440 viewer");
        readback.Dispose();
        var exact = await snapshot.Task.WaitAsync(TimeSpan.FromSeconds(5));
        output.SetLayout(new WindowLayout(size, WindowLayout.DpiOf(output.Handle)));
        Check(output.PresentStill(size, exact) && output.ShowingStill && output.Hardware == hardware,
            "Lossless presentation keeps the active decoder");
        output.Update();
        var verified = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        StillFrame? actual = null;
        using var verify = new Capture(output.Handle, () => true, data =>
        {
            actual = null;
            return Task.CompletedTask;
        }, error => verified.TrySetException(new Exception(error)), detail: part =>
        {
            if ((actual ??= new StillFrame(size)).Append(part) is { } result)
            {
                for (int x = 900; x < 916; x++)
                {
                    int offset = (510 * size.Width + x) * 4;
                    if (!result.AsSpan(offset, 3).SequenceEqual(exact.AsSpan(offset, 3)) ||
                        result[offset + (x % 2 == 0 ? 2 : 0)] != 255)
                        throw new Exception("Changed RGB detail at " + x + ": " + Convert.ToHexString(result.AsSpan(offset, 3)));
                }
                verified.TrySetResult();
            }
            return Task.CompletedTask;
        });
        await verified.Task.WaitAsync(TimeSpan.FromSeconds(6));
        Check(true, "Lossless one-pixel red and blue lines read back exactly at 3440 x 1440");

        static Size JpegSize(byte[] data)
        {
            using var stream = new MemoryStream(data);
            using var image = Image.FromStream(stream);
            return image.Size;
        }
    }
    sealed class SampleWindow : Form
    {
        protected override bool ShowWithoutActivation => true;
        public SampleWindow()
        {
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false; Text = "Window Relay capture test";
            Bounds = new Rectangle(10, 10, 350, 170);
            BackColor = Color.FromArgb(35, 175, 160);
        }
    }
}
