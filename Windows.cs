using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace WindowRelay;

internal enum Edge { Right, Left }
internal record WindowKey(nint Handle, uint Pid, string App);

internal static class Windows
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct Box { public int L, T, R, B; public Rectangle Rect => Rectangle.FromLTRB(L, T, R, B); }
    [StructLayout(LayoutKind.Sequential)]
    struct GuiInfo
    {
        public int Size, Flags;
        public nint Active, Focus, Capture, Menu, Move, Caret;
        public Box CaretRect;
    }
    [DllImport("user32.dll")] internal static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] static extern nint GetShellWindow();
    [DllImport("shell32.dll")] static extern int SHQueryUserNotificationState(out int state);

    // Windows can report exclusive fullscreen directly. Borderless windows
    // need a geometry check. Never open a handle to the foreground process.
    internal static bool Fullscreen()
    {
        if (SHQueryUserNotificationState(out int state) == 0 && state is 3 or 4) return true;
        nint w = GetForegroundWindow();
        if (w == 0 || w == GetShellWindow() || !IsWindowVisible(w) || IsIconic(w)) return false;
        GetWindowThreadProcessId(w, out uint pid);
        if (pid == Environment.ProcessId) return false;
        var name = new StringBuilder(32);
        GetClassName(w, name, name.Capacity);
        if (name.ToString() is "WorkerW" or "Progman") return false;
        return Covers(Frame(w), Screen.FromHandle(w).Bounds);
    }
    [DllImport("user32.dll")] static extern bool GetGUIThreadInfo(uint tid, ref GuiInfo info);
    [DllImport("user32.dll")] internal static extern uint GetWindowThreadProcessId(nint w, out uint pid);
    [DllImport("user32.dll")] internal static extern bool IsWindowVisible(nint w);
    [DllImport("user32.dll")] internal static extern bool IsIconic(nint w);
    [DllImport("user32.dll")] internal static extern bool IsZoomed(nint w);
    [DllImport("user32.dll")] internal static extern nint GetAncestor(nint w, int flags);
    [DllImport("user32.dll")] static extern nint GetWindow(nint w, int relation);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] static extern int Style(nint w, int index);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(nint w, StringBuilder name, int max);
    [DllImport("user32.dll")] internal static extern bool GetWindowRect(nint w, out Box box);
    [DllImport("user32.dll")] internal static extern bool GetClientRect(nint w, out Box box);
    [DllImport("user32.dll")] internal static extern bool ClientToScreen(nint w, ref Point p);
    [DllImport("user32.dll")] static extern bool GetWindowDisplayAffinity(nint w, out uint affinity);
    [DllImport("user32.dll")] internal static extern bool SetWindowPos(nint w, nint after, int x, int y, int cx, int cy, uint flags);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(nint w, int attr, out Box box, int size);
    [DllImport("dwmapi.dll", EntryPoint = "DwmGetWindowAttribute")] static extern int Attribute(nint w, int attr, out int value, int size);
    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int vk);

    public static bool Down(int vk) => GetAsyncKeyState(vk) < 0;
    public static bool Dragging(out nint hwnd)
    {
        GuiInfo g = new() { Size = Marshal.SizeOf<GuiInfo>() };
        hwnd = 0;
        if (!GetGUIThreadInfo(0, ref g) || (g.Flags & 2) == 0 || g.Move == 0 || !Down(1)) return false;
        hwnd = g.Move;
        return true;
    }

    public static Rectangle Bounds(nint hwnd)
        => GetWindowRect(hwnd, out var b) ? b.Rect : Rectangle.Empty;

    public static Rectangle Frame(nint hwnd)
        => DwmGetWindowAttribute(hwnd, 9, out var f, 16) == 0 ? f.Rect : Bounds(hwnd);

    public static bool Same(WindowKey key) =>
        GetWindowThreadProcessId(key.Handle, out var pid) != 0 && pid == key.Pid;

    public static bool Covers(Rectangle r, Rectangle monitor) =>
        r.Left <= monitor.Left + 2 && r.Top <= monitor.Top + 2 &&
        r.Right >= monitor.Right - 2 && r.Bottom >= monitor.Bottom - 2;

    public static bool AtEdge(Edge edge, Rectangle screen, Point p)
    {
        int dist = edge == Edge.Left ? p.X - screen.Left : screen.Right - 1 - p.X;
        return dist is >= 0 and < 56 && p.Y > screen.Top + 60 && p.Y < screen.Bottom - 60;
    }

    public static string AppName(string name) => name switch
    {
        "chrome" => "Google Chrome",
        "helium" => "Helium",
        "discord" => "Discord",
        "discordcanary" => "Discord Canary",
        "discordptb" => "Discord PTB",
        "code" => "Visual Studio Code",
        _ => name + ".exe"
    };
    public static string Normalize(string s)
    {
        var name = Path.GetFileName(s.Trim().Trim('"')).ToLowerInvariant();
        return name.EndsWith(".exe", StringComparison.Ordinal) ? name[..^4] : name;
    }
    // Keep the competitive games and Windows shell surfaces out of handoffs.
    // These names are a safeguard against mistakes, not publisher verification.
    static readonly HashSet<string> Excluded = new(StringComparer.OrdinalIgnoreCase)
    {
        "valorant", "valorant-win64-shipping", "cs2", "r5apex", "r5apex_dx12",
        "windowrelay", "lockapp", "logonui", "consent", "credentialuibroker",
        "shellexperiencehost", "startmenuexperiencehost", "searchhost", "textinputhost"
    };
    public static bool Allowed(string name, IEnumerable<string> denied) =>
        Offer.Valid(name) && !Excluded.Contains(name) &&
        !denied.Any(entry => string.Equals(Normalize(entry), name, StringComparison.OrdinalIgnoreCase) ||
            (name.Equals("helium", StringComparison.OrdinalIgnoreCase) && Normalize(entry) == "chrome"));

    public static WindowKey? Identify(nint w, IEnumerable<string> denied)
    {
        if (w == 0 || GetWindowThreadProcessId(w, out uint pid) == 0 || pid == Environment.ProcessId || !AppWindow(w)) return null;
        try
        {
            using var p = Process.GetProcessById((int)pid);
            var app = p.ProcessName.ToLowerInvariant();
            if (!Allowed(app, denied)) return null;
            // The Windows Helium build uses chrome.exe. Resolve only its
            // local install suffix. No executable path is sent to the peer.
            if (app == "chrome" && p.MainModule?.FileName.EndsWith(
                @"\Helium\Application\chrome.exe", StringComparison.OrdinalIgnoreCase) == true)
            {
                app = "helium";
                if (!Allowed(app, denied)) return null;
            }
            WindowKey key = new(w, pid, app);
            return Eligible(key) ? key : null;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        { return null; }
    }

    // Only route a point to a visible browser popup owned by this exact frame.
    // Never use an arbitrary screen hit as an input target.
    internal static nint PopupAt(WindowKey key, Point screenPoint)
    {
        if (!BrowserKeys.Supports(key.App) || !BrowserFrame(key.Handle)) return 0;
        nint hit = 0, w = key.Handle;
        for (int i = 0; i < 48; i++)
        {
            w = GetWindow(w, 3); // GW_HWNDPREV, towards the top of the stack
            if (w == 0 || w == key.Handle) break;
            if (!IsWindowVisible(w) || IsIconic(w) || !Bounds(w).Contains(screenPoint)) continue;
            int exStyle = Style(w, -20);
            if ((Style(w, -16) & 0x80000000) == 0 && (exStyle & 0x80) == 0) break;
            if (GetWindowThreadProcessId(w, out uint pid) == 0 || pid != key.Pid ||
                GetAncestor(w, 3) != key.Handle || (exStyle & 0x20) != 0 || !BrowserFrame(w) ||
                Attribute(w, 14, out var cloaked, 4) != 0 || cloaked != 0 ||
                !GetWindowDisplayAffinity(w, out var affinity) || affinity != 0) continue;
            hit = w;
        }
        return hit;
    }

    internal static bool BrowserFrame(nint w)
    {
        var name = new StringBuilder(64);
        return GetClassName(w, name, name.Capacity) > 0 && name.ToString() == "Chrome_WidgetWin_1";
    }

    static bool AppWindow(nint w)
    {
        if (!IsWindowVisible(w) || IsIconic(w) || GetAncestor(w, 2) != w || GetWindow(w, 4) != 0 ||
            w == GetShellWindow() || (Style(w, -16) & 0x40000000) != 0 ||
            (Style(w, -20) & 0x08000080) != 0) return false;
        var c = new StringBuilder(128);
        return GetClassName(w, c, c.Capacity) > 0 && c.ToString() is not
            ("Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "#32768" or "tooltips_class32");
    }

    public static bool Eligible(WindowKey key)
    {
        var w = key.Handle;
        if (!Same(key) || !AppWindow(w)) return false;
        if (Attribute(w, 14, out var cloaked, 4) != 0 || cloaked != 0) return false;
        if (!GetWindowDisplayAffinity(w, out var affinity) || affinity != 0) return false;
        var rect = Frame(w);
        return rect.Width is >= 180 and <= 8192 && rect.Height is >= 100 and <= 8192 &&
            (long)rect.Width * rect.Height <= 18_000_000 && !Screen.AllScreens.Any(s => Covers(rect, s.Bounds));
    }

    internal static bool ResizeFrame(WindowKey key, Size target)
    {
        if (!Eligible(key) || IsZoomed(key.Handle) || (Style(key.Handle, -16) & 0x40000) == 0 ||
            target.Width is < 240 or > 8192 || target.Height is < 120 or > 8192) return false;
        var outer = Bounds(key.Handle);
        var frame = Frame(key.Handle);
        // A high-DPI source needs more layout pixels than the stream carries.
        // Bound the app surface separately from the 1920 x 1200 video budget.
        double scale = Math.Min(1, Math.Min(3840d / target.Width, 2400d / target.Height));
        int width = (int)Math.Round(target.Width * scale) + outer.Width - frame.Width;
        int height = (int)Math.Round(target.Height * scale) + outer.Height - frame.Height;
        if (width < 180 || height < 100 || width > 3968 || height > 2528) return false;
        return SetWindowPos(key.Handle, 0, 0, 0, width, height, 0x4016); // async, keep position, z-order and focus
    }

    public static bool Move(nint hwnd, Point point) =>
        SetWindowPos(hwnd, 0, point.X, point.Y, 0, 0, 0x0015 | 0x4000); // no resize, activation, or z-order change
}
