# Web Remote

See and control a Windows PC from a browser on a Mac (or any other device), with nothing to install on the Mac.

It works like an ESP32-CAM: the PC can host its own Wi-Fi. You join that Wi-Fi on the Mac and open the PC's IP address in a browser. After you enter a 6-digit access code you see the live Windows screen. Click the picture to control the PC with your mouse (the mouse is locked) and keyboard. Press Esc to let go of the mouse.

Web Remote is separate from Cardputer Remote. It shares no code with it.

```
webremote/
  dist/WebRemote.exe        single-file Windows app (x64, self-contained, no .NET install needed)
  src/Server/               cross-platform Kestrel server + embedded web page (web/index.html)
  src/WinApp/               Windows app: GDI capture, SendInput, hotspot, tray UI
  src/DevHost/              Mac/Linux test host: fake screen (test pattern) + input logger
  tools/make_test_frames.py regenerates the DevHost test frames (uses macOS `sips`, no PIL)
```

## On the Windows PC

1. Run `WebRemote.exe`. A small window opens and an icon appears in the tray. Closing the window keeps the app running in the tray. To quit, right-click the tray icon and choose Exit.
2. Pick a network:
   - **The PC's own Wi-Fi:** under "Wi-Fi hotspot", click **Start hotspot**. The window shows the network name and password, and you can change them (click "Save name/password", then stop and start the hotspot). This uses the Windows Mobile Hotspot, so the PC's Wi-Fi adapter must support it. Windows also needs the PC to be connected to some network (Wi-Fi or Ethernet) that it can "share". If starting fails, the error is shown. Click **Open hotspot settings** and turn the hotspot on there.
   - **The same Wi-Fi as the Mac:** skip the hotspot and use the PC's normal address.
3. **Firewall.** The first time the app runs, Windows may ask whether to allow Web Remote. Tick **Private networks** and click **Allow**. If you are not an admin, this needs an admin password. If you clicked Cancel, the Mac cannot connect. You can fix this in either of these ways:
   - Click **Add rule (admin)…**. Windows shows its normal admin prompt. Web Remote never raises its own rights without asking.
   - Click **Copy admin command** and run that command in an admin terminal.

   **Check again** reads the current firewall rules and changes nothing. If the network is set to "Public", the rule must also cover Public.
4. The window shows the address to open, for example `http://192.168.137.1:8080` (the hotspot address is listed first). It also shows the **access code**. **New code** makes a new code and signs out the connected device.

Settings are saved in `%APPDATA%\Web Remote\settings.json`: port (default 8080), code, hotspot autostart and mouse mode. Crashes are written to `%APPDATA%\Web Remote\crash.log`. "Start with Windows" uses the HKCU Run key, so it needs no admin rights. Only one copy of the app runs at a time. Starting it a second time brings the running window to the front.

## On the Mac

1. Join the PC's hotspot Wi-Fi, or the same Wi-Fi as the PC.
2. In Safari or Chrome, open the address shown on the PC, for example `http://192.168.137.1:8080`.
3. Enter the access code.
4. **Click the picture** to control the PC. Your mouse pointer is hidden and locked, and mouse movement goes to the PC. **Press Esc to release** the mouse.
5. Toolbar:
   - Fullscreen
   - Monitor picker
   - Quality, FPS cap, max picture size and mouse speed
   - **Mac shortcuts → Ctrl** (on by default)
   - **Lock mouse**: when unticked, the app uses *direct mode*. The PC cursor follows your pointer over the picture, which also suits tablets.
   - Win key, Esc, and a "Keys…" menu (Ctrl+Shift+Esc, Alt+Tab, Alt+F4, Win+D, Win+L, …)
   - **Paste text**
   - fps, bandwidth and round-trip readout

Only one device controls the PC at a time. If a second device logs in, it takes over, and the first one is told "Another device logged in and took over control". If the connection drops, the page reconnects automatically.

### Key mapping

| On the Mac | Sent to Windows |
|---|---|
| Cmd (with "Mac shortcuts" on) | Ctrl: Cmd+C, Cmd+V, Cmd+Z, Cmd+A, Cmd+S work as Ctrl+… |
| Cmd (with "Mac shortcuts" off) | Win key |
| Option | Alt (Option+Tab = Alt+Tab) |
| Ctrl | Ctrl |
| Cmd+Shift+V or "Paste text" | types the **Mac clipboard** as text on the PC |
| Cmd+V | Ctrl+V, which pastes the **PC's** clipboard |
| Esc | releases the mouse lock. Use the toolbar Esc button to send Esc to the PC |
| "⊞ Win" button | Windows key |

Keys are sent by physical position (`KeyboardEvent.code` → scan code). The PC's own keyboard layout decides which character you get, just like a USB keyboard plugged into the PC. Text from "Paste text" is typed as Unicode, so it does not depend on the layout.

## Limitations

- **The browser or macOS keeps some keys:** Cmd+Tab, Cmd+Q, Cmd+Space, Cmd+H, Mission Control, and Cmd+W/Cmd+T/Cmd+N outside fullscreen. In fullscreen the page asks for `navigator.keyboard.lock()`, which captures more keys in Chrome. That API only works on secure pages (https or localhost), so over plain `http://<ip>` it is not available.
- **Ctrl+Alt+Del cannot be sent.** Windows only accepts it from real hardware. Use Keys… → Ctrl+Shift+Esc to open Task Manager.
- **No audio.** No file transfer.
- **UAC prompts, the lock screen and admin windows:** the stream shows black or freezes, and input to them is blocked by Windows. Running Web Remote as administrator allows input to admin windows, but the secure desktop still can't be captured.
- **Plain HTTP, no TLS.** This is meant for a local network only. Your protection is the hotspot's WPA2 password and the access code:
  - 5 wrong codes lock that address out for 60 s, and there is also a global limit.
  - The code is compared in constant time.
  - The session cookie is a random HttpOnly, SameSite=Strict token.
  - The WebSocket needs the token and an Origin that matches the Host.
  - Nothing except the page and its two endpoints is served.

  Don't forward the port to the internet.
- **The mouse lock needs a click**, as all browsers require. If the browser refuses it, untick "Lock mouse" to use direct mode.
- **Picture quality:** the stream is JPEG over WebSocket. Each frame is sent only after the browser confirms the last one, so the stream adapts to the Wi-Fi speed. Frames that haven't changed are skipped. Lower Quality or Size if it feels slow.

## Mouse modes (Windows side)

"Precise mouse" is on by default. Relative movement is applied 1:1 from the current cursor position, so the Windows pointer speed and "Enhance pointer precision" settings don't affect it. Untick it for games that read raw mouse input; the app then sends raw relative `MOUSEEVENTF_MOVE` deltas.

## Building (works from a Mac)

```sh
cd webremote
dotnet build WebRemote.sln
# Windows exe (win-x64, self-contained, single file):
dotnet publish src/WinApp -c Release -o /tmp/wr && cp /tmp/wr/WebRemote.exe dist/
# Run the server on the Mac with a fake screen, then open http://localhost:8090 :
WR_PORT=8090 WR_CODE=123456 dotnet run --project src/DevHost
```

DevHost shows a moving test pattern on two fake monitors and prints every input event, for example `INPUT key down KeyC mods=Ctrl` or `INPUT move rel 17 -9`.

## Protocol (for reference)

The server sends two kinds of WebSocket messages to the browser:

- **Binary:** one JPEG frame. The browser replies `{"t":"ack"}` after drawing it.
- **Text:** `hello` (list of monitors and the current monitor), `stats` (fps, kbps, skipped frames, capture ms), `pong`, `takenover`, `disconnected`.

The browser sends these JSON messages to the server:

| Message | Meaning |
|---|---|
| `{"t":"key","code":"KeyC","down":true,"ctrl":true,…}` | key down or up |
| `{"t":"mm","dx":..,"dy":..}` | relative mouse move |
| `{"t":"ma","x":0..1,"y":0..1}` | absolute mouse move |
| `{"t":"mb","b":0..4,"down":..}` | mouse button |
| `{"t":"wh","dx":..,"dy":..}` | wheel, in units of 120 per notch; dy > 0 scrolls up |
| `{"t":"text","s":"…"}` | type text |
| `{"t":"release"}` | release all keys and buttons |
| `{"t":"set","fps":..,"quality":..,"maxWidth":..,"monitor":..}` | stream settings and monitor |
| `{"t":"ping","ts":..}` | round-trip check |
