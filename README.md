# Window Relay

Share one live Chrome or Visual Studio Code window between two Windows PCs on a private network. The app runs on its original PC, so open tabs, unsaved edits and terminals stay in place. The other PC gets a streamed view with optional mouse and keyboard control.

**Windows x64 preview · 0.2** · Both PCs must stay awake. You can use [Mouse Without Borders](https://learn.microsoft.com/windows/powertoys/mouse-without-borders) to move your pointer between PCs. Window Relay pairs separately and never needs your PowerToys security key.

<p>
  <img src="docs/choose.png" width="48%" alt="Choosing a Chrome or VS Code window for view-only sharing">
  <img src="docs/sharing.png" width="48%" alt="Sharing Chrome with a PC on the left, with a button to return the window">
</p>

## Get started

[Build the executable](#build-and-test) on Windows, then copy `WindowRelay.exe` to both PCs. Run it as a regular user. The self-contained build is unsigned and includes the .NET runtime.

### Choose what to share

- On each PC, open **Settings**. Set **Drop edge** to the side facing the other display. Under **Allowed apps**, turn off any app you want to block for sending and receiving. Choose **Done**.
- On a gaming PC, enable **Receive only** to disable local window sharing and drag detection. Leave it off for two-way sharing.
- Sessions start with remote control off. To let the other PC click and type, enable **Allow remote control** on the PC that owns the window. This resets on disconnect. **Only grant access to a fully trusted PC.** Someone who can type in VS Code can also use its terminal.

### Pair the PCs

1. On the work PC, select **Host**, choose the wired network adapter under **This PC’s address**, then **Host session**. If Windows asks, allow access only on your trusted private network. The host listens on TCP port 47938 at the selected address. Never forward this port to the internet.
2. On the second PC, select **Join**, enter the address shown on the host and choose **Join session**.
3. Compare the **Host PC** row on both displays, then compare the **Joining PC** row on both. Choose **Codes match** on both PCs only if every group matches its counterpart. If anything differs, choose **Decline**.

Each connection uses fresh certificates for Transport Layer Security (TLS). Comparing both codes in person verifies the peer. Sessions do not reconnect automatically.

## Share and return a window

Restore Chrome or VS Code to a normal window. Choose it under **Available windows** and select **Share window**. Use **Refresh** if the window is missing.

To share by dragging, move the title bar to your configured drop edge. **Release on the green strip before your pointer crosses to the other PC.** The drop area extends 56 physical pixels from the edge, excluding the top and bottom 60 pixels. Then move your pointer across with Mouse Without Borders. If Windows Snap or the mouse switch takes over, use the window list.

The viewer opens without taking focus. Click inside to interact if remote control is enabled. Resize the viewer to scale the image. Once the viewer confirms the first frame, the sender moves the original almost entirely off the desktop. To leave it in place, turn off **Move the original aside** before pairing.

To return the window, choose **Return window** on either PC or close the viewer using its **outer** title bar. With drag detection enabled you can also drag the outer title bar to the drop edge. Clicking a close button inside the streamed picture can close the real app.

### Keyboard and recovery

- Tab moves between controls. Left and right arrows change the selected role or edge. Space toggles switches. Enter shares a selected window. Escape closes Settings or cancels pairing.
- Minimize the dashboard to the notification area. Double-click its icon to reopen it. Closing the dashboard, locking Windows or suspending either PC ends the session.
- After a connection loss the original should reappear within about ten seconds. If the sender crashes while the window is offscreen, select the original with Alt+Tab and press Win+Up. Alternatively press Alt+Space, M, an arrow key, then move the mouse and press Enter.

## Limits and privacy

- Only one window can be shared at a time. Only restored top-level Chrome and VS Code windows are eligible. Maximized, minimized, hidden, capture-protected, fullscreen, borderless fullscreen and owned windows are excluded. Process name and window class checks do not verify publisher identity.
- Sharing includes **everything displayed in the selected window**, including tabs or projects opened later. Return the window before opening sensitive material. There is no desktop capture fallback, audio transport, clipboard forwarding, autostart or Windows service.
- [Windows Graphics Capture](https://learn.microsoft.com/windows/win32/api/windows.graphics.capture.interop/nf-windows-graphics-capture-interop-igraphicscaptureiteminterop-createforwindow) supplies JPEG frames up to 1920 × 1200 at about 15 fps. Large or animated windows can use significant CPU, GPU and network bandwidth.
- Input supports basic clicks, scrolling, printable text and navigation keys. Separate popups, shortcuts, input methods, focus and terminal editing may behave differently from local use.
- Window Relay samples Windows move and resize state on a sending PC. Optional input goes to the selected window through window messages. The app does not modify PowerToys or games, install a driver or inject system-wide input. **There is no game publisher approval or anti-cheat guarantee.** Receive only affects Window Relay alone.
- Settings live in `%LOCALAPPDATA%\WindowRelay\settings.json`. The host accepts one private IPv4 peer. Use only on a trusted network.

## Build and test

Use PowerShell on Windows with the .NET 8 SDK and an interactive desktop.

```powershell
dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=None -o dist
$test = Start-Process -FilePath .\dist\WindowRelay.exe -WorkingDirectory .\dist -ArgumentList '--self-test', 'smoke.log' -Wait -PassThru
Get-Content .\dist\smoke.log
if ($test.ExitCode -ne 0) { throw 'Window Relay tests failed' }
```

The smoke test uses a generated window, two local dashboards and TLS over localhost. It renders both dashboard themes at multiple display scales. Replace `--self-test` with `--app-test` to test Chrome and VS Code installed under Program Files. It opens isolated profiles with local test files. Reports, screenshots and fixture directories stay beside the log. Gesture tests use simulated coordinates and leave the physical pointer alone.

**Validation scope.** Local tests cover capture, pairing, filtering and restoration. Physical two-PC handoff and game compatibility remain unverified. Before regular use, pair both PCs, share a disposable window, check typing in a harmless document and confirm the original returns after closing the viewer and after disconnecting. Check that a blocked app and a maximized window stay local.

## Relationship to PowerToys

Window Relay is an independent companion. The edge gesture runs before pointer handoff and uses no private PowerToys APIs. For background on Mouse Without Borders in PowerToys 0.99.1, see Microsoft’s [pointer handling](https://github.com/microsoft/PowerToys/blob/v0.99.1/src/modules/MouseWithoutBorders/App/Core/Event.cs#L157), [drag and drop](https://github.com/microsoft/PowerToys/blob/v0.99.1/src/modules/MouseWithoutBorders/App/Core/DragDrop.cs#L90) and [command handling](https://github.com/microsoft/PowerToys/blob/v0.99.1/src/modules/MouseWithoutBorders/App/Core/CommandEventHandler.cs).
