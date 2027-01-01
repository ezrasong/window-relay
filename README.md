# Window Relay

Share one live desktop app window between two Windows PCs on a private network. The app runs on its original PC, so open tabs, unsaved edits and terminals stay in place. The other PC gets a streamed view with optional mouse and keyboard control.

**Windows x64 preview · 0.13** · Both PCs must be awake to share windows. [Wake-on-LAN](#wake-the-other-pc-automatically) can wake either PC during boot, at sign-in or on resume. You can use [Mouse Without Borders](https://learn.microsoft.com/windows/powertoys/mouse-without-borders) to move your pointer between PCs. Window Relay pairs separately and never needs your PowerToys security key.

<p>
  <img src="docs/choose.png" width="48%" alt="Choosing between Chrome, Visual Studio Code and Windows Character Map">
  <img src="docs/sharing.png" width="48%" alt="Sharing Chrome with a PC on the left, with a button to return the window">
</p>

## Get started

[Download Window Relay 0.13.0 for Windows x64](https://github.com/ezrasong/window-relay/releases/download/v0.13.0/WindowRelay-0.13.0-win-x64.zip) or [build the app](#build-and-test). Extract the entire ZIP on both PCs. Keep `WindowVideo.dll` beside `WindowRelay.exe` for hardware acceleration. Run the executable as a regular user. The self-contained build is unsigned and includes the .NET runtime.

On the same home network, [pair the PCs](#pair-the-pcs) with the host address blank. Select [Remember this PC](#reconnect-automatically) on both sides for hands-free startup. You can also set up Wake-on-LAN if you want one PC to start the other.

### Wake the other PC automatically

Install 0.13 on **both PCs**. For two-way power control, repeat these steps on each PC. Each side can send wake requests regardless of its Host, Join or Receive only setting.

1. Use the same trusted wired subnet. Enable Wake-on-LAN in the firmware and **Wake on Magic Packet** in the Ethernet driver. Allow the adapter to wake Windows. Check the motherboard guide for the exact setting, such as [Power On By PCI-E on ASUS boards](https://www.asus.com/us/support/faq/1045950/).
2. Open **Settings → Power sync**. Select the local wired adapter. Enter the MAC address displayed under **This PC’s Ethernet address** on the opposite PC.
3. Enable **Wake the other PC automatically**. Window Relay starts in the tray at [Windows sign-in](https://learn.microsoft.com/windows/win32/setupapi/run-and-runonce-registry-keys) for the current user. Launch and resume send a wake request, retrying for up to 20 seconds if Ethernet is unavailable.
4. Enable **Wake before Windows sign-in** for cold starts. Choose **Done** and approve the administrator prompt to install the [boot task](https://learn.microsoft.com/windows/win32/taskschd/boottrigger). When Windows Task Scheduler starts, the task waits up to a minute for the selected Ethernet adapter, sends the packet and exits. It runs Windows PowerShell as Local Service. The dashboard stays unelevated.

Press either case power button. The other PC can start once Windows and Ethernet are ready on the first PC. Try waking from **Sleep** first. [Power-on from full shutdown](https://learn.microsoft.com/en-us/windows/win32/power/system-power-states) depends on firmware and standby power. Fast Startup can interfere. The optional **Test wake** sends a packet but cannot confirm that the other PC woke. Wake-on-LAN cannot unlock Windows or approve pairing.

**Before uninstalling**, disconnect, choose **Forget** for any remembered PC, turn automatic wake off and choose **Done**. Approve removal of the boot task if prompted. It is listed in Task Scheduler as `WindowRelay-Wake-<user SID>` and works independently of the app folder. Clear the MAC address to remove the manual wake action and power link. If you move the executable, open Settings in the new copy and choose Done to update the sign-in path.

### Sleep together when idle

1. Set both Ethernet addresses as above. Enable **Sleep together when idle** on each PC and choose **Done**. [Pair the PCs](#pair-the-pcs) once and check that both show **Linked** in Settings after you disconnect.
2. Leave Window Relay running on both PCs, including in the tray. The sleep link persists across screen locks and window session disconnects. Only link PCs you trust. Disable the switch and choose **Done** to forget the local link.
3. When Windows [signals suspend](https://learn.microsoft.com/windows/win32/power/pbt-apmsuspend) on either PC, the other PC can follow if it has had no input for at least a minute. Automatic and manual sleep both count. The other PC skips requests during fullscreen use, within a minute of resume, or while verifying a connection or editing settings. It never catches up on a skipped request.

Move the mouse or press a key during the ten-second warning to cancel. **Pause power sync** in the tray menu before leaving a render, download or AI job unattended. A PC can be busy even when there is no input. The pause lasts until you resume sync or restart Window Relay. Sleep sync never requests shutdown.

Power requests are best effort. The network may power down before the packet leaves, and Windows can decline sleep. Keep both clocks synchronized within 15 seconds. Use the Windows Firewall private profile on your trusted LAN. Wake uses UDP 9 and exposes the target MAC. Sleep and shutdown use authenticated UDP broadcasts on port 47939 with a key exchanged during verified TLS pairing and protected for the current Windows user. Never forward either port to the internet.

### Shut down together

1. Under **Settings → Power sync**, enter the other PC’s wired MAC address and enable **Shut down together** on both PCs. This permission is off by default. Sleep is optional. Match the sleep and shutdown switches on both PCs, then select **Done**.
2. [Pair and verify the PCs](#pair-the-pcs) after changing either permission. A previous sleep-only pairing cannot authorize shutdown. Disconnect and check for **Linked** in Settings. Leave Window Relay running on both PCs, even when you finish sharing windows.
3. Choose **Start → Power → Shut down** on either PC. The other PC shows a 30-second countdown. Select **Keep this PC on**, move the mouse or press any key to cancel. Fullscreen use, a recent resume, verification and an open Settings screen also block the request.

Save work on both PCs before shutting down. Window Relay uses a [normal Windows shutdown](https://learn.microsoft.com/windows-server/administration/windows-commands/shutdown) without forcing apps closed. An app with unsaved work can block it. The countdown can run while the screen is locked. Choose **Pause power sync** from the tray before leaving a download, render or AI job unattended. That pauses sleep and shutdown until you resume or restart the app. Automatic wake has its own switch.

[Windows session-ending messages](https://learn.microsoft.com/windows/win32/shutdown/wm-endsession) can mean either shutdown or restart. Relay requires a confirmed session end and a recent User32 event 1074 from a recognized Windows shell process with the value `power off`. It ignores restart, sign-out, closing Relay, network loss and shutdown.exe. Unrecognized or localized events, an unavailable System log, a power cut or early network teardown can leave the second PC on. Do not rely on linked shutdown to guarantee that both PCs are off.

### Choose what to share

- On each PC, open **Settings**. Set **Drop edge** to the side facing the other display. Under **Blocked apps**, enter the executable names to exclude, such as `Discord.exe, steam.exe`. Use commas or line breaks. Choose **Done**. The blocklist on either PC can prevent sharing. Names are case-insensitive and the `.exe` suffix is optional.
- On a gaming PC, enable **Receive only** to disable local window sharing and drag detection. Leave it off for two-way sharing.
- Remote control defaults to off. To let the other PC click and type, enable **Allow remote control** on the PC that owns the window. **Only grant access to a fully trusted PC.** Someone who can type in VS Code can also use its terminal.

### Alt+Tab between PCs

1. On the gaming PC, turn on **Receive only** and **Use Alt+Tab across PCs**. On the main PC, leave **Receive only** off and turn on **Use Alt+Tab across PCs**. Both PCs must enable the switcher for the session.
2. On the main PC, block sensitive apps in **Settings** before pairing. **This grants the paired PC access to any eligible window, including windows you open later.** Enable **Allow remote control** only if you trust that PC to click and type in those apps.
3. Pair the PCs and leave the apps you want to reach visible on the main PC. On the gaming PC, press **Alt+Tab** as usual and choose a **Remote** entry alongside your local apps. No individual setup is needed for Discord, Helium or other eligible apps.

The main PC refreshes the list about every 2.5 seconds. Up to 24 remote windows get minimized entries in the Windows task switcher and taskbar. The list uses app names and numbers duplicate windows. It does not send document titles or live thumbnails. Windows handles Alt+Tab itself. Only the selected remote entry streams. Returning to another app stops that stream and releases the decoder. The original stays in place on the main PC. Press Alt+F4 in the viewer to return it to the switcher.

### See the same window on both PCs

The viewer shows the original app's title bar, tabs, theme and sidebars. Opening a tab from either PC updates that same Helium window. In Discord you see the current server, channel and draft from the main PC. Both PCs control the same session. Separate local apps and profiles stay independent.

Window Relay reads the [Windows DPI of each window](https://learn.microsoft.com/windows/win32/api/winuser/nf-winuser-getdpiforwindow). A 1250 × 750 window at 125% opens at 1000 × 600 on a 100% display. Moving the viewer between monitors follows their Windows scale settings. If the window would extend beyond the work area, Relay scales it down to keep all four edges visible. The active stream sends the source dimensions and DPI when capture starts or changes size.

A 3440 × 1440 frame now travels at its original resolution. For the sharpest text, use the same Windows scale on both displays and keep the shared window within the receiving work area. The viewer still fits around the taskbar. Fullscreen and borderless fullscreen exclusions still apply. Video compression or enlarging a smaller source can soften text. Legacy apps that report a fixed DPI may appear at a different size.

| Viewer control | Result |
| --- | --- |
| Hold Alt and drag inside the window | Move the viewer without dragging a tab |
| Drag an edge or corner | Resize the viewer |
| F10 | Show or hide Window Relay's own title bar and controls |
| Alt+F4 | Return the window while leaving the app open |

**The close button in the streamed app can close the real app.** Use Alt+F4 while the viewer has focus or choose **Return window** on either dashboard.

Choose **Pause sharing** in the tray to remove remote entries temporarily. **Disconnect** ends the session. To revoke saved access, also choose **Forget**. Fullscreen detection can decline a selection until the game has actually lost focus. No game or anti-cheat compatibility has been verified.

### Use a live Helium window

Leave Helium running on your main PC and enable **Allow remote control** before pairing. Drag the whole window to the edge or choose it in Alt+Tab. Click the viewer to focus it. Your open tabs, extensions, sign-in, forms and history stay in the original browser. No extension, local browser patch or second sign-in is needed. Audio stays on the source PC.

| In the focused viewer | Action on the main PC |
| --- | --- |
| Ctrl+L or Alt+D | Focus the address bar |
| Ctrl+T, Ctrl+W, Ctrl+Shift+T | Open, close or reopen a tab |
| Ctrl+Tab, Ctrl+Shift+Tab, Ctrl+1 through Ctrl+9 | Switch tabs |
| Alt+Left, Alt+Right or mouse side buttons | Go back or forward |
| Ctrl+R or F5 | Reload |
| Ctrl+F, F3, Shift+F3 | Find on page, next or previous match |
| Ctrl+plus, Ctrl+minus, Ctrl+0 or Ctrl+wheel | Adjust zoom |
| Ctrl+C, Ctrl+X, Ctrl+V | Use the **main PC’s clipboard** |
| Middle-click or Ctrl+click | Send a middle click, for example to open a link in another tab |

Window Relay translates these shortcuts into [Chromium browser commands](https://github.com/chromium/chromium/blob/main/chrome/app/chrome_command_ids.h) for recognized Chrome, Chromium and Helium windows. Support can vary with the browser build and focused control. Windows handles Alt+Tab locally. Clicking a browser close button or pressing Ctrl+W can close real work on the main PC.

On Windows 11 24H2 or newer, the sender can enable **Settings → Include browser popups** for the session. This lets [Windows capture overlapping secondary windows](https://learn.microsoft.com/en-us/uwp/api/windows.graphics.capture.graphicscapturesession.includesecondarywindows?view=winrt-26100). Menus, suggestions and tool windows may contain private information. The option starts off. Only the part within the browser frame can appear. Pointer targeting is limited to the shared frame and supported popups owned by that browser window. Turn off **Move the original aside** if a menu opens outside the image.

On standard Windows installations Helium uses `chrome.exe`. Block `Helium.exe` for the recognized Helium installation or `chrome.exe` for both browsers. The executable path stays local.

### Open a page in another Helium profile

With the PCs paired, drag a web address or link from the main PC into **Send a browser link**. Alternatively, copy the page address and choose **Paste and send**. On the gaming PC, open the Window Relay dashboard and drag the received address onto the tab strip of the Helium window for the profile you want. If drag and drop is unavailable, choose **Copy link**, open a new tab and paste the address.

This sends a single HTTP or HTTPS address, including its query and fragment. Review the destination and avoid sending private access links. Nothing opens automatically. The receiving browser uses its own sign-in and cookies. The original tab stays open. Page state, history and unsaved edits do not transfer. To keep using the live tab on the main PC, select its remote window instead.

### Gaming and performance

Keep the mouse and keyboard plugged into the gaming PC. Enable **Allow remote control** on the main PC, then select its apps with Alt+Tab from the gaming PC. The focused viewer forwards supported clicks and keys. Switching away ends a held drag and keeps subsequent input local to Window Relay's receiving PC. Mouse Without Borders is optional for this workflow and has its own independent input settings.

Start with **Receive only** on the gaming PC and **Settings → Performance → 120 fps** on both machines. The lower frame rate limit applies. This sets a ceiling for the shared window. Actual throughput depends on the source, display, hardware and network.

- In receive-only mode Window Relay runs at below-normal CPU priority while connected. By default Windows schedules it across the available processors. **Use one logical processor** pins Window Relay to the last allowed logical processor for that session. This can cause stutter and does not reserve a physical core or change the game's CPU settings.
- Switching away from an Alt+Tab entry returns it immediately. For a dragged window, the receive-only PC checks for fullscreen on focus loss and every 125 ms while viewing. Detection uses Windows notification state and foreground window bounds. It can miss windowed games or trigger for other fullscreen apps.
- For predictable behavior before a match, minimize the dashboard, right-click its tray icon and choose **Pause sharing**. This returns active windows, stops video and keeps the connection alive. Choose **Resume sharing** and share again afterward. Minimizing the viewer also returns its window. For the lowest overhead, exit Window Relay.

### Lossless detail when motion stops

Motion uses low-latency, variable-bitrate H.264 with the [Windows decoder](https://learn.microsoft.com/windows/win32/medfound/h-264-video-decoder) in NV12 (4:2:0), or JPEG fallback. After about 650 ms without a new capture, the sender compresses the original BGRA pixels of a window up to 3840 × 2160. The receiver applies the correction only after the entire image arrives. At matching dimensions, the hardware viewer writes those pixels directly to its display buffer. No additional setup is needed.

New frames interrupt the correction. Up to two 128 KiB blocks plus headers can be in flight. A still update briefly uses CPU, memory and network bandwidth on both machines. Its size depends on the image. Continuous animation or a blinking caret can keep the window in video mode. Scaling, display color management and HDR can still affect the result.

### Pair the PCs

1. On the work PC, select **Host**, choose the wired network adapter under **This PC’s address**, then **Host session**. If Windows asks, allow access only on your trusted private network. The host listens on TCP port 47938 at the selected address. Never forward this port to the internet.
2. On the second PC, select **Join**, leave **Host address** blank and choose **Join session**. If discovery fails or several hosts are waiting, enter the address shown on the intended host and try again.
3. Compare the **Host PC** row on both displays, then compare the **Joining PC** row on both. If anything differs, choose **Decline**. If every group matches, choose whether to [remember this PC](#reconnect-automatically) before selecting **Codes match** on both PCs.

### Reconnect automatically

1. On the code screen, select **Remember this PC** on both PCs. This saves one pair, replacing any previous pair. Leave it off on both sides for a one-time session.
2. To restore Alt+Tab and remote control after startup, first enable the permissions you want on each PC [before pairing](#alttab-between-pcs). Then select **Remember sharing permissions** on each verification screen where you want those permissions restored. Otherwise they stay off on reconnect. Browser popups always start off.
3. After you confirm the matching codes, Window Relay starts in the tray at future Windows sign-ins. Once both users are signed in and unlocked, the PCs connect in either startup order. Relay also retries after unlock, resume or an interrupted connection. It never signs in for you.

No DHCP reservation is needed on a shared Ethernet or Wi-Fi subnet with broadcasts enabled. The host follows its selected network adapter. The joining PC looks for the remembered host and saves its current address after both TLS identities match. Existing 0.12 pairings can reconnect after upgrading both PCs. If you replace the host adapter, cancel on both sides and pair again on the new adapter.

Discovery uses UDP port 47940 while waiting to connect. The joining PC sends short queries on private IPv4 subnets. Discovery stops when the session connects. Allow Window Relay through Windows Firewall on your trusted private network only. Never forward the port. Guest networks, separate subnets or client isolation can prevent discovery. Relay also tries the last known address. If that address changed and discovery is blocked, cancel on both sides and pair using the current host address.

**Cancel** or **Disconnect** stops automatic attempts on that PC until you choose **Reconnect** or restart the app. Choose **Forget** on each disconnected PC to remove the saved pairing. Automatic wake keeps its own sign-in setting. Sleep and shutdown permissions are separate and require manual pairing after changes.

Manual pairing creates fresh TLS certificates. Automatic pairing checks both saved certificates and refuses changed identities. Pair again when they expire after three years. Windows protects the saved identity and permissions for the current user in `settings.pair` beside `settings.json`. Keep this file private.

## Share and return a window

Choose a desktop window under **Available windows** and select **Share window**. If a window is missing, exit fullscreen and select **Refresh**. An ordinary maximized window that leaves room for the taskbar can be shared from the list. It stays visible on its original PC. Restore it first if you want to drag it or move the original aside.

To share by dragging, move the title bar to your configured drop edge. **Release on the green strip before your pointer crosses to the other PC.** The drop area extends 56 physical pixels from the edge, excluding the top and bottom 60 pixels. Then move your pointer across with Mouse Without Borders. If Windows Snap or the mouse switch takes over, use the window list.

A dragged viewer appears at the facing edge near the drop height. It opens without taking keyboard focus. Click inside to interact if remote control is enabled. Once the viewer confirms the first frame, the sender moves a restored original almost entirely off the desktop. To leave it in place, turn off **Move the original aside** before pairing.

Resizing an interactive viewer lets a parked, resizable app lay out its content again after you finish resizing. Relay converts the new size back to source pixels, up to 3840 × 2400. Returning the window restores its original position and size. Other windows, including Alt+Tab entries, scale the picture and keep their source size. Pointer motion is limited to 120 updates per second while interacting. This is separate from the video frame rate.

With drag detection enabled you can also press F10 and drag the viewer's outer title bar to the drop edge to return it.

### Keyboard and recovery

- Tab moves between controls. Left and right arrows change the selected role or edge. Space toggles switches. Enter shares a selected window. Escape closes Settings or cancels pairing.
- Minimize the dashboard to the notification area. Double-click its icon to reopen it. Closing the dashboard, locking Windows or suspending either PC ends the session.
- After a connection loss the original should reappear within about ten seconds. If the sender crashes while the window is offscreen, select the original with Alt+Tab and press Win+Up. Alternatively press Alt+Space, M, an arrow key, then move the mouse and press Enter.

## Limits and privacy

- Share one visible, top-level app window at a time. Fullscreen and borderless fullscreen windows covering a monitor, minimized or hidden windows, capture-protected content, tool windows, owned dialogs and system shell surfaces cannot be shared as standalone windows. Some custom windows or unusually large or small windows may be unavailable.
- Built-in exclusions include known VALORANT, Apex Legends and CS2 executable names. Add other games and sensitive apps to **Blocked apps** before pairing. The peer receives the executable name to check the offer before capture starts. Names are supplied by the sender and do not verify publisher identity.
- Sharing includes **everything displayed in the selected window**, including tabs or projects opened later. Return the window before opening sensitive material. There is no desktop capture fallback, audio transport, automatic clipboard forwarding or Windows service. Startup at sign-in is optional and off by default.
- [Windows Graphics Capture](https://learn.microsoft.com/windows/win32/api/windows.graphics.capture.interop/nf-windows-graphics-capture-interop-igraphicscaptureiteminterop-createforwindow) supplies frames to the NVIDIA hardware encoder (NVENC). The receiver uses Windows Media Foundation and Direct3D 11 for H.264 playback. Both video paths preserve source resolution up to 3840 × 2160 with up to two frames in flight. Larger frames scale down proportionally. Missing or unsupported acceleration can fall back to CPU JPEG at up to 15 fps. Large or animated windows still consume CPU, GPU and network bandwidth.
- Input supports basic clicks, scrolling, printable text and navigation keys. Separate popups, shortcuts, input methods, focus and terminal editing may behave differently from local use.
- Window Relay samples Windows move and resize state on a sending PC. Optional input goes to the selected window through window messages. The app does not modify PowerToys or games, install a driver or inject system-wide input. **There is no game publisher approval or anti-cheat guarantee.** Receive only affects Window Relay alone.
- Settings live in `%LOCALAPPDATA%\WindowRelay\settings.json`. The host accepts one private IPv4 peer. Use only on a trusted network.

## Build and test

Use PowerShell on Windows x64 with the .NET 8 SDK and an interactive desktop. For hardware video install Visual Studio 2022 Build Tools with Desktop development with C++ and the Windows SDK. The native build downloads the [NVENC API header](https://github.com/FFmpeg/nv-codec-headers/blob/n12.2.72.0/include/ffnvcodec/nvEncodeAPI.h) and verifies its SHA-256 digest. See [third-party notices](THIRD-PARTY-NOTICES.txt). A clean build without the native step uses JPEG.

```powershell
.\native\build.ps1
dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=None -o dist
$test = Start-Process -FilePath .\dist\WindowRelay.exe -WorkingDirectory .\dist -ArgumentList '--self-test', 'smoke.log' -Wait -PassThru
Get-Content .\dist\smoke.log
if ($test.ExitCode -ne 0) { throw 'Window Relay tests failed' }
```

The smoke test uses a generated window, two local dashboards and TLS over localhost. It renders both dashboard themes at multiple display scales. Replace `--self-test` with `--app-test` to test Chrome and VS Code installed under Program Files and Windows Character Map. When Helium is installed under Program Files, the test also drives a temporary browser profile through the paired viewer. It opens isolated profiles with local test files. Reports, screenshots and fixture directories stay beside the log. Gesture tests use simulated coordinates and leave the physical pointer alone.

To compare CPU scheduling, use `--benchmark` and `--benchmark-pinned` in place of `--self-test` with different log names. Each run draws a synthetic moving window and measures local capture, encoding and viewer presentation at a 120 fps cap. Both modes use below-normal priority. Pinning applies to the whole test process, including the source. CPU cost includes drawing the test scene. For a 3440 × 1440 motion test use `--benchmark-ultrawide` on a display with at least that much usable space. These measurements exclude the network and do not measure game FPS or input latency.

**Validation scope.** Local tests cover capture, pairing, filtering, restoration, simulated fullscreen transitions, viewer focus changes and link transfer. The tests activate a window directly and do not press the physical Alt+Tab keys or drop a link in Helium. Popup tests check a synthetic popup image and real Helium menu hit testing separately. Physical two-PC handoff and game compatibility remain unverified. Before regular use, pair both PCs, share a disposable window, check typing in a harmless document and confirm the original returns after closing the viewer and after disconnecting. Check that a blocked app and both fullscreen modes stay local.

## License

Window Relay is available under the [MIT License](LICENSE). See the [third-party notices](THIRD-PARTY-NOTICES.txt) for the native video build.

## Relationship to PowerToys

Window Relay is an independent companion. The edge gesture runs before pointer handoff and uses no private PowerToys APIs. For background on Mouse Without Borders in PowerToys 0.99.1, see Microsoft’s [pointer handling](https://github.com/microsoft/PowerToys/blob/v0.99.1/src/modules/MouseWithoutBorders/App/Core/Event.cs#L157), [drag and drop](https://github.com/microsoft/PowerToys/blob/v0.99.1/src/modules/MouseWithoutBorders/App/Core/DragDrop.cs#L90) and [command handling](https://github.com/microsoft/PowerToys/blob/v0.99.1/src/modules/MouseWithoutBorders/App/Core/CommandEventHandler.cs).
