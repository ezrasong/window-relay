using System.Runtime.InteropServices;

namespace WindowRelay;

internal sealed partial class Viewer
{
    // Keep the normal Windows taskbar, system menu and sizing behavior. The
    // stream already contains its own caption, including custom tab strips.
    bool localCaption, changingFrame;

    internal void ToggleCaption()
    {
        if (WindowState == FormWindowState.Minimized) return;
        var content = ClientSize;
        changingFrame = true;
        try
        {
            localCaption = !localCaption;
            Windows.SetWindowPos(Handle, 0, 0, 0, 0, 0, 0x37); // frame changed, keep bounds and focus
            if (WindowState == FormWindowState.Normal)
            {
                var area = Screen.FromControl(this).WorkingArea;
                var frame = Size - ClientSize;
                var size = FitInside(content, area.Size - frame) + frame;
                Bounds = new Rectangle(
                    Math.Clamp(Left, area.Left, Math.Max(area.Left, area.Right - size.Width)),
                    Math.Clamp(Top, area.Top, Math.Max(area.Top, area.Bottom - size.Height)),
                    size.Width, size.Height);
            }
            Invalidate();
        }
        finally { changingFrame = false; }
    }

    internal static int HitTest(Point p, Size size, int grip, bool alt)
    {
        bool left = p.X < grip, right = p.X >= size.Width - grip;
        if (p.Y < grip) return left ? 13 : right ? 14 : 12;
        if (p.Y >= size.Height - grip) return left ? 16 : right ? 17 : 15;
        if (left || right) return left ? 10 : 11;
        return alt ? 2 : 1; // HTCAPTION only on Alt+drag, never guess where tabs end
    }

    protected override void WndProc(ref Message m)
    {
        if (!localCaption)
        {
            switch (m.Msg)
            {
                case 0x83 when m.WParam != 0: // WM_NCCALCSIZE
                    if (Windows.IsZoomed(m.HWnd))
                    {
                        // The outer resize handles extend past the monitor when maximized.
                        var rect = Marshal.PtrToStructure<Windows.Box>(m.LParam).Rect;
                        var area = Screen.FromRectangle(rect).WorkingArea;
                        var visible = Rectangle.Intersect(rect, area);
                        if (!visible.IsEmpty)
                            Marshal.StructureToPtr(new Windows.Box
                            {
                                L = visible.Left,
                                T = visible.Top,
                                R = visible.Right,
                                B = visible.Bottom
                            }, m.LParam, false);
                    }
                    m.Result = 0;
                    return;
                case 0x84: // WM_NCHITTEST, signed coordinates on secondary displays
                    var p = PointToClient(new Point((short)m.LParam, (short)(m.LParam >> 16)));
                    int grip = Windows.IsZoomed(m.HWnd) ? 0 : LogicalToDeviceUnits(4);
                    m.Result = HitTest(p, ClientSize, grip, ModifierKeys == Keys.Alt);
                    return;
                case 0x86: // WM_NCACTIVATE, suppress the default caption repaint
                    m.LParam = -1;
                    break;
            }
        }
        base.WndProc(ref m);
    }
}
