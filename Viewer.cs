using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Buffers.Binary;
using System.Drawing.Drawing2D;

namespace WindowRelay;

internal enum ActionCode { Move = 1, LeftDown, LeftUp, RightDown, RightUp, Wheel, Text, Key, Browser, MiddleDown, MiddleUp, Resize, DoubleClick }

internal readonly record struct ActionData(ActionCode Code, int X = 0, int Y = 0, int Value = 0)
{
    public byte[] Pack()
    {
        byte[] b = new byte[16];
        BinaryPrimitives.WriteInt32LittleEndian(b, (int)Code);
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(4), X);
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(8), Y);
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(12), Value);
        return b;
    }
    public static ActionData Read(byte[] b) => new((ActionCode)BitConverter.ToInt32(b, 0), BitConverter.ToInt32(b, 4),
        BitConverter.ToInt32(b, 8), BitConverter.ToInt32(b, 12));
    public static bool Navigation(int k) => k is 8 or 9 or 13 or 27 or >= 33 and <= 40 or 46;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern bool PostMessage(nint w, uint msg, nint param, nint data);
    [DllImport("user32.dll")] static extern uint MapVirtualKey(uint code, uint map);
    // The peer cannot select a handle, message, system shortcut or arbitrary virtual key.
    public bool Deliver(WindowKey key, bool popups = false)
    {
        if (!Windows.Eligible(key)) return false;
        nint w = key.Handle;
        if (Code == ActionCode.Browser)
        {
            if (!BrowserKeys.Supports(key.App) || !Windows.BrowserFrame(w)) return false;
            var action = (BrowserAction)Value;
            int command = BrowserKeys.MenuCommand(action);
            if (command != 0) return PostMessage(w, 0x111, command, 0);
            int appCommand = action switch
            {
                BrowserAction.Back => 1,
                BrowserAction.Forward => 2,
                BrowserAction.Reload => 3,
                _ => 0
            };
            return appCommand != 0 && PostMessage(w, 0x319, w, appCommand << 16);
        }
        if (Code == ActionCode.Text)
            return Value is >= 32 and <= 65535 && PostMessage(w, 0x102, Value, 1);
        if (Code == ActionCode.Key)
        {
            if (!Navigation(Value)) return false;
            int scan = (int)MapVirtualKey((uint)Value, 0) << 16;
            if (Value >= 33) scan |= 1 << 24;
            return PostMessage(w, 0x100, Value, scan | 1) && PostMessage(w, 0x101, Value, unchecked((int)0xc0000001) | scan);
        }
        if (X is < 0 or > 65535 || Y is < 0 or > 65535) return false;
        Rectangle f = Windows.Frame(w);
        int sx = f.Left + X * f.Width / 65536, sy = f.Top + Y * f.Height / 65536;
        if (popups)
        {
            nint popup = Windows.PopupAt(key, new Point(sx, sy));
            if (popup != 0) w = popup;
        }
        Point origin = new();
        if (!Windows.ClientToScreen(w, ref origin) || !Windows.GetClientRect(w, out var client)) return false;
        int x = sx - origin.X, y = sy - origin.Y;
        if (!client.Rect.Contains(x, y)) return false;
        int point = (x & 65535) | (y << 16);
        return Code switch
        {
            ActionCode.Move => PostMessage(w, 0x200, Value == 1 ? 1 : 0, point),
            ActionCode.LeftDown => PostMessage(w, 0x201, 1, point),
            ActionCode.DoubleClick => PostMessage(w, 0x203, 1, point),
            ActionCode.LeftUp => PostMessage(w, 0x202, 0, point),
            ActionCode.RightDown => PostMessage(w, 0x204, 2, point),
            ActionCode.RightUp => PostMessage(w, 0x205, 0, point),
            ActionCode.MiddleDown => PostMessage(w, 0x207, 16, point),
            ActionCode.MiddleUp => PostMessage(w, 0x208, 0, point),
            ActionCode.Wheel => PostMessage(w, 0x20A, Math.Clamp(Value, -960, 960) << 16, (sx & 65535) | (sy << 16)),
            _ => false
        };
    }
}

internal sealed partial class Viewer : Form
{
    public string AppName { get; }
    internal (Edge Side, byte Height)? Arrival { get; init; }
    bool fitted;
    WindowLayout? layout;
    internal void SetLayout(WindowLayout next)
    {
        // A reused Alt+Tab viewer remembers its size unless the source changed
        // while it was idle. A live resize must not bounce back to the sender.
        if (viewport.IsEmpty && layout != next) fitted = false;
        layout = next;
    }
    System.Windows.Forms.Timer? resizeDelay;

    // Resize the captured app only once the user has settled on a size.
    // An Alt+Tab entry never moves or reshapes the original window.
    protected override void OnClientSizeChanged(EventArgs e)
    {
        base.OnClientSizeChanged(e);
        if (changingFrame || !control || !Visible || !fitted || viewport.IsEmpty || WindowState == FormWindowState.Minimized) return;
        if (resizeDelay == null)
        {
            resizeDelay = new() { Interval = 180 };
            resizeDelay.Tick += (_, _) =>
            {
                resizeDelay.Stop();
                if (Visible && WindowState != FormWindowState.Minimized && !viewport.IsEmpty)
                {
                    var target = layout?.ToSource(ClientSize, WindowLayout.DpiOf(Handle)) ?? ClientSize;
                    send(new(ActionCode.Resize, target.Width, target.Height));
                }
            };
        }
        resizeDelay.Stop();
        resizeDelay.Start();
    }
    internal static Point Landing(Rectangle area, Size window, Edge edge, byte height)
    {
        int x = edge == Edge.Left ? area.Left : Math.Max(area.Left, area.Right - window.Width);
        int y = area.Top + area.Height * height / 255 - SystemInformation.CaptionHeight / 2;
        return new(x, Math.Clamp(y, area.Top, Math.Max(area.Top, area.Bottom - window.Height)));
    }
    protected override bool ShowWithoutActivation => true;
    readonly Action<ActionData> send;
    readonly bool control, browser;
    Image? image;
    nint decoder;
    Size videoSize;
    public bool Hardware => decoder != 0;
    internal void ShowMinimized()
    {
        WindowState = FormWindowState.Minimized;
        Show();
    }

    internal void Rest()
    {
        ShowingStill = false;
        if (IsDisposed) return;
        resizeDelay?.Stop();
        if (WindowState != FormWindowState.Minimized) WindowState = FormWindowState.Minimized;
        StopVideo();
        image?.Dispose();
        image = null;
        videoSize = Size.Empty;
        viewport = Rectangle.Empty;
        mouseTail?.Stop();
        held = asMiddle = false;
        Invalidate();
    }

    internal void StopVideo()
    {
        if (decoder == 0) return;
        Video.FreeDecoder(decoder);
        decoder = 0;
    }
    long lastMove;
    Point latest;
    bool asMiddle;
    System.Windows.Forms.Timer? mouseTail;
    internal static bool MoveDue(long elapsed) => elapsed >= Stopwatch.Frequency / 120;
    Rectangle viewport;
    bool held;
    public Viewer(string app, bool control, Action<ActionData> send, bool browser = false)
    {
        AutoScaleMode = AutoScaleMode.Dpi;
        this.send = send; this.control = control; this.browser = browser;
        AppName = app;
        Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath) ?? SystemIcons.Application;
        Text = app + (control ? " (interactive)" : " (view only)") + " — Window Relay";
        BackColor = Color.FromArgb(21, 25, 31);
        ClientSize = new Size(900, 600);
        MinimumSize = new Size(180, 100);
        StartPosition = FormStartPosition.CenterScreen;
        DoubleBuffered = true;
        ResizeRedraw = true;
    }
    // Our encoder produces baseline JPEG. Check the frame header before the
    // decoder allocates its pixel buffer, even when the sender is paired.
    internal static bool ValidFrame(ReadOnlySpan<byte> data)
    {
        if (data.Length < 4 || data[0] != 0xff || data[1] != 0xd8) return false;
        var rest = data[2..];
        while (rest.Length >= 4 && rest[0] == 0xff)
        {
            int size = BinaryPrimitives.ReadUInt16BigEndian(rest[2..]);
            if (size < 2 || size + 2 > rest.Length) return false;
            if (rest[1] == 0xc0)
            {
                return size >= 8 && rest[4] == 8 &&
                    Video.Fits(BinaryPrimitives.ReadUInt16BigEndian(rest[7..]),
                        BinaryPrimitives.ReadUInt16BigEndian(rest[5..]));
            }
            if (rest[1] is not (0xe0 or 0xdb or 0xc4 or 0xfe)) return false;
            rest = rest[(size + 2)..];
        }
        return false;
    }
    public bool Display(byte[] data)
    {
        ShowingStill = false;
        if (data.Length > 0 && data[0] == 1)
        {
            var size = Video.ReadSize(data);
            if (videoSize != size) StopVideo();
            if (videoSize.IsEmpty && image == null) Fit(size);
            videoSize = size;
            image?.Dispose();
            image = null;
            viewport = Viewport(size);
            return Video.Present(ref decoder, Handle, data, size, ClientSize, viewport);
        }
        StopVideo();
        if (!ValidFrame(data)) throw new InvalidDataException("Invalid JPEG frame.");
        using var ms = new MemoryStream(data, false);
        using var decoded = Image.FromStream(ms, false, true);
        if (!Video.Fits(decoded.Width, decoded.Height)) throw new InvalidDataException("Frame too large.");
        var old = image;
        image = new Bitmap(decoded);
        if (old == null && videoSize.IsEmpty) Fit(image.Size);
        old?.Dispose();
        Invalidate();
        return true;
    }
    internal bool ShowingStill { get; private set; }
    internal bool PresentStill(Size size, byte[] pixels)
    {
        if (!Visible || WindowState == FormWindowState.Minimized || !Video.Fits(size.Width, size.Height) ||
            pixels.Length != size.Width * size.Height * 4 || layout?.Pixels != size) return false;
        var dest = Viewport(size);
        if (Hardware)
        {
            var box = new Windows.Box { L = dest.Left, T = dest.Top, R = dest.Right, B = dest.Bottom };
            if (Video.PresentStill(decoder, pixels, pixels.Length, size.Width, size.Height, ClientSize.Width, ClientSize.Height, box) < 0)
                return false;
        }
        else
        {
            if (image?.Size != size) return false;
            var rgb = new Bitmap(size.Width, size.Height, System.Drawing.Imaging.PixelFormat.Format32bppRgb);
            var data = rgb.LockBits(new(Point.Empty, size), System.Drawing.Imaging.ImageLockMode.WriteOnly, rgb.PixelFormat);
            try { Marshal.Copy(pixels, 0, data.Scan0, pixels.Length); }
            finally { rgb.UnlockBits(data); }
            image.Dispose();
            image = rgb;
            Invalidate();
        }
        viewport = dest;
        ShowingStill = true;
        return true;
    }

    void Fit(Size size)
    {
        if (fitted) return;
        if (WindowState != FormWindowState.Normal) return;
        var a = Screen.FromControl(this).WorkingArea;
        if (Arrival is { } entry)
        {
            a = Screen.AllScreens.OrderBy(screen => entry.Side == Edge.Left ? screen.Bounds.Left : -screen.Bounds.Right)
                .First().WorkingArea;
            StartPosition = FormStartPosition.Manual;
            // Create the hidden viewer on the receiving monitor before asking
            // Windows for its per-monitor DPI. The dashboard can be elsewhere.
            Location = new(a.Left + Math.Max(0, (a.Width - Width) / 2), a.Top + Math.Max(0, (a.Height - Height) / 2));
        }
        if (layout is { } source) size = source.At(WindowLayout.DpiOf(Handle));
        // Fit once, without telling the sender to rearrange tabs or sidebars.
        var frame = localCaption ? Size - ClientSize : Size.Empty;
        Size = FitInside(size, a.Size - frame) + frame;
        if (Arrival is { } landing) Location = Landing(a, Size, landing.Side, landing.Height);
        else if (Visible) Location = new(a.Left + (a.Width - Width) / 2, a.Top + (a.Height - Height) / 2);
        fitted = true;
    }
    internal static Size FitInside(Size source, Size available)
    {
        var scale = Math.Min(1, Math.Min((double)available.Width / source.Width, (double)available.Height / source.Height));
        return new(Math.Max(1, (int)Math.Round(source.Width * scale)), Math.Max(1, (int)Math.Round(source.Height * scale)));
    }
    Rectangle Viewport(Size size)
    {
        // NVENC rounds each axis up to an even number. Avoid a one-pixel
        // letterbox along a native-sized tab strip.
        if (Math.Abs(ClientSize.Width - size.Width) <= 1 && Math.Abs(ClientSize.Height - size.Height) <= 1)
            return ClientRectangle;
        double scale = Math.Min((double)ClientSize.Width / size.Width, (double)ClientSize.Height / size.Height);
        int w = Math.Max(1, (int)Math.Round(size.Width * scale)), h = Math.Max(1, (int)Math.Round(size.Height * scale));
        return new Rectangle((ClientSize.Width - w) / 2, (ClientSize.Height - h) / 2, w, h);
    }
    protected override void OnPaintBackground(PaintEventArgs e) { if (!Hardware) base.OnPaintBackground(e); }
    protected override void OnPaint(PaintEventArgs e)
    {
        if (image == null) return;
        viewport = Viewport(image.Size);
        if (viewport.Size == image.Size)
        {
            e.Graphics.DrawImageUnscaled(image, viewport.Location);
            return;
        }
        e.Graphics.InterpolationMode = InterpolationMode.Bilinear;
        e.Graphics.DrawImage(image, viewport);
    }
    // Sample the pixel center so the sender's integer conversion doesn't
    // shift most clicks one pixel up and left when displaying at 1:1.
    internal static int Coordinate(int point, int offset, int size) =>
        (int)Math.Clamp(((long)(point - offset) * 65536 + 32768) / size, 0, 65535);

    // Only input addressed to the foreground viewer can leave this PC.
    // A queued key or wheel message may arrive after Alt+Tab.
    bool AcceptsInput => control && !viewport.IsEmpty && ContainsFocus && Windows.GetForegroundWindow() == Handle;
    void Pointer(ActionCode kind, Point p, int value = 0)
    {
        if (!AcceptsInput || (!held && !viewport.Contains(p))) return;
        send(new ActionData(kind, Coordinate(p.X, viewport.Left, viewport.Width),
            Coordinate(p.Y, viewport.Top, viewport.Height), value));
    }
    // Send immediately up to 120 Hz. If motion stops between samples,
    // deliver the final position once and leave no timer running.
    void FlushMove()
    {
        mouseTail?.Stop();
        lastMove = Stopwatch.GetTimestamp();
        Pointer(ActionCode.Move, latest, held && !asMiddle ? 1 : 0);
    }
    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (!AcceptsInput) return;
        latest = e.Location;
        if (MoveDue(Stopwatch.GetTimestamp() - lastMove)) { FlushMove(); return; }
        if (mouseTail == null)
        {
            mouseTail = new() { Interval = 9 };
            mouseTail.Tick += (_, _) => FlushMove();
        }
        mouseTail.Start();
    }
    protected override void OnDeactivate(EventArgs e)
    {
        mouseTail?.Stop();
        if (held || asMiddle)
        {
            if (!viewport.IsEmpty)
                send(new(asMiddle ? ActionCode.MiddleUp : ActionCode.LeftUp, Coordinate(latest.X, viewport.Left, viewport.Width),
                    Coordinate(latest.Y, viewport.Top, viewport.Height)));
            asMiddle = held = false;
        }
        base.OnDeactivate(e);
    }
    internal bool Shortcut(Keys keys)
    {
        if (!browser || !AcceptsInput) return false;
        var action = BrowserKeys.Map(keys);
        if (action == BrowserAction.None) return false;
        send(new(ActionCode.Browser, Value: (int)action));
        return true;
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == Keys.F10) { ToggleCaption(); return true; }
        return Shortcut(keyData) || base.ProcessCmdKey(ref msg, keyData);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        mouseTail?.Stop();
        if (!AcceptsInput || !viewport.Contains(e.Location)) return;
        latest = e.Location;
        if (e.Button == MouseButtons.Left)
        {
            asMiddle = browser && ModifierKeys == Keys.Control;
            held = true;
            Pointer(asMiddle ? ActionCode.MiddleDown : e.Clicks == 2 ? ActionCode.DoubleClick : ActionCode.LeftDown, e.Location);
        }
        if (e.Button == MouseButtons.Right) Pointer(ActionCode.RightDown, e.Location);
        if (e.Button == MouseButtons.Middle) Pointer(ActionCode.MiddleDown, e.Location);
        if (e.Button == MouseButtons.XButton1) Shortcut(Keys.BrowserBack);
        if (e.Button == MouseButtons.XButton2) Shortcut(Keys.BrowserForward);
    }
    protected override void OnMouseUp(MouseEventArgs e)
    {
        mouseTail?.Stop();
        if (e.Button == MouseButtons.Left && held)
        {
            Pointer(asMiddle ? ActionCode.MiddleUp : ActionCode.LeftUp, e.Location);
            held = asMiddle = false;
        }
        if (e.Button == MouseButtons.Right) Pointer(ActionCode.RightUp, e.Location);
        if (e.Button == MouseButtons.Middle) Pointer(ActionCode.MiddleUp, e.Location);
    }
    protected override void OnMouseWheel(MouseEventArgs e)
    {
        if (ModifierKeys == Keys.Control && browser)
        {
            Shortcut(Keys.Control | (e.Delta > 0 ? Keys.Add : Keys.Subtract));
            return;
        }
        Pointer(ActionCode.Wheel, e.Location, e.Delta);
    }
    protected override bool IsInputKey(Keys k) => ActionData.Navigation((int)(k & Keys.KeyCode)) || base.IsInputKey(k);
    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (AcceptsInput && e.Modifiers == Keys.None && ActionData.Navigation(e.KeyValue))
        { send(new ActionData(ActionCode.Key, Value: e.KeyValue)); e.SuppressKeyPress = true; }
    }
    protected override void OnKeyPress(KeyPressEventArgs e)
    {
        if (AcceptsInput && (ModifierKeys & (Keys.Alt | Keys.Control)) == 0 && !char.IsControl(e.KeyChar))
            send(new ActionData(ActionCode.Text, Value: e.KeyChar));
    }
    protected override void Dispose(bool disposing) { if (disposing) { mouseTail?.Dispose(); resizeDelay?.Dispose(); StopVideo(); image?.Dispose(); } base.Dispose(disposing); }
}
