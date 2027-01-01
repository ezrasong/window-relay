namespace WindowRelay;

internal sealed partial class Relay
{
    // A normal, minimized top-level window gives Windows its own Alt+Tab entry.
    // Inactive entries have neither a live capture nor a running decoder.
    readonly WindowCatalog catalog = new();
    readonly Dictionary<Guid, (Viewer Window, Offer Offer)> slots = [];
    readonly Func<IEnumerable<WindowKey>>? enumerate;
    bool subscribed, showRemote;
    byte[] lastCatalog = [];
    long refreshed, requested;
    Guid pending, selection, serving;
    Viewer? selected;
    bool firstFrame;

    public bool ShowRemote => showRemote;
    public bool AllWindows => catalog.All;
    public bool Listed(WindowKey key) => catalog.Contains(key);
    internal IEnumerable<Viewer> Shortcuts => slots.Values.Select(s => s.Window);

    public void ShowRemoteWindows(bool enable)
    {
        if (!receiveOnly || disposed || (enable && Paused)) return;
        showRemote = enable;
        ResetSwitching();
    }

    public void OfferAll(bool enable)
    {
        if (receiveOnly || disposed || Paused) return;
        catalog.SetAll(enable);
        PublishWindows();
    }

    public void ToggleWindow(WindowKey key)
    {
        if (receiveOnly || disposed || Paused || catalog.All) return;
        if (!catalog.Contains(key) && Windows.Identify(key.Handle, denied) != key) return;
        catalog.Toggle(key);
        PublishWindows();
    }

    void ResetSwitching()
    {
        if (receiveOnly)
        {
            ApplyWindows([]);
            _ = link.Send(Kind.Subscribe, Guid.Empty, [(byte)(showRemote && !Paused ? 1 : 0)]);
        }
        else PublishWindows();
    }

    void PublishWindows()
    {
        if (receiveOnly || disposed) return;
        refreshed = Environment.TickCount64;
        WindowEntry[] entries = !Paused && subscribed && catalog.Enabled && enumerate != null
            ? catalog.Refresh(enumerate(), control) : [];
        if (serving != Guid.Empty && !entries.Any(e => e.Token == serving)) Recall();
        var bytes = WindowEntry.Encode(entries);
        if (lastCatalog.AsSpan().SequenceEqual(bytes)) return;
        lastCatalog = bytes;
        _ = link.Send(Kind.Catalog, Guid.Empty, bytes);
    }

    void ApplyWindows(WindowEntry[] entries)
    {
        var allowed = entries.Where(e => Windows.Allowed(e.Offer.App, denied)).ToDictionary(e => e.Token);
        foreach (var (token, slot) in slots.ToArray())
        {
            if (allowed.TryGetValue(token, out var row) && row.Offer == slot.Offer) continue;
            if (selection == token) ReturnViewer();
            slots.Remove(token);
            slot.Window.Dispose();
        }
        foreach (var (token, row) in allowed)
        {
            if (slots.ContainsKey(token)) continue;
            var name = Windows.AppName(row.Offer.App);
            int number = 1;
            while (Shortcuts.Any(v => v.AppName == name))
                name = Windows.AppName(row.Offer.App) + " (" + ++number + ")";
            var window = new Viewer(name, row.Offer.Control, a =>
            {
                if (selection == token && firstFrame && rx != Guid.Empty)
                    _ = link.Send(Kind.Input, rx, a.Pack());
            }, BrowserKeys.Supports(row.Offer.App));
            slots.Add(token, (window, row.Offer));
            window.Text = "Remote · " + window.Text;
            window.ShowMinimized();
            // Windows can restore the viewer before focus arrives, with no
            // further resize or activation event. Selection is idempotent.
            void OnFocus(object? sender, EventArgs args)
            {
                if (window.WindowState != FormWindowState.Minimized) SelectWindow(token, window);
            }
            window.Activated += OnFocus;
            window.GotFocus += OnFocus;
            window.Resize += (_, _) =>
            {
                if (window.WindowState == FormWindowState.Minimized) LeaveWindow(window);
                else if (window.ContainsFocus) SelectWindow(token, window);
            };
            window.Deactivate += (_, _) => LeaveWindow(window);
            window.FormClosing += (_, e) =>
            {
                if (e.CloseReason != CloseReason.UserClosing) return;
                e.Cancel = true;
                if (selected == window) ReturnViewer();
                else window.Rest();
            };
        }
    }

    void LeaveWindow(Viewer window)
    {
        if (selected != window || disposed || !window.IsHandleCreated) return;
        window.BeginInvoke(() =>
        {
            if (selected == window && (!window.ContainsFocus || window.WindowState == FormWindowState.Minimized))
                ReturnViewer();
        });
    }

    void SelectWindow(Guid token, Viewer window)
    {
        if (selected == window || disposed || !showRemote || Paused || !slots.TryGetValue(token, out var slot)) return;
        if (!Windows.Allowed(slot.Offer.App, denied)) { window.Rest(); return; }
        if (fullscreen()) { window.Rest(); return; }
        ReturnViewer();
        selected = window;
        selection = token;
        pending = Guid.NewGuid();
        requested = Environment.TickCount64;
        _ = link.Send(Kind.Pick, pending, token.ToByteArray());
    }

    void HandlePick(Guid request, Guid token)
    {
        var key = catalog.Resolve(token);
        if (request == Guid.Empty) throw new InvalidDataException();
        if (subscribed && !receiveOnly && !Paused && !Sharing && !Viewing && key != null &&
            Windows.Identify(key.Handle, denied) == key)
        {
            serving = token;
            StartShare(key, null, request);
        }
        else _ = link.Send(Kind.End, request);
    }

    void CancelSelection()
    {
        var window = selected;
        selected = null;
        selection = pending = Guid.Empty;
        window?.Rest();
    }
}
