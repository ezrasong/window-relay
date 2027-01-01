global using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Windows.Automation;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using W = System.Windows;
using Media = System.Windows.Media;
using Ui = System.Windows.Controls;

namespace WindowRelay;

internal enum ScreenStep { Connect, Options, Pairing, Verify, Waiting, Choose, Receive, Share, View }

internal sealed record WindowRow(WindowKey Key, string Title)
{
    public string Glyph => Key.App switch { "code" => "\uE943", "chrome" => "\uE774", _ => "\uE737" };
    public string App => Windows.AppName(Key.App);
    public string DisplayTitle
    {
        get
        {
            foreach (var separator in new[] { " – ", " - ", " — " })
                if (Title.EndsWith(separator + App, StringComparison.OrdinalIgnoreCase) && Title.Length > App.Length + separator.Length)
                    return Title[..^(App.Length + separator.Length)];
            return Title;
        }
    }
    public override string ToString() => App + " — " + DisplayTitle;
}

public partial class PanelView : Ui.UserControl
{
    internal ScreenStep Step { get; private set; }
    internal bool Hosting => Host.IsChecked == true;
    internal bool Only => Receive.IsChecked == true;
    internal int FrameRate
    {
        get => int.Parse((string)Rates.Children.OfType<Ui.RadioButton>().First(r => r.IsChecked == true).Content);
        set => Rates.Children.OfType<Ui.RadioButton>().First(r => (string)r.Content == Video.Rate(value).ToString()).IsChecked = true;
    }
    internal bool AllowInput => Input.IsChecked == true && !Only;
    internal Edge Side => LeftEdge.IsChecked == true ? Edge.Left : Edge.Right;
    internal string RemoteIp = "";
    internal string LocalAddress = "";
    internal event Action? Next, Cancel, OpenSettings, PickAddress, Reload;
    internal static bool IsDark => !W.SystemParameters.HighContrast &&
        Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
            "AppsUseLightTheme", 1) is 0;

    public PanelView()
    {
        InitializeComponent();
        WirePages();
        Theme(IsDark);
        Primary.Click += (_, _) => Next?.Invoke();
        Secondary.Click += (_, _) => Cancel?.Invoke();
        Back.Click += (_, _) => Cancel?.Invoke();
        Settings.Click += (_, _) => OpenSettings?.Invoke();
        Remember.Checked += (_, _) =>
        {
            bool tab = Switcher.IsChecked == true;
            Show(RestoreOptions, tab || AllowInput);
            RestoreHint.Text = (tab, AllowInput) switch
            {
                (true, true) => "Let the other PC open and control any eligible window through Alt+Tab on future connections.",
                (true, false) when Only => "Show the other PC’s windows in Alt+Tab on future connections.",
                (true, false) => "Let the other PC open eligible windows through Alt+Tab on future connections.",
                _ => "Let the other PC control windows you share on future connections."
            };
            RestoreOptions.Dispatcher.BeginInvoke(() => { if (RestoreOptions.IsVisible) RestoreOptions.BringIntoView(); });
        };
        Remember.Unchecked += (_, _) => { RestoreAccess.IsChecked = false; Show(RestoreOptions, false); };
        Address.Click += (_, _) => PickAddress?.Invoke();
        Refresh.Click += (_, _) => Reload?.Invoke();
        Copy.Click += (_, _) => CopyAddress();
        CopyPending.Click += (_, _) => CopyAddress();
        Host.Checked += (_, _) => Role();
        Join.Checked += (_, _) => Role();
        SegmentKeys(Host, Join);
        SegmentKeys(LeftEdge, RightEdge);
        SegmentKeys(Rates.Children.OfType<Ui.RadioButton>().ToArray());
        Receive.Checked += (_, _) => Permissions();
        Receive.Unchecked += (_, _) => Permissions();
        Peer.TextChanged += (_, _) =>
        {
            Show(Placeholder, Peer.Text.Length == 0);
            AddressFeedback("");
            if (Step == ScreenStep.Connect) Feedback("");
        };
        Peer.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && Step == ScreenStep.Connect && !Hosting)
            { e.Handled = true; Next?.Invoke(); }
        };
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape && Step is ScreenStep.Options or ScreenStep.Pairing or ScreenStep.Verify or ScreenStep.Waiting)
            { e.Handled = true; Cancel?.Invoke(); }
        };
        Choices.SelectionChanged += (_, _) => { if (Step == ScreenStep.Choose) Primary.IsEnabled = Choices.SelectedItem != null; };
        Choices.MouseDoubleClick += (_, e) =>
        {
            if (Step == ScreenStep.Choose && e.OriginalSource is W.DependencyObject target &&
                Ui.ItemsControl.ContainerFromElement(Choices, target) is Ui.ListBoxItem)
                Next?.Invoke();
        };
        Choices.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && Step == ScreenStep.Choose && Choices.SelectedItem != null)
            { e.Handled = true; Next?.Invoke(); }
        };
        Permissions();
        Present(ScreenStep.Connect);
    }

    static void SegmentKeys(params Ui.RadioButton[] options)
    {
        void Navigate(object sender, System.Windows.Input.KeyEventArgs e)
        {
            if (Keyboard.Modifiers != ModifierKeys.None || e.Key is not (Key.Left or Key.Right)) return;
            int index = Array.IndexOf(options, (Ui.RadioButton)sender);
            var option = options[Math.Clamp(index + (e.Key == Key.Left ? -1 : 1), 0, options.Length - 1)];
            option.IsChecked = true;
            option.Focus();
            e.Handled = true;
        }
        foreach (var option in options) option.PreviewKeyDown += Navigate;
    }

    internal void Theme(bool dark)
    {
        bool high = W.SystemParameters.HighContrast;
        void Set(string name, string light, string night, Media.Color contrast)
        {
            var brush = new Media.SolidColorBrush(high ? contrast : (Media.Color)Media.ColorConverter.ConvertFromString(dark ? night : light));
            brush.Freeze(); Resources[name] = brush;
        }
        var paper = W.SystemColors.WindowColor;
        var ink = W.SystemColors.WindowTextColor;
        Set("Paper", "#F7F8FA", "#202124", paper);
        Set("Footer", "#F0F2F5", "#1B1C1F", paper);
        Set("Panel", "#FFFFFF", "#2B2C30", paper);
        Set("Ink", "#171B24", "#F5F6F8", ink);
        Set("Secondary", "#525C6C", "#BBC1CC", ink);
        Set("Track", "#E6E9EF", "#16171A", paper);
        Set("Selected", "#FFFFFF", "#393B41", W.SystemColors.ControlColor);
        Set("Outline", "#CBD0D9", "#52545C", ink);
        Set("SwitchOutline", "#808895", "#9498A1", ink);
        Set("Rule", "#DDE1E8", "#3E4046", ink);
        Set("Hover", "#0C122039", "#10FFFFFF", Media.Colors.Transparent);
        Set("Highlight", "#EAF2FF", "#253851", paper);
        Set("Accent", "#145DC9", "#89BDFF", W.SystemColors.HighlightColor);
        Set("OnAccent", "#FFFFFF", "#071E35", W.SystemColors.HighlightTextColor);
        Set("Good", "#15764B", "#63D59E", ink);
        Set("Error", "#AE2538", "#FFA5A9", ink);
    }
    static void Show(W.UIElement e, bool show) => e.Visibility = show ? W.Visibility.Visible : W.Visibility.Collapsed;
    void Permissions()
    {
        Switcher.IsChecked = false;
        SwitchHint.Text = Only ? "Show the other PC’s available apps in Alt+Tab." :
            "Let the other PC list and open any eligible window, including new ones.";
        if (Only) Input.IsChecked = false;
        Input.IsEnabled = !Only;
        BrowserMenus.IsEnabled = !Only && OperatingSystem.IsWindowsVersionAtLeast(10, 0, 26100);
        if (!BrowserMenus.IsEnabled) BrowserMenus.IsChecked = false;
        InputHint.Text = Only ? "Unavailable in receive-only mode." : "Let the other PC click and type in your shared window.";
    }
    internal void SetAddress(string address, string adapter)
    {
        LocalAddress = address;
        LocalIp.Text = address == "" ? "Find a network" : address;
        Adapter.Text = adapter;
        Copy.IsEnabled = address != "";
        AutomationProperties.SetName(Address, "Choose network adapter. " + address + " " + adapter);
        if (Step == ScreenStep.Connect) Role();
    }
    int copyVersion;
    async void CopyAddress()
    {
        try
        {
            W.Clipboard.SetText(LocalAddress);
            int version = ++copyVersion;
            CopyText.Text = "Copied"; CopyPending.Content = "Copied";
            await Task.Delay(1700);
            if (version == copyVersion) { CopyText.Text = "Copy"; CopyPending.Content = "Copy address"; }
        }
        catch (COMException) { Feedback("Clipboard is busy. Type the address on the other PC.", true); }
    }
    void Role()
    {
        AddressFeedback("");
        Show(Local, Hosting); Show(Remote, !Hosting);
        Hint.Text = Hosting ? "Start a session here, then join from the other PC." : "Choose Join session to find the host on your network.";
        Primary.Content = Hosting ? "Host session" : "Join session";
        Primary.IsEnabled = !Hosting || LocalAddress != "";
        Feedback(Hosting && LocalAddress == "" ? "Connect to your private network, then choose Find a network." : "", true);
    }
    internal void AddressFeedback(string text)
    {
        AddressError.Text = text;
        Show(AddressError, text != "");
        AutomationProperties.SetHelpText(Peer, text);
        if (text == "") return;
        Peer.Focus();
        Peer.SelectAll();
        AddressError.Dispatcher.BeginInvoke(() => AddressError.BringIntoView());
    }
    internal void Feedback(string text, bool error = false)
    {
        Notice.Text = text;
        Notice.SetResourceReference(ForegroundProperty, error ? "Error" : "Secondary");
        Show(Notice, text != "");
        if (error && text != "") Notice.Dispatcher.BeginInvoke(() => Notice.BringIntoView());
    }
    internal void UpdateChoices(List<WindowRow> rows)
    {
        var last = (Choices.SelectedItem as WindowRow)?.Key;
        Choices.ItemsSource = rows;
        // Refresh must never substitute a different window for the user's selection.
        Choices.SelectedItem = rows.FirstOrDefault(x => x.Key == last);
        Show(Choices, rows.Count != 0); Show(Empty, rows.Count == 0);
        Show(DragHelp, rows.Count != 0);
        Empty.Text = "Open an app outside fullscreen, then select Refresh. Check Blocked apps in Settings if a window is missing.";
        if (Step == ScreenStep.Choose) Primary.IsEnabled = Choices.SelectedItem != null;
    }
    internal void Codes(string pair)
    {
        var lines = pair.Split('\n');
        static string Groups(string s) => string.Join(" ", s.Chunk(4).Select(chars => new string(chars)));
        HostCode.Text = Groups(lines[0]);
        JoinCode.Text = Groups(lines[1]);
    }
    internal void Present(ScreenStep step, string? app = null, bool starting = false)
    {
        Step = step;
        Scroll.ScrollToHome();
        Feedback("");
        Show(Settings, step == ScreenStep.Connect);
        Show(WakeNow, step == ScreenStep.Connect && WakeLan.Normalize(WakeTarget.Text) != "");
        Show(Back, step == ScreenStep.Options);
        Show(ConnectPage, step == ScreenStep.Connect);
        Show(Preferences, step == ScreenStep.Options);
        Show(Pending, step is ScreenStep.Pairing or ScreenStep.Waiting);
        Show(Verify, step == ScreenStep.Verify);
        Show(Connected, step == ScreenStep.Choose);
        Show(Live, step is ScreenStep.Receive or ScreenStep.Share or ScreenStep.View);
        bool active = step is ScreenStep.Choose or ScreenStep.Receive or ScreenStep.Share or ScreenStep.View;
        DisplayPages(active);
        bool busy = step is ScreenStep.Pairing or ScreenStep.Waiting;
        Show(Route, busy || Live.Visibility == W.Visibility.Visible);
        if (Route.Visibility == W.Visibility.Visible)
        {
            bool sending = step == ScreenStep.Share;
            bool peerOnRight = Side == Edge.Right;
            Ui.Grid.SetColumn(HerePC, peerOnRight ? 0 : 2);
            Ui.Grid.SetColumn(TherePC, peerOnRight ? 2 : 0);
            Direction.Text = busy ? "\uE895" : sending == peerOnRight ? "\uE72A" : "\uE72B";
            OtherPC.Text = busy ? "Other PC" : RemoteIp;
            Show(HereWindow, step == ScreenStep.View);
            Show(ThereWindow, sending && !starting);
            HereScreen.SetResourceReference(Ui.Border.BackgroundProperty, !busy && !sending ? "Highlight" : "Track");
            ThereScreen.SetResourceReference(Ui.Border.BackgroundProperty, sending ? "Highlight" : "Track");
        }
        Primary.IsEnabled = true;
        Show(Secondary, step is ScreenStep.Verify or ScreenStep.Choose or ScreenStep.View or ScreenStep.Share);
        Secondary.Content = step == ScreenStep.Verify ? "Decline" : "Disconnect";
        Status.Text = active ? "Connected" : step == ScreenStep.Verify ? "Verify both PCs" : busy ? "Pairing" : "Not connected";
        Dot.SetResourceReference(W.Shapes.Shape.FillProperty, active ? "Good" : busy || step == ScreenStep.Verify ? "Accent" : "Secondary");
        Primary.Style = (W.Style)FindResource(busy || step == ScreenStep.Receive ? typeof(Ui.Button) : "Primary");
        switch (step)
        {
            case ScreenStep.Connect:
                Heading.Text = "Connect PCs"; Role(); break;
            case ScreenStep.Options:
                Heading.Text = "Settings";
                Hint.Text = "Choose which windows this PC can send and receive.";
                Primary.Content = "Done"; break;
            case ScreenStep.Pairing:
            case ScreenStep.Waiting:
                bool verifying = step == ScreenStep.Waiting;
                Heading.Text = verifying ? "Waiting for approval" : Hosting ? "Waiting for the other PC" : "Connecting…";
                Hint.Text = verifying ? "Confirm the matching codes on the other PC." : Hosting ?
                    "Choose Join session on the other PC. Leave the address blank to find this PC." : "Keep both PCs on the same private network.";
                PairLabel.Text = "Host address";
                if (!verifying) PairAddress.Text = Hosting ? LocalAddress : Peer.Text.Trim();
                Show(CopyPending, Hosting && !verifying);
                PairHelp.Text = verifying ? "If the codes differ, cancel and start again." : "Both PCs will show a pair of codes when they connect.";
                Primary.Content = "Cancel"; break;
            case ScreenStep.Verify:
                Remember.IsChecked = RestoreAccess.IsChecked = false;
                Heading.Text = "Verify both PCs";
                Hint.Text = "Compare both rows on the two screens. If any group differs, decline the connection.";
                Permission.Text = Only ? "This PC will only receive windows." : AllowInput ?
                    "The other PC can click and type in the shared window, including terminals." : "The other PC can view your shared window. Remote control is off.";
                if (Switcher.IsChecked == true)
                    Permission.Text += Only ? " Remote windows will appear in Alt+Tab." :
                        " The other PC can open any eligible window through Alt+Tab.";
                if (BrowserMenus.IsChecked == true) Permission.Text += " Browser popups may be visible.";
                if (SyncSleep.IsChecked == true) Permission.Text += " Matching PCs can sync sleep after disconnecting.";
                if (SyncShutdown.IsChecked == true) Permission.Text += " The matching PC can request shutdown even after disconnecting.";
                Primary.Content = "Codes match";
                Secondary.Focus();
                break;
            case ScreenStep.Choose:
                Heading.Text = "Share a window";
                Hint.Text = AllowInput ? $"The PC at {RemoteIp} can click and type in the shared window." :
                    $"The PC at {RemoteIp} has view-only access.";
                DragHelp.Text = $"Or drag a title bar to the {Side.ToString().ToLowerInvariant()} edge. Release on the green strip before the pointer crosses to the other PC.";
                Primary.Content = "Share window"; Primary.IsEnabled = Choices.SelectedItem != null; break;
            default:
                bool sending = step == ScreenStep.Share;
                Heading.Text = step == ScreenStep.Receive ? "Ready to receive" : sending ? "Sharing a window" : "Viewing a window";
                Hint.Text = step == ScreenStep.Receive ? "Sharing stops when a fullscreen app takes focus." : sending ?
                    "The app keeps running on this PC." : "The app keeps running on the other PC.";
                bool switching = step == ScreenStep.Receive && Switcher.IsChecked == true;
                LiveName.Text = switching ? "Alt+Tab across PCs" : step == ScreenStep.Receive ? "On the other PC" : app ?? "Remote window";
                LiveDetail.Text = switching ? "Choose a Remote window in Alt+Tab. Both PCs need this option enabled." :
                    step == ScreenStep.Receive ? "Select an available window, then choose Share window." :
                    sending ? (starting ? "Waiting for the first frame…" : AllowInput ? "The other PC can click and type in this window." : "The other PC can view this window.") :
                    "Close the viewer to return the window to the other PC.";
                Primary.Content = step == ScreenStep.Receive ? "Disconnect" : "Return window"; break;
        }
        if (IsLoaded && step == ScreenStep.Options) Back.Focus();
    }

    internal void Render(string file, double scale, int width = 528, int height = 608)
    {
        Measure(new W.Size(width, height)); Arrange(new W.Rect(0, 0, width, height)); UpdateLayout();
        var target = new RenderTargetBitmap((int)Math.Ceiling(width * scale), (int)Math.Ceiling(height * scale), 96 * scale, 96 * scale, Media.PixelFormats.Pbgra32);
        target.Render(this);
        var png = new PngBitmapEncoder(); png.Frames.Add(BitmapFrame.Create(target));
        using var stream = File.Create(file); png.Save(stream);
    }
}
