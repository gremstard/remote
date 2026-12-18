# Cardputer Remote

Turn an **M5Stack Cardputer ADV** into a wireless **screen viewer + keyboard + mouse** for your Mac or Windows PC, and a pocket **Claude / Claude Code** client.

It started as a Mac port of [WiFi Remote Display ADV](https://github.com/Zeloksa/WiFi-Remote-Display-ADV) by Zeloksa. It keeps every
control the original has (zoom, pan, follow mouse, sharpen, pause, brightness, monitor switch, info, speaker volume,
first-zoom follow prompt). It adds full remote control of the computer, native host apps, code pairing, a command
console, quick actions, a gyro air-mouse and a USB keyboard/mouse mode.

## Download

Get the files from the [latest release](../../releases/latest):

| File | What it is |
|---|---|
| `CardputerRemote-Mac.zip` | Mac menu bar app (macOS 14+, Apple silicon; Intel Macs: build from source) |
| `CardputerRemote-Windows.exe` | Windows tray app (Windows 10/11 x64, no install, no admin) |
| `CardputerRemoteMac-ADV.bin` | Cardputer firmware for both apps, full image: flash at `0x0` |
| `CardputerRemoteMac-ADV-app.bin` | Same firmware, app only: for M5Launcher / Bruce from the SD card |
| `CardputerExtender-ADV.bin` / `-app.bin` | Separate firmware: turns the Cardputer into a Wi-Fi extender (see [extender](firmware/CardputerExtender/README.md)) |
| `WebRemote.exe` | Separate app: control a Windows PC from a Mac's web browser over the PC's own hotspot (see [Web Remote](webremote/README.md)) |

> **Not yet tested on real hardware.** The protocol, pairing, streaming and Claude bridge pass automated tests with a simulated
> Cardputer, but the firmware, the Windows apps and Web Remote have only been compiled. Please open an issue if something doesn't work.

The apps are unsigned. On the Mac: right-click the app → **Open** the first time. On Windows: SmartScreen → **More info** → **Run anyway**.

## Source layout
```
mac/                          Swift menu bar app        (./build.sh [install])
windows/                      C# (.NET 10) tray app + tests  (see windows/README.md)
firmware/CardputerRemoteMac/  Cardputer firmware         (./build_and_flash.sh [flash])
firmware/CardputerExtender/   Wi-Fi extender firmware    (./build_extender.sh [flash])
webremote/                    Web Remote (C#, .NET 10)   (see webremote/README.md)
```

---

## 1. Install

### Mac app
`dist/Cardputer Remote.app` is already built and installed in `~/Applications`. To rebuild and reinstall (to /Applications if writable, otherwise ~/Applications):
```bash
cd mac && ./build.sh install
```
Requires macOS 14+. The app lives in the **menu bar** (keyboard icon). On first launch it asks for two permissions:

| Permission | Why |
|---|---|
| **Screen Recording** | To stream the screen. Quit and reopen the app after granting it. |
| **Accessibility** | To type, move the mouse and click. |

macOS also asks once for **Local Network** access. Allow it.

> The app is ad-hoc signed. If you rebuild it, macOS treats it as a new app: remove the old entries in System Settings → Privacy and grant them again.

### Cardputer firmware
1. Plug the Cardputer ADV into the Mac with USB-C.
2. Run:
   ```bash
   cd firmware && ./build_and_flash.sh flash
   ```
   If no port is found, **hold G0 while plugging in** (download mode) and run it again. The firmware acts as a USB keyboard
   and mouse (TinyUSB), so later flashes also need download mode.
3. Press reset.

You can also flash `dist/CardputerRemoteMac-ADV.bin` at offset `0x0` with any ESP32 flasher (esptool, the web flasher, M5Burner's custom firmware).
Arduino IDE settings: board **M5Cardputer**, **USB Mode: USB-OTG (TinyUSB)**, **Partition: Huge APP**, libraries M5Cardputer ≥ 1.1, M5Unified, M5GFX.

---

## 2. First connection
1. **Wi-Fi.** Pick your network on the Cardputer and type the password. Only 2.4 GHz works. The computer can be on any band or Ethernet on the same LAN.
2. **Pair.** On the Cardputer choose **Pair with a computer**. It shows a **6-digit code**. Type that code into **Pair a Cardputer** in the
   Mac or Windows app and click **Pair**. Five wrong tries make the Cardputer show a new code.
3. **Connect.** Choose **Connect to <your computer>** (or press `G`). With *Auto-connect* on (the default), it connects at every boot.

No Wi-Fi? Choose **USB keyboard + mouse** on the home screen (or **Skip** in Wi-Fi setup). The same keymap then works over the cable with no app needed.

**Open Mac app (via USB)** makes the Cardputer type ⌘-Space → "Cardputer Remote" → Enter on the Mac, then connect.

---

## 3. Claude mode (chat + Claude Code)

Press **C** on the home screen (or choose **Claude: chat + code**). It works like the Chat and Code tabs of the Claude desktop app,
on the Cardputer. Claude runs on your Mac through the **Claude Code CLI**, under your normal Claude login.
It needs **no admin rights**, **no Screen Recording / Accessibility** permission and **no API key**.

**One-time Mac setup**
1. Install Claude Code if it isn't there yet (claude.com/code). It installs per-user.
2. In the Cardputer Remote menu bar app, under **Claude Code**, click **Sign in…**. Terminal opens `claude auth login`. Sign in with your Claude account.
3. Optional: **Pinned folders** (they appear first when you start a code session) and **Allow "bypass permissions" mode**.

**On the Cardputer**
| Where | Keys |
|---|---|
| List | `TAB` Chat ⇄ Code · `;` `.` move · `ENTER` open · `N` new · `R` rename · `X` end session · `D` remove from list · `I` status · `H` help · `` ` `` home |
| New code session | Pick a recent / pinned folder, or browse the Mac. Then set model, effort and permission mode, and start |
| Conversation | Type, then `ENTER` send · `fn+ENTER` new line · `fn+,` `fn+/` move cursor · `fn+;` `fn+.` scroll · `fn+[` `fn+]` page · `fn+G` jump to end · `` fn+` `` stop Claude · `TAB` menu · `` ` `` (empty line) back |
| Permission prompt | `Y`/`ENTER` allow once · `A` always allow · `N` deny · `` ` `` later (`ENTER` on an empty line reopens it) |
| Claude asks a question | Pick an option (`SPACE` ticks for multi-select) or type your own answer |

The **TAB menu** changes the model (opus / sonnet / haiku / fable), the permission mode (ask, accept edits, plan, auto, don't ask,
bypass), and the effort. It also compacts the context, renames, shows cost and context use, and stops or ends the session.
**Type last reply on Mac** types Claude's last answer on the Mac over USB.
Slash commands like `/compact` or `/cost` work when typed.

Sessions are real Claude Code sessions (`~/.claude/projects`), so the Code tab also lists the ones you started in the desktop app or
the terminal. If one is open there right now, the Cardputer offers to continue a copy. Sessions keep running when you leave the
screen, and the list shows which ones are working (blue) or waiting for you (orange). An idle session's process exits after 30 minutes
and resumes when you send the next message. Chats use web search and fetch, and have no file or shell access.

Settings → **At startup: Claude** boots straight into Claude mode.

---

## 4. Controls

The Cardputer has two modes. **TAB** (in VIEW) or **fn+TAB** switches between them. A small badge at the bottom-right of the video shows the state:
`V`/`R` = VIEW/REMOTE, `M`/`K` = arrows move the MOUSE or send arrow KEYS, `A` = air mouse. Red means a mouse button is held. Orange means real-fn is armed.

### VIEW mode: keys control the picture (same as the original)
| Key | Action |
|---|---|
| `=` / `-` | Zoom in / out (1x … 24x, Retina-sharp). The first zoom asks about follow mode |
| `SPACE` | Zoom reset (1x) |
| `ENTER` | **Read zoom**: zoom to a readable level at the **text caret** (or mouse) and follow it. Press again to exit |
| `;` `.` `,` `/` | Pan up / down / left / right |
| `F` | Follow: off → mouse → text caret |
| `1` | Sharpen: off / normal / high |
| `2` | Color: normal / grayscale / hi-contrast / invert / dark-reader / night |
| `3` | Aspect: fit (letterbox) / fill (crop) / stretch |
| `4` | Window focus: show only the front window |
| `5` | FPS cap (10–30) |
| `6` | Cursor overlay: hidden / auto / always |
| `P` | Pause (freeze the frame to read it) |
| `B` | Brightness |
| `M` | Next monitor |
| `I` | Info (fps, quality, latency, RSSI, battery) |
| `0` / `9` | Cardputer speaker volume up / down |
| `` ` `` or `DEL` | Disconnect (asks first) |
| `H` `Q` `C` `K` `G` `S` | Help, Quick actions, Console, Settings, Air mouse, Screenshot |

### REMOTE mode: the keyboard types on the Mac
Every key goes to the Mac, auto-repeat included. `Aa` = Shift, `ctrl` = Control, `opt` = Option, `alt` = Command.
The Cardputer's bottom row matches a Mac's order. You can swap opt/alt in Settings.
Modifiers are really *held*, so ⌘-Tab app switching, ⌘-click and ⇧-click work as on a real keyboard.

### fn layer (both modes)
| Keys | Action |
|---|---|
| **fn tap** (alone) | **Toggle arrows: MOUSE ⇄ KEYS** |
| fn + `;` `.` `,` `/` | Move the mouse (accelerates) **or** arrow keys. +`Aa` = fast / shift-select, +`ctrl` = slow / precise |
| fn + `ENTER` | Left click. Hold it and move to **drag**. Tap twice to double-click |
| fn + `'` | Right click |
| fn + `\` | Middle click |
| fn + `L` | Drag lock (hold the left button until fn+L or fn+ENTER) |
| fn + `[` / `]` | Scroll up / down (+`Aa` = sideways) |
| fn + `` ` `` | **Escape** |
| fn + `DEL` | Forward delete |
| fn + `SPACE` | Spotlight |
| fn + `A` | ⌘-Tab |
| fn + `T` / `D` | Mission Control / Show Desktop |
| fn + `=` `-` `0` `9` | Zoom in / out / reset / read-zoom |
| fn + `1`…`5` | Sharpen / color / aspect / window focus / FPS |
| fn + `6` `7` `8` | Mute / volume − / volume + (Mac) |
| fn + `F` `M` `P` `B` `I` | Follow / monitor / pause / brightness / info |
| fn + `X` / `R` | Cursor overlay / refresh frame |
| fn + `G` | **Air mouse** (tilt the Cardputer to point, using the ADV's BMI270 gyro) |
| fn + `S` | Full-resolution screenshot to the Mac Desktop |
| fn + `Q` | Quick actions menu |
| fn + `C` | Command console |
| fn + `K` / `H` | Settings / help |
| fn + `TAB` | VIEW ⇄ REMOTE (exits USB mode) |

### Real fn / Globe key: **Aa + fn**
Tap **Aa+fn** together to arm the *real* Mac fn key for the next key:

| Then | Sends |
|---|---|
| `;` `.` `,` `/` | Page Up, Page Down, Home, End |
| `1`…`0`, `-`, `=` | F1 … F12 |
| `DEL` | Forward delete |
| `F` `E` `A` `C` `N` `Q` `D` … | Globe shortcuts (fullscreen, emoji, Dock, Control Center, Notifications, Quick Note, dictation…) |
| **Aa+fn again** | The Globe/fn key by itself |

---

## 5. Quick actions (fn+Q)
Spotlight, Mission Control, App windows, Show desktop, Launchpad/Apps, Notification Center, Control Center, Emoji, Dictation,
next app/window, play/pause/next/prev, volume/mute, display brightness, keyboard backlight, copy/cut/paste/undo/redo/select all,
find, save, new/reopen/close/next/prev tab, reload, full screen, minimize, hide, quit, Force Quit, tile left/right/fill,
app zoom ±/reset, **macOS Zoom** on/±, screenshots (full/area/tool), lock, display sleep, sleep, VoiceOver.
The menu also switches mode, arrow mode and air mouse, and opens Settings, Help and Disconnect.

## 6. Console (fn+C)
Type commands that run on the Mac. Output shows on the Cardputer. fn+`;`/fn+`.` = history, fn+`,`/fn+`/` = scroll, fn+`` ` `` = close.

```
apps  open <app|path>  switch <app>  quit <app>  kill <app>  hide <app>
url <site>  search <words>  find <file name>
vol [0-100|+|-]  mute  unmute  play  next  prev  say <text>
type <text>  keys <combo e.g. cmd+shift+t>  clip  copy <text>  paste
lock  sleep  dsleep  dark [on|off]  shot  notify <text>
shortcut <name>  shortcuts  battery  ip  wifi  uptime  date
cpu  mem  disk  top  host  calc <expr>  ls <dir>  cat <file>
zoom <n>  mon <n>  fps <n>  color <n>  sharp <0-2>  quality <n>
sh <command>     (only if "Allow shell commands" is on in the Mac app)
clear  exit
```

## 7. Settings (fn+K, or Settings on the home screen)
Mouse speed, scroll speed, air-mouse sensitivity/hold/invert, key click sound, speaker volume, brightness, opt/alt mapping,
**input route** (Wi-Fi, Auto = USB when plugged in for zero-latency typing, or USB), auto-connect, start mode, screen dim, mode badge.
From the home screen you can also pair another Mac, forget the pairing, or change Wi-Fi.

Mac app settings: Unicode typing (for non-US keyboard layouts), allow shell commands, max FPS, max JPEG quality, packet pacing,
default aspect, launch at login. The app also shows a **live preview** of exactly what the Cardputer is showing.

---

## 8. How it works / security
* **Video:** ScreenCaptureKit captures at native Retina resolution. CoreImage crops/zooms/filters it to 240×135 and sends a baseline JPEG
  over UDP in 1400-byte chunks. The Cardputer ACKs each frame, so the Mac never floods it. JPEG quality adapts to loss and latency,
  and unchanged frames aren't resent.
* **Pairing:** the Cardputer shows a random 6-digit code. Both sides exchange random nonces and derive the key with HMAC-SHA256
  keyed by the code; each side proves it knows the code before the pairing is saved. The key itself never goes over the air,
  but a 6-digit code can be brute-forced offline by someone who captured the exchange, so pair on a network you trust.
* **Every control packet** (keys, mouse, commands) is signed with HMAC-SHA256 using a per-session nonce and a sequence number.
  Anything else on your LAN can't type on your Mac or replay old packets, and video only goes to the authenticated device.
* **Claude mode:** the Mac app runs `claude -p --input-format stream-json --output-format stream-json --permission-prompt-tool stdio`
  per session and relays permission prompts to the Cardputer. The Cardputer pulls the transcript by byte offset over the same
  signed channel, so dropped packets are simply re-requested.
* Ports: UDP **1234** (Cardputer) and **1235** (Mac).

## 9. Troubleshooting
| Problem | Fix |
|---|---|
| "MAC NOT FOUND" | Is the menu bar app running? Same Wi-Fi? Some guest/mesh networks block device-to-device traffic (client isolation). |
| Black screen / "ALLOW SCREEN RECORDING" | Grant Screen Recording, then quit and reopen the app. |
| Keys/mouse do nothing | Grant Accessibility (the menu shows a warning). |
| Wrong characters typed | Your Mac uses a non-US layout: turn on *Unicode typing* in the Mac app. |
| Choppy video | Move closer to the router, lower Max FPS, or increase packet pacing in the Mac app. |
| Claude: "NO CLAUDE CODE" / "not signed in" | Install Claude Code on the Mac, then in the menu bar app click **Claude Code → Sign in…** |
| Claude: a session is "in use on the Mac" | It's open in the desktop app or a terminal. Continue a copy, or close it there first |
| Can't flash | Hold G0 while plugging in USB-C, then run `./build_and_flash.sh flash`. |

## Windows notes
* Keys: **opt** = Windows key, **alt** = Alt, **fn + letter** = Win + letter (fn+D desktop, fn+A quick settings).
* No admin needed. Windows Firewall blocks unsolicited incoming UDP for normal users, so the PC announces itself every second and
  the Cardputer replies directly to it, which the firewall allows. If Windows asks about firewall access, Cancel is fine.
* Windows ignores injected input into apps running as administrator, and Ctrl+Alt+Del can't be sent.

## Credits & license
Based on **WiFi Remote Display ADV** by Engineer Zeloksa, licensed CC BY-NC 4.0
(<https://github.com/Zeloksa/WiFi-Remote-Display-ADV>). This project re-implements it for macOS and Windows, reuses its idea and its
UDP frame-chunk header, and adds the features listed above. It is released under the same license,
[CC BY-NC 4.0](LICENSE): free to use, share and change for **non-commercial** purposes, with credit.
