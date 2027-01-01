namespace WindowRelay;

// These are protocol values, never native message IDs supplied by the peer.
internal enum BrowserAction
{
    None, Address, NewTab, CloseTab, Reopen, Next, Previous, Reload, Back, Forward,
    Copy, Cut, Paste, Find, FindNext, FindPrevious, ZoomIn, ZoomOut, ActualSize,
    Tab1, Tab2, Tab3, Tab4, Tab5, Tab6, Tab7, Tab8, LastTab
}

internal static class BrowserKeys
{
    public static bool Supports(string app) => app is "chrome" or "helium" or "chromium";

    public static BrowserAction Map(Keys keys)
    {
        var key = keys & Keys.KeyCode;
        var modifiers = keys & Keys.Modifiers;
        if (modifiers == Keys.Control && key is >= Keys.D1 and <= Keys.D9)
            return BrowserAction.Tab1 + (key - Keys.D1);
        const Keys ctrl = Keys.Control, shift = Keys.Shift, alt = Keys.Alt;
        return keys switch
        {
            (ctrl | Keys.L) or (alt | Keys.D) => BrowserAction.Address,
            (ctrl | Keys.T) => BrowserAction.NewTab,
            (ctrl | Keys.W) => BrowserAction.CloseTab,
            (ctrl | shift | Keys.T) => BrowserAction.Reopen,
            (ctrl | Keys.Tab) or (ctrl | Keys.PageDown) => BrowserAction.Next,
            (ctrl | shift | Keys.Tab) or (ctrl | Keys.PageUp) => BrowserAction.Previous,
            (ctrl | Keys.R) or Keys.F5 or Keys.BrowserRefresh => BrowserAction.Reload,
            (alt | Keys.Left) or Keys.BrowserBack => BrowserAction.Back,
            (alt | Keys.Right) or Keys.BrowserForward => BrowserAction.Forward,
            (ctrl | Keys.C) => BrowserAction.Copy,
            (ctrl | Keys.X) => BrowserAction.Cut,
            (ctrl | Keys.V) => BrowserAction.Paste,
            (ctrl | Keys.F) => BrowserAction.Find,
            Keys.F3 or (ctrl | Keys.G) => BrowserAction.FindNext,
            (shift | Keys.F3) or (ctrl | shift | Keys.G) => BrowserAction.FindPrevious,
            (ctrl | Keys.Oemplus) or (ctrl | shift | Keys.Oemplus) or (ctrl | Keys.Add) => BrowserAction.ZoomIn,
            (ctrl | Keys.OemMinus) or (ctrl | Keys.Subtract) => BrowserAction.ZoomOut,
            (ctrl | Keys.D0) or (ctrl | Keys.NumPad0) => BrowserAction.ActualSize,
            _ => BrowserAction.None
        };
    }

    // Chromium's Windows menu command IDs (chrome/app/chrome_command_ids.h).
    // Only use these with a recognized Chromium browser top-level window.
    public static int MenuCommand(BrowserAction action) => action switch
    {
        BrowserAction.Address => 39001,
        BrowserAction.NewTab => 34014,
        BrowserAction.CloseTab => 34015,
        BrowserAction.Next => 34016,
        BrowserAction.Previous => 34017,
        >= BrowserAction.Tab1 and <= BrowserAction.LastTab => 34018 + (action - BrowserAction.Tab1),
        BrowserAction.Reopen => 34028,
        BrowserAction.Cut => 36000,
        BrowserAction.Copy => 36001,
        BrowserAction.Paste => 36003,
        BrowserAction.Find => 37000,
        BrowserAction.FindNext => 37001,
        BrowserAction.FindPrevious => 37002,
        BrowserAction.ZoomIn => 38001,
        BrowserAction.ActualSize => 38002,
        BrowserAction.ZoomOut => 38003,
        _ => 0
    };
}
