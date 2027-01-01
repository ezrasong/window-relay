using System.Runtime.InteropServices;
using System.Text;
using W = System.Windows;

namespace WindowRelay;

public partial class PanelView
{
    internal Func<PageLink, bool>? SendPage;
    PageLink? received;
    W.Point? dragOrigin;

    void WirePages()
    {
        PasteSend.Click += (_, _) =>
        {
            try { SendAddress(W.Clipboard.GetText()); }
            catch (COMException) { PageNote.Text = "Clipboard unavailable. Try dragging the address."; }
        };
        PageDrop.DragOver += (_, e) =>
        {
            e.Handled = true;
            e.Effects = W.DragDropEffects.None;
            if (Only || !e.Data.GetDataPresent(W.DataFormats.UnicodeText)) return;
            e.Effects = e.AllowedEffects & W.DragDropEffects.Copy;
            if (e.Effects == W.DragDropEffects.None) e.Effects = e.AllowedEffects & W.DragDropEffects.Link;
        };
        PageDrop.Drop += (_, e) =>
        {
            e.Handled = true;
            if (Only) return;
            try { SendAddress(e.Data.GetData(W.DataFormats.UnicodeText) as string ?? ""); }
            catch (COMException) { PageNote.Text = "Copy the address and use Paste and send."; }
        };
        PageTitle.MouseLeftButtonDown += (_, e) => dragOrigin = e.GetPosition(PageTitle);
        PageTitle.MouseLeftButtonUp += (_, _) => dragOrigin = null;
        PageTitle.MouseMove += (_, e) =>
        {
            if (received == null || dragOrigin is not { } start || e.LeftButton != System.Windows.Input.MouseButtonState.Pressed) return;
            var delta = e.GetPosition(PageTitle) - start;
            if (Math.Abs(delta.X) < W.SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(delta.Y) < W.SystemParameters.MinimumVerticalDragDistance) return;
            dragOrigin = null;
            var address = received.Address;
            var data = new W.DataObject();
            data.SetText(address);
            using var url = new MemoryStream(Encoding.Unicode.GetBytes(address + "\0"));
            data.SetData("UniformResourceLocatorW", url);
            try { W.DragDrop.DoDragDrop(PageTitle, data, W.DragDropEffects.Copy | W.DragDropEffects.Link); }
            catch (COMException) { PageHelp.Text = "Drag unavailable. Use Copy link instead."; }
        };
        CopyLink.Click += (_, _) =>
        {
            if (received == null) return;
            try { W.Clipboard.SetText(received.Address); PageHelp.Text = "Copied. Paste in the browser address bar."; }
            catch (COMException) { PageHelp.Text = "Clipboard unavailable. Try again."; }
        };
        ClearLink.Click += (_, _) => ReceivePage(null);
    }

    internal void SendAddress(string text)
    {
        if (Only || !PageDrop.IsEnabled || PageDrop.Visibility != W.Visibility.Visible) return;
        var page = PageLink.Parse(text.Trim());
        PageNote.Text = page == null ? "Use one http or https address without credentials." :
            SendPage?.Invoke(page) == true ? "Sent " + page.Host : "Sharing unavailable. Check the connection.";
    }

    internal void ReceivePage(PageLink? page)
    {
        dragOrigin = null;
        received = page;
        PageTitle.Text = page?.Address ?? "";
        PageTitle.ToolTip = page?.Address;
        PageHelp.Text = "Drag the link to your browser’s tab strip.";
        Show(PageInbox, page != null);
    }

    internal void DisplayPages(bool active)
    {
        Show(PageDrop, active && !Only);
        if (active) return;
        ReceivePage(null);
        PageNote.Text = "Drop a web address here to send it.";
    }
}
