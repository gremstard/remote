import Foundation
import AppKit

/// Console commands typed on the Cardputer (`X <line>`), plus named quick actions (`A <name>`).
final class CommandRunner {
    let injector: InputInjector
    var allowShell: () -> Bool = { false }
    /// Hooks into the streaming engine (zoom, monitor, screenshot...).
    var engineCommand: ((String) -> String?)?

    init(injector: InputInjector) { self.injector = injector }

    static let helpText = """
    APPS & WINDOWS
     apps            running apps
     open <app|path> launch / open
     switch <app>    bring app to front
     quit <app>      quit app  (kill = force)
     hide <app>      hide app
     url <address>   open a web page
     search <words>  web search
     find <name>     Spotlight file search
    SOUND & MEDIA
     vol [0-100|+|-] volume   mute / unmute
     play pause next prev
     say <text>      speak on the Mac
    KEYS & TEXT
     type <text>     type text on the Mac
     keys <combo>    e.g. keys cmd+shift+t
     clip            show Mac clipboard
     copy <text>     set Mac clipboard
     paste           paste (cmd+v)
    SYSTEM
     lock  sleep  dsleep (display off)
     dark [on|off]   dark mode
     shot            screenshot to Desktop
     notify <text>   Mac notification
     shortcut <name> run a Shortcut
     shortcuts       list Shortcuts
     battery ip wifi uptime date
     cpu mem disk top host
     calc <expr>     calculator
     ls <dir>  cat <file>
     sh <command>    shell (enable in Mac app)
    VIEW
     zoom <1-24>  mon <n>  fps <n>
     color <n>    sharp <0-2>
    """

    /// Runs a command line; `reply` may be called multiple times (always delivered on the engine queue by the caller).
    func run(_ line: String, reply: @escaping ([String]) -> Void) {
        let trimmed = line.trimmingCharacters(in: .whitespaces)
        guard !trimmed.isEmpty else { return }
        let parts = trimmed.split(separator: " ", maxSplits: 1).map(String.init)
        let cmd = parts[0].lowercased()
        let arg = parts.count > 1 ? parts[1] : ""

        func ok(_ s: String) { reply([s]) }
        func shell(_ command: String, maxLines: Int = 60) {
            DispatchQueue.global(qos: .userInitiated).async {
                let out = CommandRunner.runShell(command)
                var lines = out.split(separator: "\n", omittingEmptySubsequences: false).map(String.init)
                while lines.last?.isEmpty == true { lines.removeLast() }
                if lines.count > maxLines { lines = Array(lines.prefix(maxLines)) + ["... (\(lines.count - maxLines) more lines)"] }
                reply(lines.isEmpty ? ["(no output)"] : lines)
            }
        }
        func osa(_ script: String, okText: String? = nil) {
            DispatchQueue.global(qos: .userInitiated).async {
                let (out, err) = CommandRunner.runAppleScript(script)
                if let err { reply(["error: \(err)"]) }
                else { reply([okText ?? (out.isEmpty ? "ok" : out)]) }
            }
        }
        func q(_ s: String) -> String { s.replacingOccurrences(of: "\\", with: "\\\\").replacingOccurrences(of: "\"", with: "\\\"") }

        switch cmd {
        case "help", "?":
            reply(CommandRunner.helpText.components(separatedBy: "\n"))
        case "apps":
            let apps = NSWorkspace.shared.runningApplications.filter { $0.activationPolicy == .regular }
            let front = NSWorkspace.shared.frontmostApplication?.processIdentifier
            reply(apps.map { ($0.processIdentifier == front ? "> " : "  ") + ($0.localizedName ?? "?") })
        case "open", "launch", "run":
            guard !arg.isEmpty else { return ok("usage: open <app or path>") }
            let path = (arg as NSString).expandingTildeInPath
            if FileManager.default.fileExists(atPath: path) {
                NSWorkspace.shared.open(URL(fileURLWithPath: path)); ok("opened \(arg)")
            } else {
                shell("/usr/bin/open -a \"\(q(arg))\" 2>&1 && echo opened \"\(q(arg))\"")
            }
        case "switch", "focus", "front":
            if let app = findApp(arg) { app.activate(); ok("switched to \(app.localizedName ?? arg)") } else { ok("not running: \(arg)") }
        case "quit":
            if let app = findApp(arg) { app.terminate(); ok("quit \(app.localizedName ?? arg)") } else { ok("not running: \(arg)") }
        case "kill":
            if let app = findApp(arg) { app.forceTerminate(); ok("killed \(app.localizedName ?? arg)") } else { ok("not running: \(arg)") }
        case "hide":
            if let app = findApp(arg) { app.hide(); ok("hidden \(app.localizedName ?? arg)") } else { ok("not running: \(arg)") }
        case "url", "web", "go":
            var s = arg
            if !s.contains("://") { s = "https://" + s }
            if let u = URL(string: s) { NSWorkspace.shared.open(u); ok("opening \(s)") } else { ok("bad url") }
        case "search", "google":
            let enc = arg.addingPercentEncoding(withAllowedCharacters: .urlQueryAllowed) ?? arg
            if let u = URL(string: "https://www.google.com/search?q=\(enc)") { NSWorkspace.shared.open(u); ok("searching: \(arg)") }
        case "find":
            guard !arg.isEmpty else { return ok("usage: find <name>") }
            shell("/usr/bin/mdfind -name \"\(q(arg))\" 2>/dev/null | head -40 | sed \"s|^$HOME|~|\"")
        case "vol", "volume":
            if arg.isEmpty { osa("output volume of (get volume settings)") }
            else if arg == "+" || arg == "up" { injector.media(.volUp); ok("volume up") }
            else if arg == "-" || arg == "down" { injector.media(.volDown); ok("volume down") }
            else if let v = Int(arg) { osa("set volume output volume \(max(0, min(100, v)))", okText: "volume \(v)%") }
            else { ok("usage: vol [0-100|+|-]") }
        case "mute": osa("set volume with output muted", okText: "muted")
        case "unmute": osa("set volume without output muted", okText: "unmuted")
        case "play", "pause", "pp": injector.media(.play); ok("play/pause")
        case "next": injector.media(.next); ok("next track")
        case "prev", "previous": injector.media(.prev); ok("previous track")
        case "say":
            shell("/usr/bin/say \"\(q(arg))\"; echo said")
        case "type":
            injector.typeText(arg); ok("typed \(arg.count) chars")
        case "enter":
            _ = injector.combo("enter"); ok("enter")
        case "keys", "key", "combo":
            ok(injector.combo(arg) ? "pressed \(arg)" : "unknown combo: \(arg)")
        case "clip", "clipboard":
            let s = NSPasteboard.general.string(forType: .string) ?? "(clipboard has no text)"
            reply(s.components(separatedBy: .newlines).prefix(80).map { String($0) })
        case "copy":
            NSPasteboard.general.clearContents(); NSPasteboard.general.setString(arg, forType: .string); ok("copied to clipboard")
        case "paste":
            _ = injector.combo("cmd+v"); ok("pasted")
        case "lock":
            _ = injector.combo("ctrl+cmd+q"); ok("locked")
        case "sleep":
            osa("tell application \"System Events\" to sleep", okText: "sleeping")
        case "dsleep", "displaysleep", "screenoff":
            shell("/usr/bin/pmset displaysleepnow; echo display off")
        case "dark":
            let v = arg.lowercased()
            let expr = v == "on" ? "true" : v == "off" ? "false" : "not dark mode"
            osa("tell application \"System Events\" to tell appearance preferences to set dark mode to \(expr)", okText: "dark mode updated")
        case "notify":
            osa("display notification \"\(q(arg))\" with title \"Cardputer\"", okText: "notification sent")
        case "shortcut":
            guard !arg.isEmpty else { return ok("usage: shortcut <name>") }
            shell("/usr/bin/shortcuts run \"\(q(arg))\" 2>&1; echo done")
        case "shortcuts":
            shell("/usr/bin/shortcuts list 2>&1 | head -60")
        case "battery", "batt":
            shell("/usr/bin/pmset -g batt | tail -n +2 | sed 's/-InternalBattery-0 (id=[0-9]*)//'")
        case "ip":
            shell("for i in en0 en1 en2; do a=$(/usr/sbin/ipconfig getifaddr $i); [ -n \"$a\" ] && echo \"$i $a\"; done; echo public: $(/usr/bin/curl -s -m 3 https://api.ipify.org || echo n/a)")
        case "wifi":
            shell("/usr/sbin/networksetup -getairportnetwork en0 2>&1; /usr/sbin/ipconfig getsummary en0 2>/dev/null | /usr/bin/grep -E ' SSID|RSSI|Channel' | head -5")
        case "uptime": shell("/usr/bin/uptime")
        case "date", "time": ok(DateFormatter.localizedString(from: Date(), dateStyle: .full, timeStyle: .medium))
        case "cpu": shell("/usr/bin/top -l 1 -n 0 | /usr/bin/grep -E 'CPU usage|Load Avg'")
        case "mem": shell("/usr/bin/top -l 1 -n 0 | /usr/bin/grep PhysMem; /usr/bin/memory_pressure | tail -1")
        case "disk", "df": shell("/bin/df -h / /System/Volumes/Data 2>/dev/null | awk '{print $1, $2, $3, $4, $5}'")
        case "top", "ps": shell("/bin/ps -Arco pcpu,comm | head -16")
        case "host", "hostname": ok(Host.current().localizedName ?? ProcessInfo.processInfo.hostName)
        case "whoami": ok(NSUserName())
        case "calc", "=":
            let expr = arg.replacingOccurrences(of: "x", with: "*").replacingOccurrences(of: "^", with: "**")
            shell("echo \"scale=6; \(arg.replacingOccurrences(of: "\"", with: ""))\" | /usr/bin/bc -l 2>&1 || /usr/bin/python3 -c \"print(\(q(expr)))\"")
        case "ls":
            let dir = arg.isEmpty ? "~" : arg
            shell("/bin/ls -1Ap \"\((dir as NSString).expandingTildeInPath)\" 2>&1 | head -80")
        case "cat":
            shell("/usr/bin/head -c 6000 \"\((arg as NSString).expandingTildeInPath)\" 2>&1", maxLines: 120)
        case "sh", "$", "!":
            if allowShell() { shell(arg + " 2>&1", maxLines: 120) }
            else { ok("shell disabled: enable 'Allow shell commands' in the Mac menu bar app") }
        case "shot", "screenshot":
            shell("f=\"$HOME/Desktop/Cardputer Shot $(date +%Y-%m-%d\\ at\\ %H.%M.%S).png\"; /usr/sbin/screencapture -x \"$f\" && echo saved to Desktop")
        default:
            if let r = engineCommand?(trimmed) { ok(r) }
            else { ok("unknown command '\(cmd)'. type help") }
        }
    }

    private func findApp(_ name: String) -> NSRunningApplication? {
        let n = name.lowercased()
        let apps = NSWorkspace.shared.runningApplications.filter { $0.activationPolicy == .regular }
        return apps.first { ($0.localizedName ?? "").lowercased() == n }
            ?? apps.first { ($0.localizedName ?? "").lowercased().hasPrefix(n) }
            ?? apps.first { ($0.localizedName ?? "").lowercased().contains(n) }
    }

    // MARK: Quick actions

    /// Returns an OSD string to show on the Cardputer, or nil if unknown.
    func action(_ name: String) -> String? {
        let inj = injector
        switch name.lowercased() {
        case "spotlight": _ = inj.combo("cmd+space"); return "SPOTLIGHT"
        case "mission": _ = inj.combo("ctrl+up"); return "MISSION CONTROL"
        case "appexpose": _ = inj.combo("ctrl+down"); return "APP WINDOWS"
        case "desktop": _ = inj.combo("f11"); return "SHOW DESKTOP"
        case "launchpad":
            if NSWorkspace.shared.urlForApplication(withBundleIdentifier: "com.apple.launchpad.launcher") != nil {
                CommandRunner.runShellAsync("/usr/bin/open -b com.apple.launchpad.launcher")
            } else { CommandRunner.runShellAsync("/usr/bin/open -a Apps || /usr/bin/open /System/Applications") }
            return "LAUNCHPAD / APPS"
        case "notif": _ = inj.combo("fn+n"); return "NOTIFICATIONS"
        case "control": _ = inj.combo("fn+c"); return "CONTROL CENTER"
        case "emoji": _ = inj.combo("ctrl+cmd+space"); return "EMOJI & SYMBOLS"
        case "dictation": inj.globeTap(); usleep(80_000); inj.globeTap(); return "DICTATION"
        case "globe": inj.globeTap(); return "GLOBE (fn)"
        case "shot": _ = inj.combo("cmd+shift+3"); return "SCREENSHOT"
        case "shotsel": _ = inj.combo("cmd+shift+4"); return "SELECT AREA"
        case "shotui": _ = inj.combo("cmd+shift+5"); return "SCREENSHOT TOOL"
        case "lock": _ = inj.combo("ctrl+cmd+q"); return "LOCK SCREEN"
        case "dsleep": CommandRunner.runShellAsync("/usr/bin/pmset displaysleepnow"); return "DISPLAY SLEEP"
        case "sleep": CommandRunner.runShellAsync("/usr/bin/osascript -e 'tell application \"System Events\" to sleep'"); return "SLEEP"
        case "play": inj.media(.play); return "PLAY / PAUSE"
        case "next": inj.media(.next); return "NEXT TRACK"
        case "prev": inj.media(.prev); return "PREVIOUS TRACK"
        case "volup": inj.media(.volUp); return "VOLUME +"
        case "voldown": inj.media(.volDown); return "VOLUME -"
        case "mute": inj.media(.mute); return "MUTE"
        case "brup": inj.media(.brightUp); return "BRIGHTNESS +"
        case "brdown": inj.media(.brightDown); return "BRIGHTNESS -"
        case "kbup": inj.media(.illumUp); return "KEYBOARD LIGHT +"
        case "kbdown": inj.media(.illumDown); return "KEYBOARD LIGHT -"
        case "copy": _ = inj.combo("cmd+c"); return "COPY"
        case "cut": _ = inj.combo("cmd+x"); return "CUT"
        case "paste": _ = inj.combo("cmd+v"); return "PASTE"
        case "undo": _ = inj.combo("cmd+z"); return "UNDO"
        case "redo": _ = inj.combo("cmd+shift+z"); return "REDO"
        case "selall": _ = inj.combo("cmd+a"); return "SELECT ALL"
        case "find": _ = inj.combo("cmd+f"); return "FIND"
        case "save": _ = inj.combo("cmd+s"); return "SAVE"
        case "newtab": _ = inj.combo("cmd+t"); return "NEW TAB"
        case "reopentab": _ = inj.combo("cmd+shift+t"); return "REOPEN TAB"
        case "closetab": _ = inj.combo("cmd+w"); return "CLOSE"
        case "nexttab": _ = inj.combo("ctrl+tab"); return "NEXT TAB"
        case "prevtab": _ = inj.combo("ctrl+shift+tab"); return "PREV TAB"
        case "refresh": _ = inj.combo("cmd+r"); return "RELOAD"
        case "quitapp": _ = inj.combo("cmd+q"); return "QUIT APP"
        case "hideapp": _ = inj.combo("cmd+h"); return "HIDE APP"
        case "minimize": _ = inj.combo("cmd+m"); return "MINIMIZE"
        case "fullscreen": _ = inj.combo("ctrl+cmd+f"); return "FULL SCREEN"
        case "forcequit": _ = inj.combo("cmd+opt+esc"); return "FORCE QUIT"
        case "appswitch": _ = inj.combo("cmd+tab"); return "NEXT APP"
        case "winswitch": _ = inj.combo("cmd+`"); return "NEXT WINDOW"
        case "prefs": _ = inj.combo("cmd+,"); return "SETTINGS"
        case "zoomin": _ = inj.combo("cmd+="); return "APP ZOOM +"
        case "zoomout": _ = inj.combo("cmd+-"); return "APP ZOOM -"
        case "zoomreset": _ = inj.combo("cmd+0"); return "APP ZOOM RESET"
        case "syszoom": _ = inj.combo("opt+cmd+8"); return "macOS ZOOM TOGGLE"
        case "syszoomin": _ = inj.combo("opt+cmd+="); return "macOS ZOOM +"
        case "syszoomout": _ = inj.combo("opt+cmd+-"); return "macOS ZOOM -"
        case "tileleft": _ = inj.combo("fn+ctrl+left"); return "TILE LEFT"
        case "tileright": _ = inj.combo("fn+ctrl+right"); return "TILE RIGHT"
        case "tilefill": _ = inj.combo("fn+ctrl+f"); return "FILL SCREEN"
        case "voiceover": _ = inj.combo("cmd+f5"); return "VOICEOVER"
        default: return nil
        }
    }

    // MARK: Process helpers

    static func runShell(_ command: String, timeout: TimeInterval = 20) -> String {
        let p = Process()
        p.executableURL = URL(fileURLWithPath: "/bin/zsh")
        p.arguments = ["-lc", command]
        let pipe = Pipe()
        p.standardOutput = pipe
        p.standardError = pipe
        p.standardInput = FileHandle.nullDevice
        do { try p.run() } catch { return "failed: \(error.localizedDescription)" }
        let deadline = DispatchTime.now() + timeout
        DispatchQueue.global().asyncAfter(deadline: deadline) { if p.isRunning { p.terminate() } }
        let data = pipe.fileHandleForReading.readDataToEndOfFile()
        p.waitUntilExit()
        return String(decoding: data, as: UTF8.self)
    }

    static func runShellAsync(_ command: String) {
        DispatchQueue.global(qos: .userInitiated).async { _ = runShell(command) }
    }

    static func runAppleScript(_ source: String) -> (String, String?) {
        var err: NSDictionary?
        let result = NSAppleScript(source: source)?.executeAndReturnError(&err)
        if let err { return ("", (err[NSAppleScript.errorMessage] as? String) ?? "AppleScript error") }
        return (result?.stringValue ?? "", nil)
    }
}
