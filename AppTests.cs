using System.Net;
using System.Net.Sockets;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace WindowRelay;

// Optional desktop integration test. Only newly started, isolated fixture
// processes can be targeted. No real browser profile or workspace is opened.
internal static class AppTests
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern nint SendMessage(nint hwnd, uint message, nint wParam, nint lParam);
    [DllImport("user32.dll")] static extern bool ShowWindowAsync(nint hwnd, int action);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern int GetClassName(nint w, StringBuilder name, int size);
    public static async Task Run(List<string> log, string baseDir)
    {
        TestLocalInput(log);
        foreach (string exe in new[] { @"Google\Chrome\Application\chrome.exe", @"Microsoft VS Code\Code.exe" })
        {
            string file = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), exe);
            if (!File.Exists(file)) throw new FileNotFoundException(file);
            bool browser = exe.EndsWith("chrome.exe");
            string dir = Path.Combine(baseDir, "fixture-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            string test = Path.Combine(dir, browser ? "WindowRelay.html" : "WindowRelay.txt");
            File.WriteAllText(test, browser ? """
                <!doctype html><title>Window Relay test</title>
                <style>textarea{position:fixed;inset:0;background:#1681bb;color:white;font:24px system-ui}</style>
                <textarea autofocus placeholder="Window Relay · local test"></textarea>
                <script>
                const t=document.querySelector("textarea");
                t.onmousedown=()=>t.style.background="#15ae30";
                t.oninput=()=>t.style.background="#cd3b61";
                </script>
                """ : "Window Relay test file. No project loaded.");
            var info = new ProcessStartInfo(file) { UseShellExecute = false };
            info.Environment.Remove("ELECTRON_RUN_AS_NODE");
            info.ArgumentList.Add("--user-data-dir=" + Path.Combine(dir, "profile"));
            foreach (var arg in browser ? new[]{"--no-first-run","--no-default-browser-check","--disable-background-networking",
                "--window-size=640,480","--window-position=90,110","--app="+new Uri(test).AbsoluteUri}
                : new[] { "--extensions-dir=" + Path.Combine(dir, "extensions"), "--disable-extensions", "--new-window", test }) info.ArgumentList.Add(arg);
            using var p = Process.Start(info)!;
            try
            {
                nint w = 0;
                for (int i = 0; i < 100; i++)
                {
                    await Task.Delay(150);
                    p.Refresh(); if (p.HasExited) break;
                    w = p.MainWindowHandle;
                    if (w != 0 && Windows.IsWindowVisible(w)) break;
                }
                await Task.Delay(1000);
                if (w == 0 || p.HasExited || Windows.GetWindowThreadProcessId(w, out var pid) == 0 || pid != p.Id)
                    throw new Exception("No isolated window for " + exe);
                var name = new StringBuilder(128); GetClassName(w, name, 128);
                if (Windows.IsZoomed(w)) { ShowWindowAsync(w, 9); await Task.Delay(450); }
                var key = Windows.Identify(w, []) ?? throw new Exception("Excluded " + exe + " / " + name + " / " + Windows.Frame(w));
                log.Add("PASS  " + key.App + " restored and recognized, " + name);
                if (Windows.Identify(w, [key.App + ".exe"]) != null) throw new Exception("Blocked EXE");
                var original = Windows.Bounds(w);
                var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var clicked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var typed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using (var stream = new Capture(w, () => Windows.Eligible(key), jpg =>
                {
                    using var frame = new Bitmap(new MemoryStream(jpg));
                    Color c = frame.GetPixel(frame.Width / 2, frame.Height / 2);
                    if (!browser || c.B > 130 && c.R < 80) first.TrySetResult();
                    if (c.G > 130 && c.B < 90 && c.R < 80) clicked.TrySetResult();
                    if (c.R > 140 && c.B < 140 && c.G < 100) typed.TrySetResult();
                    return Task.CompletedTask;
                }, s => first.TrySetException(new Exception(s))))
                {
                    await first.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    log.Add("PASS  " + key.App + " first frame");
                    Windows.Move(w, new Point(SystemInformation.VirtualScreen.Right - 2, original.Top));
                    await Task.Delay(450);
                    log.Add("INFO  " + key.App + " parked at " + Windows.Bounds(w));
                    if (browser)
                    {
                        new ActionData(ActionCode.LeftDown, 32768, 32768).Deliver(key);
                        new ActionData(ActionCode.LeftUp, 32768, 32768).Deliver(key);
                        await Task.WhenAny(clicked.Task, Task.Delay(1300));
                        new ActionData(ActionCode.Text, Value: 'a').Deliver(key);
                        await Task.WhenAny(typed.Task, Task.Delay(1300));
                        log.Add((clicked.Task.IsCompletedSuccessfully ? "PASS" : "FAIL") + "  Chrome parked click update");
                        log.Add((typed.Task.IsCompletedSuccessfully ? "PASS" : "FAIL") + "  Chrome parked text update");
                    }
                }
                Windows.Move(w, original.Location);
                await Task.Delay(300);
                if (Windows.Bounds(w).Location != original.Location) throw new Exception("Restoration failed.");
                await ExerciseRelay(key, original, log);
                ShowWindowAsync(w, 3); await Task.Delay(450);
                bool coversScreen = Screen.AllScreens.Any(s => Windows.Covers(Windows.Frame(w), s.Bounds));
                if (Windows.Eligible(key) == coversScreen) throw new Exception("Fullscreen bounds check failed after maximize.");
                log.Add("PASS  " + key.App + " distinguishes maximized work area from fullscreen");
            }
            finally { if (!p.HasExited) p.CloseMainWindow(); }
        }
        await TestCharacterMap(log);
        await TestHelium(log, baseDir);
        if (log.Any(x => x.StartsWith("FAIL"))) throw new Exception("Fixture tests failed.");
    }

    static void TestLocalInput(List<string> log)
    {
        var sent = new List<ActionData>();
        using var viewer = new Viewer("Input test", true, sent.Add, browser: true);
        using var local = new Form { ShowInTaskbar = false, Text = "Local input test" };
        using var image = new Bitmap(480, 300);
        using var stream = new MemoryStream();
        image.Save(stream, System.Drawing.Imaging.ImageFormat.Jpeg);
        viewer.Display(stream.ToArray());
        viewer.Show();
        viewer.Activate();
        viewer.Focus();
        viewer.Update();
        void Deliver()
        {
            SendMessage(viewer.Handle, 0x102, 'x', 1);
            SendMessage(viewer.Handle, 0x100, (int)Keys.Enter, 1);
            SendMessage(viewer.Handle, 0x201, 1, (100 << 16) | 100);
            SendMessage(viewer.Handle, 0x202, 0, (100 << 16) | 100);
            viewer.Shortcut(Keys.Control | Keys.T);
        }
        Deliver();
        if (!new[] { ActionCode.Text, ActionCode.Key, ActionCode.LeftDown, ActionCode.LeftUp, ActionCode.Browser }
            .All(code => sent.Any(input => input.Code == code))) throw new Exception("Focused viewer dropped input.");
        local.Show();
        local.Activate();
        local.Focus();
        sent.Clear();
        Deliver();
        if (sent.Count != 0) throw new Exception("Background viewer forwarded input.");
        log.Add("PASS  Only the focused viewer forwards local keys, clicks and browser shortcuts");
    }

    // Read back the two isolated fixture windows, never the surrounding desktop.
    static async Task<Bitmap> ReadFrame(nint hwnd)
    {
        var first = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var capture = new Capture(hwnd, () => true, data =>
        {
            first.TrySetResult(data);
            return Task.CompletedTask;
        }, error => first.TrySetException(new Exception(error)));
        using var stream = new MemoryStream(await first.Task.WaitAsync(TimeSpan.FromSeconds(4)));
        using var frame = new Bitmap(stream);
        return new Bitmap(frame);
    }

    static void CheckTabStrip(Bitmap before, Bitmap after, Bitmap remote, List<string> log)
    {
        if (before.Size != after.Size)
            throw new Exception($"Shared window size changed: {before.Size} -> {after.Size}, receiver {remote.Size}");
        using var original = new Bitmap(before, remote.Size);
        using var updated = new Bitmap(after, remote.Size);
        int changed = 0, matched = 0;
        // Compare the pixels that actually changed in the source tab row.
        // Allow one pixel for even video dimensions and some compression noise.
        for (int y = 5; y < 36; y++)
        {
            for (int x = 10; x < remote.Width - 10; x++)
            {
                int old = original.GetPixel(x, y).G, current = updated.GetPixel(x, y).G;
                if (Math.Abs(old - current) < 35) continue;
                changed++;
                if (Math.Abs(remote.GetPixel(x, y).G - current) < Math.Abs(old - current) / 2) matched++;
            }
        }
        if (changed < 50 || matched < changed * 0.6)
            throw new Exception($"New tab did not appear in the same position ({matched}/{changed})");
        log.Add($"PASS  Helium tab strip readback matches the changed source pixels ({matched}/{changed})");
    }

    static async Task TestHelium(List<string> log, string baseDir)
    {
        var exe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            @"imput\Helium\Application\chrome.exe");
        if (!File.Exists(exe)) { log.Add("SKIP  Helium is not installed in Program Files"); return; }
        var dir = Directory.CreateDirectory(Path.Combine(baseDir, "fixture-" + Guid.NewGuid().ToString("N"))).FullName;
        var first = Path.Combine(dir, "first.html");
        var second = Path.Combine(dir, "second.html");
        File.WriteAllText(first, "<title>Relay first</title><body>First page");
        File.WriteAllText(second, "<title>Relay second</title><body>Second page");
        var info = new ProcessStartInfo(exe) { UseShellExecute = false };
        foreach (var arg in new[] { "--no-first-run", "--no-default-browser-check", "--disable-background-networking",
            "--user-data-dir=" + Path.Combine(dir, "profile"), "--window-size=800,600", new Uri(first).AbsoluteUri })
            info.ArgumentList.Add(arg);
        using var app = Process.Start(info)!;
        async Task Expect(string title, bool match = true)
        {
            for (int i = 0; i < 90; i++)
            {
                await Task.Delay(50);
                app.Refresh();
                if (app.HasExited) break;
                if (app.MainWindowTitle.Length > 0 && app.MainWindowTitle.Contains(title) == match) return;
            }
            throw new Exception("Helium did not complete navigation to " + title);
        }
        try
        {
            await Expect("Relay first");
            var key = Windows.Identify(app.MainWindowHandle, []);
            if (key == null || key.Pid != app.Id) throw new Exception("Unexpected browser fixture.");
            if (key.App != "helium" || Windows.Identify(key.Handle, ["chrome.exe"]) != null ||
                Windows.Identify(key.Handle, ["Helium.exe"]) != null)
                throw new Exception("Helium identity or blocklist mismatch.");
            log.Add("PASS  Helium respects both browser and executable exclusions");
            var bounds = Windows.Bounds(key.Handle);
            if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 26100))
            {
                await Task.Delay(400);
                var click = new ActionData(ActionCode.RightDown, 16384, 32768);
                click.Deliver(key);
                (click with { Code = ActionCode.RightUp }).Deliver(key);
                await Task.Delay(450);
                var frame = Windows.Frame(key.Handle);
                var at = new Point(frame.Left + frame.Width / 4 + 25, frame.Top + frame.Height / 2 + 15);
                var menu = Windows.PopupAt(key, at);
                if (menu == 0 || menu == key.Handle || Windows.PopupAt(key with { Pid = 0 }, at) != 0)
                    throw new Exception("Failed to isolate Helium's context menu.");
                log.Add("PASS  Helium popup hit testing checks the owner and process");
                new ActionData(ActionCode.Key, Value: 27).Deliver(key);
                await Task.Delay(250);
            }
            await ExerciseRelay(key, bounds, log, async viewer =>
            {
                if (viewer.AppName != "Helium") throw new Exception("Unexpected Helium viewer label.");
                viewer.Activate();
                viewer.Focus();
                await Task.Delay(350);
                void Press(Keys keys)
                {
                    // Both simulated PCs share one desktop. Restore the local
                    // test viewer if the isolated browser took focus.
                    if (Windows.GetForegroundWindow() != viewer.Handle)
                    {
                        viewer.Activate();
                        viewer.Focus();
                    }
                    if (!viewer.Shortcut(keys)) throw new Exception("Viewer did not accept shortcut " + keys);
                }
                if (new ActionData(ActionCode.Browser, Value: 34014).Deliver(key)) throw new Exception("Raw menu ID accepted.");
                using var before = await ReadFrame(key.Handle);
                Press(Keys.Control | Keys.T);
                await Expect("Relay first", false);
                await Task.Delay(600);
                using var after = await ReadFrame(key.Handle);
                using var remote = await ReadFrame(viewer.Handle);
                CheckTabStrip(before, after, remote, log);
                Press(Keys.Control | Keys.Shift | Keys.Tab);
                await Expect("Relay first");
                log.Add("PASS  Helium opens and switches tabs while parked");
                Press(Keys.Control | Keys.L);
                // These messages target our own test viewer. No keyboard injection.
                foreach (char c in new Uri(second).AbsoluteUri) SendMessage(viewer.Handle, 0x102, c, 1);
                SendMessage(viewer.Handle, 0x100, (int)Keys.Enter, 1);
                await Expect("Relay second");
                Press(Keys.Alt | Keys.Left);
                await Expect("Relay first");
                Press(Keys.Alt | Keys.Right);
                await Expect("Relay second");
                Press(Keys.Control | Keys.W);
                await Expect("Relay second", false);
                log.Add("PASS  Helium address entry, history and close tab through the viewer over TLS");
            });
        }
        finally { if (!app.HasExited) app.CloseMainWindow(); }
    }

    static async Task TestCharacterMap(List<string> log)
    {
        using var app = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "charmap.exe"))
        { UseShellExecute = false })!;
        try
        {
            for (int i = 0; i < 40 && !app.HasExited && app.MainWindowHandle == 0; i++)
            { await Task.Delay(125); app.Refresh(); }
            if (app.HasExited || app.MainWindowHandle == 0) throw new Exception("No isolated Character Map instance.");
            var w = app.MainWindowHandle;
            var key = Windows.Identify(w, []);
            if (key == null || key.Pid != app.Id || key.App != "charmap" || Windows.Identify(w, ["CHARMAP.EXE"]) != null)
                throw new Exception("Character Map eligibility failed.");
            log.Add("PASS  Character Map eligibility and sender blocklist");
            await ExerciseRelay(key, Windows.Bounds(w), log);
        }
        finally { if (!app.HasExited) app.CloseMainWindow(); }
    }

    static async Task ExerciseRelay(WindowKey key, Rectangle original, List<string> log, Func<Viewer, Task>? exercise = null)
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        int port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hosting = Link.Pair(true, IPAddress.Loopback, _ => Task.FromResult(true), timeout.Token, ready, port);
        await ready.Task.WaitAsync(timeout.Token);
        var joining = Link.Pair(false, IPAddress.Loopback, _ => Task.FromResult(true), timeout.Token, null, port);
        await Task.WhenAll(hosting, joining);
        using var a = hosting.Result;
        using var b = joining.Result;
        using var ui = new Control();
        ui.CreateControl();
        var host = new Relay(ui, a, Edge.Right, [], BrowserKeys.Supports(key.App), true, s => log.Add("Host: " + s), enumerate: () => [key]);
        bool fullscreen = false;
        string[] blocked = key.App == "charmap" ? ["CHARMAP.EXE"] : [];
        var join = new Relay(ui, b, Edge.Left, blocked, false, true, s => log.Add("Peer: " + s), receiveOnly: true, fullscreen: () => fullscreen);
        var taskA = host.Listen(timeout.Token);
        var taskB = join.Listen(timeout.Token);
        try
        {
            var screen = Screen.FromHandle(key.Handle).Bounds;
            var start = new Point(screen.Left + 100, screen.Top + 120);
            var end = new Point(screen.Right - 28, screen.Top + 120);
            join.Share(key.Handle);
            if (join.Sharing) throw new Exception("Receiver should never send a local window.");
            log.Add("PASS  " + key.App + " outbound capture blocked on a receive-only PC");
            if (key.App == "charmap")
            {
                host.Share(key.Handle);
                for (int i = 0; i < 40 && host.Sharing; i++) await Task.Delay(25);
                if (host.Sharing || join.Viewing || Windows.Bounds(key.Handle).Location != original.Location)
                    throw new Exception("Receiver accepted a blocked app.");
                log.Add("PASS  Receiver rejected a blocked Character Map offer");
                PageLink? received = null;
                join.PageReceived += value => received = value;
                var page = PageLink.Parse("https://example.com/guide")!;
                if (join.SendPage(page) || !host.SendPage(page)) throw new Exception("Page direction failed.");
                for (int i = 0; i < 40 && received == null; i++) await Task.Delay(25);
                if (received != page) throw new Exception("Page handoff failed.");
                log.Add("PASS  A receive-only PC accepts page links without sending any");
                host.ToggleWindow(key);
                join.ShowRemoteWindows(true);
                await Task.Delay(200);
                if (join.Shortcuts.Any()) throw new Exception("Blocked shortcut appeared.");
                blocked[0] = "other.exe";
                var before = Windows.GetForegroundWindow();
                host.OfferAll(true);
                for (int i = 0; i < 40 && !join.Shortcuts.Any(); i++) await Task.Delay(25);
                var slot = join.Shortcuts.Single();
                if (!Windows.IsIconic(slot.Handle) || !Windows.IsWindowVisible(slot.Handle) ||
                    before != Windows.GetForegroundWindow() || host.Sharing)
                    throw new Exception("Shortcut activated or streamed before selection.");
                log.Add("PASS  Alt+Tab entries respect both blocklists and start minimized without taking focus");
                async Task OpenEntry()
                {
                    slot.WindowState = FormWindowState.Normal;
                    slot.Activate();
                    slot.Focus();
                    for (int i = 0; i < 60 && (!host.Sharing || host.AwaitingFrame); i++) await Task.Delay(40);
                    if (!join.Viewing || !host.Sharing || host.AwaitingFrame || !slot.ContainsFocus)
                        throw new Exception("Alt+Tab viewer activation failed. Focus=" + slot.ContainsFocus + " visible=" + slot.Visible + " state=" + slot.WindowState);
                }
                await OpenEntry();
                for (int i = 0; i < 100 && !slot.ShowingStill; i++) await Task.Delay(40);
                if (!slot.ShowingStill) throw new Exception("No lossless update on the idle Alt+Tab entry.");
                log.Add("PASS  Idle Alt+Tab entry receives lossless pixels over TLS");
                slot.WindowState = FormWindowState.Minimized;
                for (int i = 0; i < 40 && host.Sharing; i++) await Task.Delay(25);
                if (host.Sharing || join.Viewing || slot.Hardware || slot.ShowingStill || Windows.Bounds(key.Handle).Location != original.Location)
                    throw new Exception("Alt+Tab did not release the stream.");
                log.Add("PASS  Alt+Tab activation starts capture and minimizing releases it");
                await OpenEntry();
                using (var local = new Form { ShowInTaskbar = false, Text = "Local test app" })
                {
                    local.Show();
                    local.Activate();
                    local.Focus();
                    for (int i = 0; i < 40 && host.Sharing; i++) await Task.Delay(25);
                    if (host.Sharing || join.Viewing || !Windows.IsIconic(slot.Handle))
                        throw new Exception("Switching to a local window kept the stream active.");
                    log.Add("PASS  Alt+Tab back to a local window stops capture");
                }
                await OpenEntry();
                fullscreen = true;
                for (int i = 0; i < 24 && host.Sharing; i++) await Task.Delay(25);
                if (host.Sharing || join.Viewing || !Windows.IsIconic(slot.Handle) || slot.Hardware)
                    throw new Exception("Alt+Tab kept playing in fullscreen.");
                fullscreen = false;
                log.Add("PASS  Reopening the same entry works and fullscreen returns the window");
                join.Pause(true);
                if (!slot.IsDisposed || join.Shortcuts.Any()) throw new Exception("Pause left Alt+Tab entries.");
                host.OfferAll(false);
                join.ShowRemoteWindows(false);
                join.Pause(false);
                log.Add("PASS  Pause removes remote Alt+Tab entries");
            }
            if (BrowserKeys.Supports(key.App))
            {
                foreach (bool manual in new[] { true, false })
                {
                    join.Pause(manual);
                    fullscreen = !manual;
                    host.Share(key.Handle);
                    for (int i = 0; i < 40 && host.Sharing; i++) await Task.Delay(25);
                    if (host.Sharing || join.Viewing || Windows.Bounds(key.Handle).Location != original.Location)
                        throw new Exception("Paused handoff was accepted.");
                    log.Add("PASS  Declined handoff during " + (manual ? "manual pause" : "simulated fullscreen"));
                }
                fullscreen = false;
            }
            host.Observe(key.Handle, start, 10, true, key.Handle);
            host.Observe(key.Handle, end, 40, true, key.Handle);
            host.Observe(0, end, 50, false, 0);
            if (host.Sharing) throw new Exception("Shared on lost focus.");
            host.Observe(key.Handle, start, 110, true, key.Handle);
            host.Observe(key.Handle, end, 140, true, key.Handle);
            host.Observe(0, end, 150, false, key.Handle);
            if (!host.Sharing) throw new Exception("Gesture failed to start.");
            log.Add("PASS  " + key.App + " deterministic edge drop and lost-focus veto");
            for (int i = 0; i < 70 && Windows.Bounds(key.Handle).Location == original.Location; i++) await Task.Delay(60);
            if (!join.Viewing || !host.Sharing || Windows.Bounds(key.Handle).Location == original.Location)
                throw new Exception("No visible handoff for " + key.App);
            log.Add("INFO  " + key.App + (join.HardwareViewing ? " Direct3D video" : " JPEG"));
            if (key.App is "code" or "helium" or "chrome")
            {
                var view = join.ActiveViewer!;
                var source = Windows.Frame(key.Handle).Size;
                int sourceDpi = WindowLayout.DpiOf(key.Handle), localDpi = WindowLayout.DpiOf(view.Handle);
                var ratio = (double)localDpi / sourceDpi;
                var expected = Viewer.FitInside(new((int)Math.Round(source.Width * ratio), (int)Math.Round(source.Height * ratio)),
                    Screen.FromControl(view).WorkingArea.Size);
                if (view.ClientSize != view.Size || Math.Abs(expected.Width - view.Width) > 1 ||
                    Math.Abs(expected.Height - view.Height) > 1)
                    throw new Exception($"Unexpected {key.App} frame at {sourceDpi} -> {localDpi} DPI: {source} expected {expected}, got {view.Size}");
                log.Add($"PASS  {key.App} single frame at {sourceDpi} -> {localDpi} DPI: {source} -> {view.Size}");
            }
            if (BrowserKeys.Supports(key.App))
            {
                var shown = join.ActiveViewer!;
                if (exercise != null) await exercise(shown);
                if (shown.Bounds.Left != Screen.AllScreens.Min(m => m.WorkingArea.Left))
                    throw new Exception("Dropped window missed its entry edge.");
                log.Add("PASS  Dragged viewer opens on the facing edge");
                shown.ClientSize = new Size(786, 508);
                double ratio = (double)WindowLayout.DpiOf(key.Handle) / WindowLayout.DpiOf(shown.Handle);
                var target = new Size((int)Math.Round(786 * ratio, MidpointRounding.AwayFromZero),
                    (int)Math.Round(508 * ratio, MidpointRounding.AwayFromZero));
                for (int i = 0; i < 60 && Windows.Frame(key.Handle).Size != target; i++) await Task.Delay(35);
                if (Windows.Frame(key.Handle).Size != target)
                    throw new Exception("Parked window resize failed: " + Windows.Frame(key.Handle));
                await Task.Delay(400);
                if (!host.Sharing || !join.Viewing) throw new Exception("Resize interrupted sharing.");
                log.Add("PASS  Parked " + Windows.AppName(key.App) + " reflows after a viewer resize");
                fullscreen = true;
            }
            else if (key.App == "charmap") join.ReturnViewer();
            else b.Dispose(); // drop the link with a parked VS Code window
            for (int i = 0; i < 70 && (host.Sharing || Windows.Bounds(key.Handle).Location != original.Location); i++) await Task.Delay(60);
            if (host.Sharing || Windows.Bounds(key.Handle).Location != original.Location)
                throw new Exception("Window failed to return after handoff.");
            if (Windows.Bounds(key.Handle).Size != original.Size) throw new Exception("Original size not restored.");
            log.Add("PASS  " + key.App + " viewer with automatic restore on " +
                (key.App switch { "chrome" or "helium" => "simulated fullscreen", "charmap" => "return", _ => "link loss" }));
        }
        finally
        {
            host.Close(); join.Close();
            try { await Task.WhenAll(taskA, taskB); }
            catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException or SocketException) { }
        }
    }
}
