namespace WindowRelay;

internal sealed partial class Relay
{
    readonly Control ui;
    readonly Action<string> status;
    readonly Link link;
    readonly Edge edge;
    readonly string[] denied;
    readonly bool control, browserPopups;
    readonly bool park;
    readonly bool receiveOnly;
    readonly Func<bool> fullscreen;
    readonly int frameRate;
    bool jpegOnly;
    bool videoRequested;
    internal bool HardwareViewing => viewer?.Hardware == true;
    public event Action<PageLink>? PageReceived;
    public bool SendPage(PageLink page)
    {
        if (receiveOnly || Paused || disposed || !link.Alive) return false;
        _ = link.Send(Kind.Page, Guid.Empty, page.Pack());
        return true;
    }
    public bool Paused { get; private set; }
    public void Pause(bool value)
    {
        if (disposed) return;
        Paused = value;
        if (value)
        {
            cue.Hide();
            drag = ready = 0;
            Recall();
            ReturnViewer();
        }
        ResetSwitching();
        watch.Interval = value || receiveOnly ? 1000 : 25;
        status("");
    }
    readonly System.Windows.Forms.Timer watch = new() { Interval = 25 };
    Viewer? viewer;
    StillFrame? refining;
    Size sourcePixels;
    WindowKey? source;
    Capture? capture;
    Guid tx, rx;
    Rectangle original;
    bool parked, reshaped, disposed;
    internal Viewer? ActiveViewer => viewer;
    long started, heartbeat;
    nint drag, ready;
    Point start;
    Rectangle initial;
    bool changedSize;
    long lastDrag;
    nint viewerMove;
    readonly EdgeCue cue = new();
    bool canMove;
    public bool Sharing => source != null;
    public bool Viewing => viewer != null;
    public string? ViewedApp => viewer?.AppName;
    public string? SharedApp => source == null ? null : Windows.AppName(source.App);
    public bool AwaitingFrame => started != 0;
    public Relay(Control ui, Link link, Edge edge, string[] denied, bool control, bool park, Action<string> status, bool receiveOnly = false, Func<bool>? fullscreen = null, int frameRate = 60, Func<IEnumerable<WindowKey>>? enumerate = null, bool browserPopups = false)
    {
        this.browserPopups = browserPopups && !receiveOnly;
        this.enumerate = enumerate;
        this.ui = ui; this.link = link; this.edge = edge; this.denied = denied;
        this.control = control; this.park = park; this.status = status;
        this.receiveOnly = receiveOnly;
        this.fullscreen = fullscreen ?? Windows.Fullscreen;
        this.frameRate = Video.Rate(frameRate);
        if (receiveOnly) watch.Interval = 1000;
        watch.Tick += Tick;
    }

    public async Task Listen(CancellationToken ct)
    {
        using var reg = ct.Register(link.Dispose);
        watch.Start();
        try
        {
            while (link.Alive)
            {
                var p = await link.Read();
                if (disposed) break;
                switch (p.Type)
                {
                    case Kind.Page when !Paused:
                        PageReceived?.Invoke(PageLink.Read(p.Data));
                        break;
                    case Kind.Subscribe when !receiveOnly:
                        subscribed = p.Data[0] == 1;
                        lastCatalog = [];
                        PublishWindows();
                        break;
                    case Kind.Catalog when receiveOnly && showRemote && !Paused:
                        ApplyWindows(WindowEntry.Decode(p.Data));
                        break;
                    case Kind.Pick:
                        HandlePick(p.Id, new Guid(p.Data));
                        break;
                    case Kind.Selected:
                        if (selected == null || p.Id != pending || !slots.TryGetValue(selection, out var slot) ||
                            slot.Offer != Offer.Read(p.Data) || Paused || !selected.ContainsFocus || fullscreen())
                        {
                            if (p.Id == pending) CancelSelection();
                            await link.Send(Kind.End, p.Id);
                            break;
                        }
                        viewer = selected;
                        pending = Guid.Empty;
                        rx = p.Id;
                        await AcceptWindow();
                        break;
                    case Kind.Drop:
                    case Kind.Start:
                        if (p.Id == Guid.Empty) throw new InvalidDataException();
                        bool dropped = p.Type == Kind.Drop;
                        var offer = Offer.Read(dropped ? p.Data[1..] : p.Data);
                        if (Paused || selected != null || viewer != null || source != null || (receiveOnly && fullscreen()))
                        { await link.Send(Kind.End, p.Id); break; }
                        if (!Windows.Allowed(offer.App, denied))
                        {
                            status("Blocked an incoming window.");
                            await link.Send(Kind.End, p.Id);
                            break;
                        }
                        rx = p.Id;
                        viewer = new Viewer(Windows.AppName(offer.App), offer.Control,
                            a => { if (rx != Guid.Empty) _ = link.Send(Kind.Input, rx, a.Pack()); }, BrowserKeys.Supports(offer.App))
                        { Arrival = dropped ? (edge, p.Data[0]) : null };
                        viewer.FormClosed += (_, _) => ReturnViewer();
                        if (receiveOnly)
                            viewer.Deactivate += (sender, _) =>
                            {
                                if (!disposed && ui.IsHandleCreated)
                                    ui.BeginInvoke(() => { if (!disposed && viewer == sender && fullscreen()) ReturnViewer(); });
                            };
                        viewer.Resize += (_, _) =>
                        {
                            if (viewer?.WindowState == FormWindowState.Minimized)
                                ui.BeginInvoke(() => { if (viewer?.WindowState == FormWindowState.Minimized) ReturnViewer(); });
                        };
                        await AcceptWindow();
                        break;
                    case Kind.Ready when p.Id == tx && source != null && capture == null:
                        BeginCapture(source, tx, Math.Min(frameRate, (int)p.Data[0]));
                        break;
                    case Kind.JpegOnly when p.Id == tx && source != null && capture != null && videoRequested:
                        capture.Dispose();
                        BeginCapture(source, tx, 0);
                        break;
                    case Kind.Layout when p.Id == rx && viewer != null:
                        var layout = WindowLayout.Read(p.Data);
                        refining = null;
                        sourcePixels = layout.Pixels;
                        viewer.SetLayout(layout);
                        break;
                    case Kind.DetailAck when p.Id == tx && capture != null:
                        capture.DetailAccepted();
                        break;
                    case Kind.Detail when p.Id == rx && viewer != null:
                        await ReceiveDetail(p, viewer);
                        break;
                    case Kind.Frame when p.Id == rx && viewer != null:
                        refining = null;
                        if (jpegOnly && p.Data[0] == 1) break;
                        bool presented;
                        try { presented = viewer.Display(p.Data); }
                        catch (Exception e) when (p.Data[0] == 1 && e is InvalidOperationException or DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
                        {
                            viewer.StopVideo();
                            jpegOnly = true;
                            await link.Send(Kind.JpegOnly, rx);
                            break;
                        }
                        if (!presented) { await link.Send(Kind.Consumed, rx); break; }
                        if (!firstFrame)
                        {
                            firstFrame = true;
                            if (selected == null) viewer.Show();
                            await link.Send(Kind.Shown, rx);
                        }
                        else await link.Send(Kind.Consumed, rx);
                        break;
                    case Kind.Consumed when p.Id == tx:
                        capture?.Acknowledge();
                        break;
                    case Kind.Shown when p.Id == tx && source != null && capture != null:
                        if (started == 0) break;
                        capture.Acknowledge();
                        started = 0;
                        if (!Windows.Eligible(source)) { Recall("Stopped by window rules."); break; }
                        if (park && serving == Guid.Empty && !Windows.IsZoomed(source.Handle))
                        {
                            var desktop = SystemInformation.VirtualScreen;
                            parked = Windows.Move(source.Handle, new Point(desktop.Right - 2, original.Top));
                            if (!parked) { Recall("Could not park the original."); break; }
                        }
                        status("Sharing " + source.App + ". Use Return window to bring it back.");
                        break;
                    case Kind.End:
                        if (selected != null && p.Id == pending && pending != Guid.Empty) CancelSelection();
                        if (p.Id == tx && source != null) Recall(started == 0 ? "Window returned." : "The other PC didn’t accept this window.", false);
                        if (p.Id == rx && viewer != null) ReturnViewer(false);
                        break;
                    case Kind.Input when source != null && p.Id == tx && control && started == 0:
                        var action = ActionData.Read(p.Data);
                        if (action.Code == ActionCode.Resize)
                        {
                            if (parked && serving == Guid.Empty)
                                reshaped |= Windows.ResizeFrame(source, new Size(action.X, action.Y));
                        }
                        else action.Deliver(source, capture?.IncludesPopups == true);
                        break;
                }
            }
        }
        finally { Close(); }
    }

    async Task AcceptWindow()
    {
        if (receiveOnly) watch.Interval = 125;
        refining = null;
        sourcePixels = Size.Empty;
        firstFrame = false;
        status("Alt+drag to move. F10 shows window controls. Alt+F4 returns the window.");
        jpegOnly = !Video.Installed;
        await link.Send(Kind.Ready, rx, [(byte)(jpegOnly ? 0 : frameRate)]);
    }

    async Task ReceiveDetail(Packet packet, Viewer target)
    {
        if (!firstFrame || target.ShowingStill || !Video.Fits(sourcePixels.Width, sourcePixels.Height))
        {
            await link.Send(Kind.DetailAck, packet.Id);
            return;
        }
        if (refining == null && receiveOnly && fullscreen()) { ReturnViewer(); return; }
        var update = refining ??= new StillFrame(sourcePixels);
        // Keep input and focus changes responsive while decoding. Old updates
        // cannot paint a viewer returned or reused during the await.
        var pixels = await Task.Run(() => update.Append(packet.Data));
        if (refining != update || viewer != target || rx != packet.Id || disposed) return;
        if (pixels != null)
        {
            refining = null;
            if (receiveOnly && fullscreen()) { ReturnViewer(); return; }
            try { target.PresentStill(sourcePixels, pixels); }
            catch (EntryPointNotFoundException) { } // Older local video DLL.
        }
        await link.Send(Kind.DetailAck, packet.Id);
    }

    // A gesture ends inside a narrow band BEFORE the MWB boundary. No global input interception.
    void Tick(object? sender, EventArgs args)
    {
        long now = Environment.TickCount64;
        if (now - heartbeat >= 2000) { heartbeat = now; _ = link.Send(Kind.Ping, Guid.Empty); }
        if (Paused) return;
        if (receiveOnly)
        {
            if ((viewer != null || selected != null) && fullscreen()) ReturnViewer();
            else if (selected != null && !firstFrame && now - requested > 7000) ReturnViewer();
            return;
        }
        if (subscribed && catalog.Enabled && now - refreshed >= 2500) PublishWindows();
        if (source != null)
        {
            if (!Windows.Eligible(source)) Recall("No longer an eligible window.");
            else if (started != 0 && now - started > 6500) Recall("Viewer did not acknowledge a frame.");
            return;
        }
        bool moving = Windows.Dragging(out nint w);
        if (!moving && drag == 0) return;
        Observe(moving ? w : 0, Cursor.Position, now, Windows.Down(1), Windows.GetForegroundWindow());
    }

    // Separating OS sampling from gesture state lets tests exercise a complete
    // handoff without synthesizing mouse movement on the user's desktop.
    internal void Observe(nint w, Point p, long now, bool held, nint foreground)
    {
        if (receiveOnly) return;
        if (w != 0)
        {
            if (drag != w)
            {
                drag = w; start = p; initial = Windows.Bounds(w); changedSize = false;
                viewerMove = viewer is { Visible: true } && viewer.Handle == w ? w : 0;
                canMove = viewerMove != 0 || (viewer == null && Windows.Identify(w, denied) != null);
            }
            if (Windows.Bounds(w).Size != initial.Size) changedSize = true;
            lastDrag = now;
            var screen = Screen.FromPoint(p).Bounds;
            int dx = edge == Edge.Right ? p.X - start.X : start.X - p.X;
            ready = canMove && !changedSize && dx >= 16 && Windows.AtEdge(edge, screen, p) ? w : 0;
            if (ready != 0) cue.Indicate(screen, edge);
            else if (cue.Visible) cue.Hide();
            return;
        }
        if (drag == 0) return;
        cue.Hide();
        nint target = ready;
        drag = ready = 0;
        if (target == 0 || held || now - lastDrag > 300 ||
           !Windows.AtEdge(edge, Screen.FromPoint(p).Bounds, p) || foreground != target) return;
        if (viewerMove == target && viewer != null) { ReturnViewer(); return; }
        var bounds = Screen.FromPoint(p).Bounds;
        byte height = (byte)Math.Clamp((p.Y - bounds.Top) * 255 / bounds.Height, 0, 255);
        if (viewer == null) Share(target, initial, height);
    }

    public void Share(nint w, Rectangle? restore = null, byte? dropHeight = null)
    {
        if (Paused || receiveOnly || source != null || viewer != null || !link.Alive) return;
        var key = Windows.Identify(w, denied);
        if (key == null) { status("That window can’t be shared. Check the blocklist and exit fullscreen."); return; }
        StartShare(key, restore, Guid.NewGuid(), dropHeight);
    }

    void StartShare(WindowKey key, Rectangle? restore, Guid id, byte? dropHeight = null)
    {
        source = key;
        original = restore ?? Windows.Bounds(key.Handle);
        tx = id;
        started = Environment.TickCount64;
        status("Waiting for the first frame…");
        var offer = new Offer(key.App, control).Pack();
        if (dropHeight is byte y) _ = link.Send(Kind.Drop, id, [y, .. offer]);
        else _ = link.Send(serving == Guid.Empty ? Kind.Start : Kind.Selected, id, offer);
    }

    void BeginCapture(WindowKey key, Guid id, int rate)
    {
        if (!Windows.Eligible(key)) { Recall("Window no longer available."); return; }
        videoRequested = rate > 0;
        try
        {
            capture = new Capture(key.Handle, () => Windows.Eligible(key), frame => link.Send(Kind.Frame, id, frame),
                error => { if (ui.IsHandleCreated && !ui.IsDisposed) ui.BeginInvoke((Action)(() => { if (tx == id) Recall(error); })); },
                rate, flowControl: true,
                popups: browserPopups && BrowserKeys.Supports(key.App) && Windows.BrowserFrame(key.Handle),
                layout: pixels => link.Send(Kind.Layout, id, new WindowLayout(pixels, WindowLayout.DpiOf(key.Handle)).Pack()),
                detail: block => link.Send(Kind.Detail, id, block));
        }
        catch (Exception ex) { Recall("Cannot start capture. " + ex.Message); }
    }

    public void Recall(string message = "Window returned.", bool notify = true)
    {
        if (source == null) return;
        var key = source;
        var old = tx;
        source = null; serving = tx = Guid.Empty;
        if (parked && Windows.Same(key))
        {
            var place = original.Location;
            if (!Screen.AllScreens.Any(s => s.WorkingArea.IntersectsWith(original)))
                place = Screen.PrimaryScreen!.WorkingArea.Location;
            if (reshaped && !Windows.IsZoomed(key.Handle) && !Windows.IsIconic(key.Handle))
                Windows.SetWindowPos(key.Handle, 0, place.X, place.Y, original.Width, original.Height, 0x4014);
            else Windows.Move(key.Handle, place);
        }
        parked = reshaped = false; started = 0;
        capture?.Dispose(); capture = null;
        if (notify) _ = link.Send(Kind.End, old);
        status(message);
    }
    public void ReturnViewer(bool notify = true)
    {
        if (viewer == null && selected == null) return;
        var v = viewer; viewer = null;
        if (receiveOnly && !disposed) watch.Interval = 1000;
        refining = null;
        sourcePixels = Size.Empty;
        var id = pending != Guid.Empty ? pending : rx;
        rx = Guid.Empty;
        firstFrame = false;
        if (selected != null) CancelSelection();
        else v?.Dispose();
        if (notify) _ = link.Send(Kind.End, id);
        status("Window returned.");
    }
    public void Close()
    {
        if (disposed) return;
        disposed = true;
        watch.Stop(); watch.Dispose(); cue.Dispose();
        Recall("Disconnected.", false); ReturnViewer(false);
        ApplyWindows([]);
        link.Dispose();
    }
}

// A non-activating, click-through target, only shown during an eligible drag.
internal sealed class EdgeCue : Form
{
    public EdgeCue()
    {
        BackColor = Color.FromArgb(12, 172, 138);
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        TopMost = true; ShowInTaskbar = false; Opacity = .95;
    }
    protected override bool ShowWithoutActivation => true;
    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= 0x08000000 | 0x00000020 | 0x00080000;
            return cp;
        }
    }
    public void Indicate(Rectangle screen, Edge edge)
    {
        var area = new Rectangle(edge == Edge.Right ? screen.Right - 10 : screen.Left, screen.Top + 60, 10, screen.Height - 120);
        if (Bounds != area) Bounds = area;
        if (!Visible) Show();
    }
}
