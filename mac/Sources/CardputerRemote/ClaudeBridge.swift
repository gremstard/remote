import Foundation

// ============================================================================
//  Claude bridge: runs Claude Code (the `claude` CLI) on this Mac for the Cardputer.
//
//  Each session is one `claude -p --input-format stream-json --output-format stream-json`
//  process. Permission prompts come back over stdio as `control_request` / `can_use_tool`
//  messages, are shown on the Cardputer, and are answered with `control_response`.
//  No Screen Recording / Accessibility permission is needed for any of this.
//
//  The transcript for the Cardputer is an append-only ASCII log of records:
//     \u{1}<kind><text>   kind: U user, A assistant, T tool call, R tool output,
//                               I info, E error
//  The Cardputer pulls it by byte offset (POLL), so lost UDP packets are just re-asked for.
// ============================================================================

struct CCSettings {
    var claudePath = ""          // empty = auto-detect
    var allowBypass = false      // allow "bypass permissions" mode from the Cardputer
    var defaultModel = "default"
    var pinnedFolders: [String] = []
}

final class CCPerm {
    let reqID: String
    let tool: String
    let input: [String: Any]
    let toolUseID: String?
    let suggestions: Any?
    let detail: String
    init(reqID: String, tool: String, input: [String: Any], toolUseID: String?, suggestions: Any?, detail: String) {
        self.reqID = reqID; self.tool = tool; self.input = input; self.toolUseID = toolUseID; self.suggestions = suggestions; self.detail = detail
    }
}

final class CCSession {
    let key: String              // id the Cardputer uses (stable)
    var cliID: String            // Claude Code's own session id (changes when forked)
    let kind: String             // "chat" | "code"
    var cwd: String
    var title: String
    var model: String
    var permMode: String
    var effort: String
    var resumeOnSpawn: Bool      // transcript exists on disk -> --resume
    var forkOnSpawn = false
    var process: Process?
    var stdin: FileHandle?
    var state = "idle"           // idle | start | run | wait | off(=idle, no process) | err
    var log: [UInt8] = []
    var logBase = 0
    var lastKind: UInt8 = 0
    var perms: [CCPerm] = []
    var cost: Double = 0
    var costBase: Double = 0     // cost from earlier processes of this session
    var lastActivity = Date()
    var streamedMsgIDs = Set<String>()
    var curMsgID: String?
    var inText = false
    var stderrTail = ""
    var userEnded = false
    var needLogin = false
    var outBuf = Data()
    var turnsThisProcess = 0
    var ctxTokens = 0

    init(key: String, cliID: String, kind: String, cwd: String, title: String, model: String, permMode: String, effort: String, resume: Bool) {
        self.key = key; self.cliID = cliID; self.kind = kind; self.cwd = cwd; self.title = title
        self.model = model; self.permMode = permMode; self.effort = effort; self.resumeOnSpawn = resume
    }
    var running: Bool { process?.isRunning ?? false }
    var logEnd: Int { logBase + log.count }
}

struct CCDiskInfo { var id: String; var path: String; var cwd: String; var title: String; var mtime: Date }

final class ClaudeBridge {
    let queue: DispatchQueue
    var settings = CCSettings()
    var onLog: ((String) -> Void)?
    var onChange: (() -> Void)?

    private(set) var sessions: [String: CCSession] = [:]
    private var diskCache: [String: (Date, CCDiskInfo?)] = [:]
    private var diskList: [CCDiskInfo] = []
    private var lastScan = Date.distantPast
    private var names: [String: String]
    private var hidden: Set<String>
    private lazy var env: [String: String] = buildEnv()
    private var loginState: (checked: Date, loggedIn: Int, version: String) = (.distantPast, -1, "")
    private var checkingLogin = false

    static let projectsDir = FileManager.default.homeDirectoryForCurrentUser.appendingPathComponent(".claude/projects")
    static let chatDir: String = {
        let base = FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask)[0]
            .appendingPathComponent("Cardputer Remote/Chats")
        try? FileManager.default.createDirectory(at: base, withIntermediateDirectories: true)
        return base.path
    }()
    static let home = FileManager.default.homeDirectoryForCurrentUser.path
    static let models = ["default", "opus", "sonnet", "haiku", "fable"]
    static let modes = ["default", "acceptEdits", "plan", "auto", "dontAsk", "bypassPermissions"]
    static let efforts = ["default", "low", "medium", "high", "xhigh", "max"]

    static let chatPrompt = """
    You are Claude, an AI assistant made by Anthropic. The user is chatting with you from an M5Stack Cardputer, \
    a tiny handheld with a 240x135 screen that shows about 40 characters by 13 lines and can only display ASCII. \
    Keep answers short and direct unless the user asks for more. Use plain text and short paragraphs. Avoid tables, \
    wide code blocks, emoji and heavy markdown. You can search the web and fetch pages when that helps.
    """
    static let codeAppend = """
    The user is driving this session remotely from an M5Stack Cardputer: a 40-column, 13-line ASCII screen with a \
    small keyboard. Keep your messages to the user short and plain. Avoid tables and wide code blocks in replies; \
    describe changes briefly instead of printing whole diffs.
    """

    init(queue: DispatchQueue) {
        self.queue = queue
        names = (UserDefaults.standard.dictionary(forKey: "cc.names") as? [String: String]) ?? [:]
        hidden = Set(UserDefaults.standard.stringArray(forKey: "cc.hidden") ?? [])
    }

    private func log(_ s: String) { onLog?("Claude: " + s) }

    // MARK: - Environment / CLI discovery

    private func buildEnv() -> [String: String] {
        var e = ProcessInfo.processInfo.environment
        // Never pass on markers of a parent Claude Code session (if the app was launched from one).
        for k in e.keys where k.hasPrefix("CLAUDE") { e[k] = nil }
        e["TERM"] = "dumb"
        if let p = Self.loginShellPATH(), !p.isEmpty { e["PATH"] = p }
        else { e["PATH"] = "\(Self.home)/.local/bin:/opt/homebrew/bin:/usr/local/bin:/usr/bin:/bin:/usr/sbin:/sbin" }
        return e
    }

    /// PATH from the user's login shell, so Claude Code's tools (git, node, brew...) work as in Terminal.
    static func loginShellPATH() -> String? {
        let p = Process()
        p.executableURL = URL(fileURLWithPath: ProcessInfo.processInfo.environment["SHELL"] ?? "/bin/zsh")
        p.arguments = ["-l", "-c", "printf '%s' \"$PATH\""]
        let out = Pipe(); p.standardOutput = out; p.standardError = FileHandle.nullDevice
        p.standardInput = FileHandle.nullDevice
        do { try p.run() } catch { return nil }
        let deadline = Date().addingTimeInterval(5)
        while p.isRunning && Date() < deadline { usleep(20000) }
        if p.isRunning { p.terminate(); return nil }
        let s = String(data: out.fileHandleForReading.readDataToEndOfFile(), encoding: .utf8) ?? ""
        return s.contains("/") ? s : nil
    }

    var claudePath: String? {
        let fm = FileManager.default
        if let t = ProcessInfo.processInfo.environment["CPR_CLAUDE"] { return t }   // tests
        if !settings.claudePath.isEmpty { return fm.isExecutableFile(atPath: settings.claudePath) ? settings.claudePath : nil }
        var cands = ["\(Self.home)/.local/bin/claude", "\(Self.home)/.claude/local/claude", "/opt/homebrew/bin/claude", "/usr/local/bin/claude"]
        for dir in (env["PATH"] ?? "").split(separator: ":") { cands.append("\(dir)/claude") }
        return cands.first { fm.isExecutableFile(atPath: $0) }
    }

    /// Checks `claude --version` and `claude auth status` in the background (cached 60 s).
    func refreshLoginState(force: Bool = false) {
        guard !checkingLogin, force || Date().timeIntervalSince(loginState.checked) > 60, let path = claudePath else { return }
        checkingLogin = true
        let env = self.env
        DispatchQueue.global().async { [weak self] in
            func run(_ args: [String]) -> String {
                let p = Process(); p.executableURL = URL(fileURLWithPath: path); p.arguments = args; p.environment = env
                let o = Pipe(); p.standardOutput = o; p.standardError = o; p.standardInput = FileHandle.nullDevice
                guard (try? p.run()) != nil else { return "" }
                let deadline = Date().addingTimeInterval(15)
                while p.isRunning && Date() < deadline { usleep(50000) }
                if p.isRunning { p.terminate() }
                return String(data: o.fileHandleForReading.readDataToEndOfFile(), encoding: .utf8) ?? ""
            }
            let ver = run(["--version"]).split(separator: " ").first.map(String.init) ?? "?"
            let st = run(["auth", "status"])
            var li = -1
            if let d = st.data(using: .utf8), let j = try? JSONSerialization.jsonObject(with: d) as? [String: Any], let b = j["loggedIn"] as? Bool { li = b ? 1 : 0 }
            self?.queue.async {
                guard let self else { return }
                self.loginState = (Date(), li, ver.trimmingCharacters(in: .whitespacesAndNewlines))
                self.checkingLogin = false
                self.onChange?()
            }
        }
    }
    var cliVersion: String { loginState.version }
    var loggedIn: Int { loginState.loggedIn }

    // MARK: - Text helpers

    /// ASCII for the Cardputer's bitmap fonts, keeping newlines.
    static func fold(_ s: String) -> String {
        var out = ""
        out.reserveCapacity(s.utf8.count)
        for u in s.unicodeScalars {
            switch u.value {
            case 10: out.append("\n")
            case 9: out += "  "
            case 13, 1: break
            case 32..<127: out.unicodeScalars.append(u)
            case 0x2018, 0x2019, 0x2032: out += "'"
            case 0x201C, 0x201D, 0x2033: out += "\""
            case 0x2013, 0x2014, 0x2212, 0x2500: out += "-"
            case 0x2026: out += "..."
            case 0x00A0, 0x202F, 0x2009, 0x2007, 0x200B: out += " "
            case 0x2022, 0x00B7, 0x25CF, 0x25E6: out += "*"
            case 0x2192, 0x27F6: out += "->"
            case 0x2190: out += "<-"
            case 0x21D2: out += "=>"
            case 0x2264: out += "<="
            case 0x2265: out += ">="
            case 0x2260: out += "!="
            case 0x00D7: out += "x"
            case 0x2713, 0x2714, 0x2705: out += "[x]"
            case 0x2717, 0x274C: out += "[ ]"
            case 0x00B0: out += "deg"
            case 0x20AC: out += "EUR"
            case 0x00A3: out += "GBP"
            case 0x00C0...0x017F:
                let d = String(u).decomposedStringWithCanonicalMapping.unicodeScalars.first!
                out += d.isASCII ? String(d) : "?"
            default:
                if u.properties.isWhitespace { out += " " }
                else if u.properties.isEmojiPresentation || (0x1F000...0x1FAFF).contains(u.value) || (0xFE00...0xFE0F).contains(u.value) || u.value == 0x200D { }
                else { out += "?" }
            }
        }
        return out
    }
    /// Cardputer escapes: "\\n" = newline, "\\\\" = backslash.
    static func unescape(_ s: String) -> String {
        var out = "", esc = false
        for c in s {
            if esc { out.append(c == "n" ? "\n" : c); esc = false }
            else if c == "\\" { esc = true }
            else { out.append(c) }
        }
        return out
    }
    static func clip(_ s: String, _ n: Int) -> String { s.count > n ? String(s.prefix(n - 3)) + "..." : s }
    /// Keeps the end (for paths: the folder name matters most).
    static func tailClip(_ s: String, _ n: Int) -> String { s.count > n ? "..." + String(s.suffix(n - 3)) : s }
    static func oneLine(_ s: String) -> String {
        s.split(whereSeparator: \.isNewline).first.map { String($0).trimmingCharacters(in: .whitespaces) } ?? ""
    }
    static func abbrev(_ path: String) -> String { path.hasPrefix(home) ? "~" + path.dropFirst(home.count) : path }
    static func expand(_ path: String) -> String {
        if path == "~" { return home }
        if path.hasPrefix("~/") { return home + path.dropFirst(1) }
        return path
    }
    private func shortPath(_ p: String, cwd: String) -> String {
        if p.hasPrefix(cwd + "/") { return String(p.dropFirst(cwd.count + 1)) }
        return Self.abbrev(p)
    }

    // MARK: - Transcript log

    private func append(_ s: CCSession, _ kind: Character, _ text: String) {
        s.log.append(1); s.log.append(kind.asciiValue!)
        s.log.append(contentsOf: Array(Self.fold(text).utf8))
        s.lastKind = kind.asciiValue!
        s.inText = kind == "A"
        trim(s)
    }
    private func appendText(_ s: CCSession, _ text: String) {
        if !s.inText || s.lastKind != UInt8(ascii: "A") { s.log.append(1); s.log.append(UInt8(ascii: "A")); s.lastKind = UInt8(ascii: "A"); s.inText = true }
        s.log.append(contentsOf: Array(Self.fold(text).utf8))
        trim(s)
    }
    private func trim(_ s: CCSession) {
        let maxLen = 400_000
        guard s.log.count > maxLen else { return }
        var cut = s.log.count - maxLen / 2
        while cut < s.log.count, s.log[cut] != 1 { cut += 1 }
        s.log.removeFirst(cut); s.logBase += cut
    }

    // MARK: - Disk sessions (~/.claude/projects)

    private func scanDisk(force: Bool = false) {
        guard force || Date().timeIntervalSince(lastScan) > 4 else { return }
        lastScan = Date()
        let fm = FileManager.default
        var files: [(String, Date)] = []
        if let dirs = try? fm.contentsOfDirectory(atPath: Self.projectsDir.path) {
            for d in dirs {
                let dp = Self.projectsDir.appendingPathComponent(d).path
                guard let fs = try? fm.contentsOfDirectory(atPath: dp) else { continue }
                for f in fs where f.hasSuffix(".jsonl") {
                    let p = dp + "/" + f
                    if let m = (try? fm.attributesOfItem(atPath: p))?[.modificationDate] as? Date { files.append((p, m)) }
                }
            }
        }
        files.sort { $0.1 > $1.1 }
        var list: [CCDiskInfo] = []
        for (p, m) in files.prefix(150) {
            if let c = diskCache[p], c.0 == m { if let i = c.1 { list.append(i) }; continue }
            let info = Self.parseHead(path: p, mtime: m)
            diskCache[p] = (m, info)
            if let info { list.append(info) }
        }
        diskList = list
    }

    /// cwd + first real prompt from the start of a transcript file.
    static func parseHead(path: String, mtime: Date) -> CCDiskInfo? {
        guard let fh = FileHandle(forReadingAtPath: path) else { return nil }
        defer { try? fh.close() }
        let data = fh.readData(ofLength: 256 * 1024)
        var cwd = "", title = ""
        for line in data.split(separator: 10) {
            guard let j = try? JSONSerialization.jsonObject(with: Data(line)) as? [String: Any] else { continue }
            if cwd.isEmpty, let c = j["cwd"] as? String { cwd = c }
            if title.isEmpty, j["type"] as? String == "user", j["isMeta"] as? Bool != true, j["isSidechain"] as? Bool != true,
               let msg = j["message"] as? [String: Any], let t = userText(msg["content"]),
               !t.hasPrefix("This session is being continued") { title = oneLine(t) }
            if !cwd.isEmpty && !title.isEmpty { break }
        }
        guard !cwd.isEmpty, !title.isEmpty else { return nil }
        let id = (path as NSString).lastPathComponent.replacingOccurrences(of: ".jsonl", with: "")
        return CCDiskInfo(id: id, path: path, cwd: cwd, title: title, mtime: mtime)
    }

    /// Text the user typed (not tool results, not injected <command>/<system> blocks).
    static func userText(_ content: Any?) -> String? {
        var t = ""
        if let s = content as? String { t = s }
        else if let arr = content as? [[String: Any]] {
            for b in arr where b["type"] as? String == "text" { t += (b["text"] as? String ?? "") }
        }
        t = t.trimmingCharacters(in: .whitespacesAndNewlines)
        if t.isEmpty || t.hasPrefix("<") || t.hasPrefix("Caveat:") || t.hasPrefix("[Request interrupted") { return nil }
        return t
    }

    private func diskInfo(_ id: String) -> CCDiskInfo? {
        if let d = diskList.first(where: { $0.id == id }) { return d }
        scanDisk(force: true)
        return diskList.first { $0.id == id }
    }

    /// Rebuilds a readable transcript from a session file (last ~60 KB of it).
    private func loadHistory(_ s: CCSession, path: String) {
        guard let data = FileManager.default.contents(atPath: path) else { return }
        let tmp = CCSession(key: "", cliID: "", kind: s.kind, cwd: s.cwd, title: "", model: "", permMode: "", effort: "", resume: false)
        var toolNames: [String: String] = [:]
        for line in data.split(separator: 10) {
            guard let j = try? JSONSerialization.jsonObject(with: Data(line)) as? [String: Any],
                  j["isSidechain"] as? Bool != true, let msg = j["message"] as? [String: Any] else { continue }
            switch j["type"] as? String {
            case "user":
                if j["isMeta"] as? Bool == true { continue }
                if let t = Self.userText(msg["content"]) { append(tmp, "U", t) }
                if let arr = msg["content"] as? [[String: Any]] {
                    for b in arr where b["type"] as? String == "tool_result" && b["is_error"] as? Bool == true {
                        append(tmp, "R", "! " + Self.clip(Self.oneLine(Self.resultText(b["content"])), 110))
                    }
                }
            case "assistant":
                for b in (msg["content"] as? [[String: Any]]) ?? [] {
                    switch b["type"] as? String {
                    case "text": if let t = b["text"] as? String, !t.isEmpty { append(tmp, "A", t) }
                    case "tool_use":
                        let name = b["name"] as? String ?? "?"
                        toolNames[b["id"] as? String ?? ""] = name
                        append(tmp, "T", toolSummary(name, b["input"] as? [String: Any] ?? [:], cwd: s.cwd))
                    default: break
                    }
                }
            default: break
            }
        }
        var bytes = tmp.log
        if bytes.count > 60_000 {
            var cut = bytes.count - 60_000
            while cut < bytes.count, bytes[cut] != 1 { cut += 1 }
            bytes.removeFirst(cut)
            s.log = Array("\u{1}I(earlier messages not shown)".utf8)
        }
        s.log.append(contentsOf: bytes)
        s.lastKind = bytes.isEmpty ? 0 : tmp.lastKind
        s.inText = false
    }

    // MARK: - Summaries

    func toolSummary(_ name: String, _ input: [String: Any], cwd: String) -> String {
        func str(_ k: String) -> String { (input[k] as? String) ?? "" }
        let n = name.hasPrefix("mcp__") ? String(name.split(separator: "_").last ?? Substring(name)) : name
        var d: String
        switch name {
        case "Bash": d = Self.oneLine(str("command"))
        case "Read", "Write", "Edit", "MultiEdit", "NotebookEdit":
            d = shortPath(str("file_path").isEmpty ? str("notebook_path") : str("file_path"), cwd: cwd)
            if name == "Edit" || name == "MultiEdit" {
                let o = str("old_string").split(separator: "\n").count, nw = str("new_string").split(separator: "\n").count
                if o + nw > 0 { d += " (-\(o) +\(nw))" }
            }
            if name == "Write" { d += " (\(str("content").split(separator: "\n").count) lines)" }
        case "Glob", "Grep": d = str("pattern") + (str("path").isEmpty ? "" : " in " + shortPath(str("path"), cwd: cwd))
        case "WebFetch": d = str("url")
        case "WebSearch": d = str("query")
        case "Task", "Agent": d = str("description")
        case "TodoWrite": d = "\((input["todos"] as? [Any])?.count ?? 0) items"
        case "Skill": d = str("skill")
        case "AskUserQuestion": d = ((input["questions"] as? [[String: Any]])?.first?["question"] as? String) ?? ""
        case "ExitPlanMode": d = "plan ready"
        default: d = input.values.compactMap { $0 as? String }.first.map(Self.oneLine) ?? ""
        }
        return Self.clip(n + (d.isEmpty ? "" : ": " + d), 150)
    }

    static func resultText(_ c: Any?) -> String {
        if let s = c as? String { return s }
        if let arr = c as? [[String: Any]] { return arr.compactMap { $0["text"] as? String }.joined(separator: "\n") }
        return ""
    }

    private func permDetail(_ tool: String, _ input: [String: Any], req: [String: Any], cwd: String) -> String {
        func str(_ k: String) -> String { (input[k] as? String) ?? "" }
        var out = ""
        if let t = req["title"] as? String, !t.isEmpty { out = t + "\n" }
        else if let t = req["display_name"] as? String, !t.isEmpty { out = t + "\n" }
        switch tool {
        case "Bash":
            out += "Run: " + str("command")
            if !str("description").isEmpty { out += "\n(" + str("description") + ")" }
        case "Edit", "MultiEdit":
            out += "Edit " + shortPath(str("file_path"), cwd: cwd) + "\n"
            if tool == "MultiEdit", let edits = input["edits"] as? [[String: Any]] {
                for e in edits.prefix(3) {
                    out += "- " + Self.clip((e["old_string"] as? String) ?? "", 160) + "\n+ " + Self.clip((e["new_string"] as? String) ?? "", 160) + "\n"
                }
            } else {
                out += "- " + Self.clip(str("old_string"), 380) + "\n+ " + Self.clip(str("new_string"), 380)
            }
        case "Write":
            out += "Write " + shortPath(str("file_path"), cwd: cwd) + " (\(str("content").split(separator: "\n").count) lines)\n" + Self.clip(str("content"), 600)
        case "NotebookEdit": out += "Edit notebook " + shortPath(str("notebook_path"), cwd: cwd) + "\n" + Self.clip(str("new_source"), 500)
        case "WebFetch": out += "Fetch " + str("url") + (str("prompt").isEmpty ? "" : "\n" + Self.clip(str("prompt"), 300))
        case "WebSearch": out += "Search the web: " + str("query")
        case "ExitPlanMode": out += "Approve this plan?\n" + Self.clip(str("plan"), 900)
        default:
            out += toolSummary(tool, input, cwd: cwd)
            if let d = try? JSONSerialization.data(withJSONObject: input, options: [.sortedKeys]), let js = String(data: d, encoding: .utf8) {
                out += "\n" + Self.clip(js, 500)
            }
        }
        if let r = req["decision_reason"] as? String, !r.isEmpty { out += "\n[" + Self.clip(r, 120) + "]" }
        return Self.clip(Self.fold(out), 1000)
    }

    // MARK: - Process

    private func spawn(_ s: CCSession) -> String? {
        guard let path = claudePath else { return "Claude Code not found on the Mac. Install it: claude.com/code" }
        var args = ["-p", "--input-format", "stream-json", "--output-format", "stream-json", "--verbose",
                    "--include-partial-messages", "--permission-prompt-tool", "stdio"]
        if s.model != "default" { args += ["--model", s.model] }
        if s.permMode != "default" { args += ["--permission-mode", s.permMode] }
        if s.effort != "default" { args += ["--effort", s.effort] }
        if settings.allowBypass { args += ["--allow-dangerously-skip-permissions"] }
        if s.resumeOnSpawn {
            args += ["--resume", s.cliID]
            if s.forkOnSpawn { args += ["--fork-session"] }
        } else {
            args += ["--session-id", s.cliID]
        }
        if s.kind == "chat" {
            args += ["--tools", "WebSearch,WebFetch", "--allowedTools", "WebSearch", "WebFetch",
                     "--strict-mcp-config", "--system-prompt", Self.chatPrompt]
        } else {
            args += ["--append-system-prompt", Self.codeAppend]
        }
        let p = Process()
        p.executableURL = URL(fileURLWithPath: path)
        p.arguments = args
        p.currentDirectoryURL = URL(fileURLWithPath: s.cwd)
        p.environment = env
        let inP = Pipe(), outP = Pipe(), errP = Pipe()
        p.standardInput = inP; p.standardOutput = outP; p.standardError = errP
        outP.fileHandleForReading.readabilityHandler = { [weak self, weak s] h in
            let d = h.availableData
            guard let self, let s else { return }
            if d.isEmpty { h.readabilityHandler = nil; return }
            self.queue.async { self.ingest(s, d) }
        }
        errP.fileHandleForReading.readabilityHandler = { [weak self, weak s] h in
            let d = h.availableData
            guard let self, let s else { return }
            if d.isEmpty { h.readabilityHandler = nil; return }
            let t = String(decoding: d, as: UTF8.self)
            self.queue.async { s.stderrTail = String((s.stderrTail + t).suffix(1500)) }
        }
        p.terminationHandler = { [weak self, weak s] proc in
            let code = proc.terminationStatus
            self?.queue.async {
                guard let self, let s, s.process === proc else { return }
                self.processEnded(s, code: code)
            }
        }
        do { try p.run() } catch { return "Could not start Claude Code: \(error.localizedDescription)" }
        s.process = p
        s.stdin = inP.fileHandleForWriting
        s.state = "start"
        s.userEnded = false
        s.costBase += s.cost; s.cost = 0
        s.turnsThisProcess = 0
        s.resumeOnSpawn = true   // later restarts resume this conversation
        s.forkOnSpawn = false
        write(s, ["type": "control_request", "request_id": "init-\(UUID().uuidString.prefix(8))", "request": ["subtype": "initialize"]])
        log("started \(s.kind) session \(s.key.prefix(8)) in \(Self.abbrev(s.cwd))")
        return nil
    }

    private func write(_ s: CCSession, _ obj: [String: Any]) {
        guard let h = s.stdin, let d = try? JSONSerialization.data(withJSONObject: obj) else { return }
        var line = d; line.append(10)
        do { try h.write(contentsOf: line) } catch { log("write failed: \(error.localizedDescription)") }
    }

    private func control(_ s: CCSession, _ req: [String: Any]) {
        write(s, ["type": "control_request", "request_id": "cp-\(UUID().uuidString.prefix(8))", "request": req])
    }

    private func processEnded(_ s: CCSession, code: Int32) {
        s.process = nil; s.stdin = nil
        for p in s.perms { _ = p }
        s.perms.removeAll()
        if s.state != "idle" && !s.userEnded && code != 0 {
            let err = Self.oneLine(s.stderrTail.split(separator: "\n").last.map(String.init) ?? "")
            append(s, "E", "Claude Code stopped (exit \(code))" + (err.isEmpty ? "" : ": " + Self.clip(err, 160)))
        }
        s.state = "idle"
        s.inText = false
        onChange?()
    }

    func endProcess(_ s: CCSession) {
        guard let p = s.process else { return }
        s.userEnded = true
        try? s.stdin?.close()
        p.terminate()
    }

    // MARK: - stream-json events

    private func ingest(_ s: CCSession, _ d: Data) {
        s.outBuf.append(d)
        while let nl = s.outBuf.firstIndex(of: 10) {
            let line = s.outBuf[s.outBuf.startIndex..<nl]
            s.outBuf = Data(s.outBuf[s.outBuf.index(after: nl)...])
            guard !line.isEmpty, let j = try? JSONSerialization.jsonObject(with: Data(line)) as? [String: Any] else { continue }
            handleEvent(s, j)
        }
        onChange?()
    }

    func handleEvent(_ s: CCSession, _ j: [String: Any]) {
        s.lastActivity = Date()
        let type = j["type"] as? String ?? ""
        let sub = j["parent_tool_use_id"] is String   // subagent traffic: keep the main transcript clean
        switch type {
        case "system":
            switch j["subtype"] as? String {
            case "init":
                if let sid = j["session_id"] as? String, sid != s.cliID { s.cliID = sid }
                if let m = j["model"] as? String, s.model == "default" { _ = m }
                if let pm = j["permissionMode"] as? String { s.permMode = pm }
            case "status":
                if j["status"] as? String == "compacting" { append(s, "I", "Compacting conversation...") }
            case "compact_boundary": append(s, "I", "Context compacted.")
            default: break
            }
        case "stream_event":
            guard !sub, let e = j["event"] as? [String: Any] else { return }
            switch e["type"] as? String {
            case "message_start":
                s.curMsgID = (e["message"] as? [String: Any])?["id"] as? String
                if s.state != "wait" { s.state = "run" }
                if let u = (e["message"] as? [String: Any])?["usage"] as? [String: Any] {
                    s.ctxTokens = (u["input_tokens"] as? Int ?? 0) + (u["cache_read_input_tokens"] as? Int ?? 0) + (u["cache_creation_input_tokens"] as? Int ?? 0)
                }
            case "content_block_start":
                s.inText = false
            case "content_block_delta":
                if let d = e["delta"] as? [String: Any], d["type"] as? String == "text_delta", let t = d["text"] as? String {
                    if let id = s.curMsgID { s.streamedMsgIDs.insert(id) }
                    appendText(s, t)
                }
            default: break
            }
        case "assistant":
            guard let msg = j["message"] as? [String: Any] else { return }
            let id = msg["id"] as? String ?? ""
            let streamed = s.streamedMsgIDs.contains(id)
            for b in (msg["content"] as? [[String: Any]]) ?? [] {
                switch b["type"] as? String {
                case "text":
                    if !streamed && !sub, let t = b["text"] as? String, !t.isEmpty {
                        append(s, "A", t)
                        if t.contains("Failed to authenticate") || t.contains("Not logged in") || t.contains("/login") { s.needLogin = true }
                    }
                case "tool_use":
                    let name = b["name"] as? String ?? "?"
                    append(s, "T", (sub ? "  " : "") + toolSummary(name, b["input"] as? [String: Any] ?? [:], cwd: s.cwd))
                default: break
                }
            }
            s.inText = false
        case "user":
            guard !sub, let msg = j["message"] as? [String: Any], let arr = msg["content"] as? [[String: Any]] else { return }
            for b in arr where b["type"] as? String == "tool_result" {
                let text = Self.resultText(b["content"]).trimmingCharacters(in: .whitespacesAndNewlines)
                if b["is_error"] as? Bool == true {
                    append(s, "R", "! " + Self.clip(Self.oneLine(text), 140))
                } else if !text.isEmpty {
                    let lines = text.split(whereSeparator: \.isNewline).prefix(3).map { Self.clip(String($0), 120) }
                    var out = lines.joined(separator: "\n")
                    let total = text.split(whereSeparator: \.isNewline).count
                    if total > 3 { out += "\n... (\(total) lines)" }
                    append(s, "R", out)
                }
            }
        case "result":
            s.turnsThisProcess += 1
            if let c = j["total_cost_usd"] as? Double { s.cost = c }
            let isErr = j["is_error"] as? Bool == true
            if isErr {
                var msg = j["result"] as? String ?? ""
                if msg.isEmpty, let errs = j["errors"] as? [String] { msg = errs.joined(separator: "; ") }
                if msg.isEmpty { msg = (j["subtype"] as? String ?? "error").replacingOccurrences(of: "_", with: " ") }
                if msg.contains("authenticate") || msg.contains("login") { s.needLogin = true }
                if !(j["subtype"] as? String == "success" && msg.isEmpty) { append(s, "E", Self.clip(msg, 300)) }
            }
            if s.needLogin {
                append(s, "E", "Claude Code isn't signed in on the Mac. Open Cardputer Remote on the Mac and click 'Sign in to Claude Code', or run: claude auth login")
                s.needLogin = false
                loginState.checked = .distantPast
            }
            s.perms.removeAll()
            s.state = "idle"
            s.inText = false
        case "control_request":
            let rid = j["request_id"] as? String ?? ""
            guard let req = j["request"] as? [String: Any] else { return }
            if req["subtype"] as? String == "can_use_tool" {
                let tool = req["tool_name"] as? String ?? "?"
                let input = req["input"] as? [String: Any] ?? [:]
                var detail: String
                if tool == "AskUserQuestion" { detail = questionDetail(input) }
                else { detail = permDetail(tool, input, req: req, cwd: s.cwd) }
                s.perms.append(CCPerm(reqID: rid, tool: tool, input: input, toolUseID: req["tool_use_id"] as? String,
                                      suggestions: req["permission_suggestions"], detail: detail))
                s.state = "wait"
            } else {
                // Hooks / SDK MCP / dialogs aren't used by this host.
                write(s, ["type": "control_response", "response": ["subtype": "error", "request_id": rid, "error": "not supported by Cardputer Remote"]])
            }
        case "control_cancel_request":
            let rid = j["request_id"] as? String ?? ""
            s.perms.removeAll { $0.reqID == rid }
            if s.perms.isEmpty && s.state == "wait" { s.state = "run" }
        case "control_response":
            if let r = j["response"] as? [String: Any], r["subtype"] as? String == "error", let e = r["error"] as? String,
               !(r["request_id"] as? String ?? "").hasPrefix("init") {
                append(s, "E", Self.clip(e, 200))
            }
        default: break
        }
    }

    private func questionDetail(_ input: [String: Any]) -> String {
        var out = ""
        for q in (input["questions"] as? [[String: Any]]) ?? [] {
            out += "Q:" + Self.fold(Self.oneLine(q["question"] as? String ?? "")) + "\n"
            if q["multiSelect"] as? Bool == true { out += "M:1\n" }
            for o in (q["options"] as? [[String: Any]]) ?? [] {
                let l = Self.fold(Self.oneLine(o["label"] as? String ?? "")), d = Self.fold(Self.oneLine(o["description"] as? String ?? ""))
                out += "O:" + Self.clip(l + (d.isEmpty ? "" : " - " + d), 110) + "\n"
            }
        }
        return String(out.prefix(1100))
    }

    // MARK: - Session operations

    private func newSession(kind: String, cwd: String, model: String, mode: String, effort: String) -> CCSession {
        let id = UUID().uuidString.lowercased()
        let s = CCSession(key: id, cliID: id, kind: kind, cwd: cwd, title: kind == "chat" ? "New chat" : "New session",
                          model: model, permMode: mode, effort: effort, resume: false)
        sessions[id] = s
        append(s, "I", kind == "chat" ? "New chat. Type a message below." : "New session in \(Self.abbrev(cwd))")
        return s
    }

    private func session(_ key: String) -> CCSession? {
        if let s = sessions[key] { return s }
        guard let d = diskInfo(key) else { return nil }
        let kind = d.cwd == Self.chatDir ? "chat" : "code"
        let s = CCSession(key: d.id, cliID: d.id, kind: kind, cwd: d.cwd, title: names[d.id] ?? d.title,
                          model: "default", permMode: "default", effort: "default", resume: true)
        loadHistory(s, path: d.path)
        sessions[d.id] = s
        return s
    }

    private func send(_ s: CCSession, _ text: String) -> String? {
        if !s.running {
            if !FileManager.default.fileExists(atPath: s.cwd) { return "Folder no longer exists: \(Self.abbrev(s.cwd))" }
            if let e = spawn(s) { return e }
        }
        if s.title == "New chat" || s.title == "New session" { s.title = Self.clip(Self.oneLine(text), 60) }
        append(s, "U", text)
        if s.state != "wait" { s.state = "run" }
        write(s, ["type": "user", "message": ["role": "user", "content": text], "parent_tool_use_id": NSNull(), "session_id": s.cliID])
        s.lastActivity = Date()
        return nil
    }

    private func answer(_ s: CCSession, _ rid: String, _ verb: String, _ extra: String) -> String? {
        guard let idx = s.perms.firstIndex(where: { $0.reqID == rid }) else { return "already answered" }
        let p = s.perms.remove(at: idx)
        var resp: [String: Any]
        switch verb {
        case "allow", "always":
            resp = ["behavior": "allow", "updatedInput": p.input]
            if verb == "always", let sug = p.suggestions as? [Any], !sug.isEmpty { resp["updatedPermissions"] = sug }
            append(s, "I", (verb == "always" ? "Always allowed: " : "Allowed: ") + toolSummary(p.tool, p.input, cwd: s.cwd))
        case "answer":
            var input = p.input
            var answers: [String: String] = [:]
            let qs = (p.input["questions"] as? [[String: Any]]) ?? []
            if extra.hasPrefix("t:") {
                if let q = qs.first?["question"] as? String { answers[q] = String(extra.dropFirst(2)) }
            } else {
                let parts = extra.split(separator: ";", omittingEmptySubsequences: false)
                for (qi, q) in qs.enumerated() where qi < parts.count {
                    let opts = (q["options"] as? [[String: Any]]) ?? []
                    let labels = parts[qi].split(separator: ",").compactMap { Int($0) }.filter { $0 >= 0 && $0 < opts.count }
                        .map { opts[$0]["label"] as? String ?? "" }
                    if let qt = q["question"] as? String, !labels.isEmpty { answers[qt] = labels.joined(separator: ", ") }
                }
            }
            input["answers"] = answers
            resp = ["behavior": "allow", "updatedInput": input]
            append(s, "I", "Answered: " + Self.clip(answers.values.joined(separator: "; "), 120))
        default:
            resp = ["behavior": "deny", "message": "The user denied this from the Cardputer."]
            append(s, "I", "Denied: " + toolSummary(p.tool, p.input, cwd: s.cwd))
        }
        if let t = p.toolUseID { resp["toolUseID"] = t }
        write(s, ["type": "control_response", "response": ["subtype": "success", "request_id": rid, "response": resp]])
        if s.perms.isEmpty && s.state == "wait" { s.state = "run" }
        return nil
    }

    /// Ends idle Claude processes after a while to save memory (they resume transparently).
    func housekeeping() {
        for s in sessions.values where s.running && s.state == "idle" && Date().timeIntervalSince(s.lastActivity) > 30 * 60 {
            endProcess(s)
        }
    }

    // MARK: - Listing

    private func stateOf(_ s: CCSession) -> String { s.running ? s.state : "idle" }

    struct Row { var key: String; var state: String; var age: Int; var title: String; var folder: String; var time: Date }

    func rows(kind: String) -> [Row] {
        scanDisk()
        var out: [String: Row] = [:]
        for d in diskList {
            let k = d.cwd == Self.chatDir ? "chat" : "code"
            guard k == kind, !hidden.contains(d.id) else { continue }
            let busyElsewhere = Date().timeIntervalSince(d.mtime) < 90 && sessions[d.id] == nil
            out[d.id] = Row(key: d.id, state: busyElsewhere ? "ext" : "idle", age: Int(Date().timeIntervalSince(d.mtime)),
                            title: names[d.id] ?? d.title, folder: Self.abbrev(d.cwd), time: d.mtime)
        }
        for s in sessions.values where s.kind == kind && !hidden.contains(s.key) {
            let t = max(s.lastActivity, out[s.key]?.time ?? .distantPast)
            if !s.running && s.log.isEmpty { continue }
            if !s.running && out[s.key] == nil && s.turnsThisProcess == 0 && s.costBase == 0 && !s.resumeOnSpawn { continue }
            out[s.key] = Row(key: s.key, state: stateOf(s), age: Int(Date().timeIntervalSince(t)),
                             title: names[s.key] ?? s.title, folder: Self.abbrev(s.cwd), time: t)
        }
        return out.values.sorted { a, b in
            let ra = a.state == "wait" ? 0 : 1, rb = b.state == "wait" ? 0 : 1
            return ra != rb ? ra < rb : a.time > b.time
        }
    }

    func folders() -> [String] {
        scanDisk()
        var seen = Set<String>(), out: [String] = []
        for f in settings.pinnedFolders + diskList.map(\.cwd) where f != Self.chatDir && !seen.contains(f) {
            guard FileManager.default.fileExists(atPath: f) else { continue }
            seen.insert(f); out.append(f)
        }
        return out
    }

    // MARK: - Command dispatch (from the Cardputer)

    /// Returns the reply payload: first line "ok ..." or "err <message>".
    func handle(_ verb: String, _ args: String) -> String {
        let a = args.split(separator: " ", omittingEmptySubsequences: true).map(String.init)
        func arg(_ i: Int) -> String { i < a.count ? a[i] : "" }
        func rest(from i: Int) -> String {
            var parts = args.split(separator: " ", maxSplits: i, omittingEmptySubsequences: true)
            return parts.count > i ? String(parts.removeLast()) : ""
        }
        switch verb {
        case "INFO":
            refreshLoginState()
            let n = sessions.values.filter(\.running).count
            return "ok cli=\(claudePath != nil ? 1 : 0) ver=\(cliVersion.isEmpty ? "?" : cliVersion) login=\(loggedIn) bypass=\(settings.allowBypass ? 1 : 0) live=\(n)"

        case "LIST":
            let rs = rows(kind: arg(0) == "chat" ? "chat" : "code")
            let off = max(0, Int(arg(1)) ?? 0)
            var out = "ok total=\(rs.count) off=\(off)"
            var size = out.utf8.count
            for r in rs.dropFirst(off).prefix(8) {
                let line = "\n\(r.key)\t\(r.state)\t\(r.age)\t\(Self.clip(Self.fold(r.title), 60))\t\(Self.tailClip(Self.fold(r.folder), 40))"
                if size + line.utf8.count > 1150 { break }
                out += line; size += line.utf8.count
            }
            return out

        case "FOLD":
            let fs = folders()
            let off = max(0, Int(arg(0)) ?? 0)
            var out = "ok total=\(fs.count) off=\(off)"
            for f in fs.dropFirst(off).prefix(8) { out += "\n" + Self.clip(Self.fold(Self.abbrev(f)), 120) }
            return out

        case "DIR":
            let off = max(0, Int(arg(0)) ?? 0)
            var path = Self.expand(rest(from: 1).isEmpty ? "~" : rest(from: 1))
            path = (path as NSString).standardizingPath
            var isDir: ObjCBool = false
            guard FileManager.default.fileExists(atPath: path, isDirectory: &isDir), isDir.boolValue else { return "err Not a folder" }
            let subs = ((try? FileManager.default.contentsOfDirectory(atPath: path)) ?? []).filter { n in
                guard !n.hasPrefix(".") else { return false }
                var d: ObjCBool = false
                return FileManager.default.fileExists(atPath: path + "/" + n, isDirectory: &d) && d.boolValue
            }.sorted { $0.localizedStandardCompare($1) == .orderedAscending }
            var out = "ok total=\(subs.count) off=\(off) path=\(Self.fold(Self.abbrev(path)))"
            var size = out.utf8.count
            for n in subs.dropFirst(off).prefix(10) {
                let line = "\n" + Self.clip(Self.fold(n), 60)
                if size + line.utf8.count > 1150 { break }
                out += line; size += line.utf8.count
            }
            return out

        case "NEW":
            // NEW <chat|code> <model> <mode> <effort> [path]
            let kind = arg(0) == "chat" ? "chat" : "code"
            let model = Self.models.contains(arg(1)) ? arg(1) : settings.defaultModel
            var mode = Self.modes.contains(arg(2)) ? arg(2) : "default"
            if mode == "bypassPermissions" && !settings.allowBypass { mode = "default" }
            let effort = Self.efforts.contains(arg(3)) ? arg(3) : "default"
            var cwd = Self.chatDir
            if kind == "code" {
                cwd = (Self.expand(rest(from: 4).isEmpty ? "~" : rest(from: 4)) as NSString).standardizingPath
                var d: ObjCBool = false
                guard FileManager.default.fileExists(atPath: cwd, isDirectory: &d), d.boolValue else { return "err Folder not found" }
            }
            guard claudePath != nil else { return "err Claude Code is not installed on the Mac" }
            let s = newSession(kind: kind, cwd: cwd, model: model, mode: mode, effort: effort)
            onChange?()
            return "ok \(s.key)"

        case "OPEN":
            // OPEN <id> <fork 0|1>
            let key = arg(0)
            if let s = sessions[key] { return "ok \(s.key)" }
            guard let d = diskInfo(key) else { return "err Session not found" }
            if arg(1) == "1" {
                let nk = UUID().uuidString.lowercased()
                let s = CCSession(key: nk, cliID: d.id, kind: d.cwd == Self.chatDir ? "chat" : "code", cwd: d.cwd,
                                  title: Self.clip((names[d.id] ?? d.title), 50) + " (copy)", model: "default", permMode: "default", effort: "default", resume: true)
                s.forkOnSpawn = true
                loadHistory(s, path: d.path)
                append(s, "I", "Copy of a session that is open elsewhere. Your next message continues it here.")
                sessions[nk] = s
                return "ok \(nk)"
            }
            if Date().timeIntervalSince(d.mtime) < 90 { return "err busy" }
            guard let s = session(key) else { return "err Session not found" }
            return "ok \(s.key)"

        case "POLL":
            // POLL <id> <offset>
            guard let s = sessions[arg(0)] ?? session(arg(0)) else { return "err Session not found" }
            let off = max(s.logBase, min(s.logEnd, Int(arg(1)) ?? 0))
            let pid = s.perms.first?.reqID ?? "-"
            let cost = Int(((s.costBase + s.cost) * 100).rounded())
            var head = "ok st=\(stateOf(s)) o=\(off) len=\(s.logEnd) p=\(pid) m=\(s.model) pm=\(s.permMode) e=\(s.effort) c=\(cost) ctx=\(s.ctxTokens / 1000) k=\(s.kind)\(s.kind == "code" ? " f=" + Self.tailClip(Self.fold(Self.abbrev(s.cwd)), 60).replacingOccurrences(of: " ", with: "\u{1F}") : "") t=\(Self.clip(Self.fold(names[s.key] ?? s.title), 50).replacingOccurrences(of: "\n", with: " "))"
            head = String(head.prefix(240))
            let room = 1180 - head.utf8.count - 1
            let from = off - s.logBase
            let to = min(s.log.count, from + room)
            var body = Array(s.log[from..<to])
            body.removeAll { $0 == 0 }
            return head + "\n" + String(decoding: body, as: UTF8.self)

        case "PGET":
            guard let s = sessions[arg(0)], let p = s.perms.first else { return "err none" }
            return "ok \(p.reqID) \(p.tool == "AskUserQuestion" ? "Q" : "P") \(Self.fold(p.tool))\n" + p.detail

        case "SEND":
            // SEND <id> <text with \n escaped>
            guard let s = sessions[arg(0)] ?? session(arg(0)) else { return "err Session not found" }
            var text = rest(from: 1)
            text = Self.unescape(text)
            guard !text.trimmingCharacters(in: .whitespaces).isEmpty else { return "err empty" }
            if let e = send(s, text) { append(s, "E", e); return "err " + e }
            onChange?()
            return "ok"

        case "PERM":
            // PERM <id> <reqid> <allow|always|deny|answer> [extra]
            guard let s = sessions[arg(0)] else { return "err Session not found" }
            if let e = answer(s, arg(1), arg(2), rest(from: 3)) { return "err " + e }
            onChange?()
            return "ok"

        case "STOP":
            guard let s = sessions[arg(0)] else { return "err Session not found" }
            if s.running {
                // Deny anything pending, then interrupt the turn.
                for p in s.perms { _ = answer(s, p.reqID, "deny", "") }
                control(s, ["subtype": "interrupt"])
                append(s, "I", "Interrupted.")
            }
            return "ok"

        case "MODEL":
            guard let s = sessions[arg(0)], Self.models.contains(arg(1)) else { return "err bad model" }
            s.model = arg(1)
            if s.running { control(s, ["subtype": "set_model", "model": arg(1) == "default" ? NSNull() : arg(1)]) }
            append(s, "I", "Model: \(arg(1))")
            return "ok"

        case "PMODE":
            guard let s = sessions[arg(0)], Self.modes.contains(arg(1)) else { return "err bad mode" }
            if arg(1) == "bypassPermissions" && !settings.allowBypass { return "err Turn on 'Allow bypass mode' in the Mac app first" }
            s.permMode = arg(1)
            if s.running { control(s, ["subtype": "set_permission_mode", "mode": arg(1)]) }
            append(s, "I", "Permission mode: \(arg(1))")
            return "ok"

        case "EFFORT":
            guard let s = sessions[arg(0)], Self.efforts.contains(arg(1)) else { return "err bad effort" }
            s.effort = arg(1)
            // Effort is a launch flag: restart the (idle) process; the next message resumes with it.
            if s.running && s.state == "idle" { endProcess(s) }
            append(s, "I", "Effort: \(arg(1))" + (s.running ? " (applies after this turn)" : ""))
            return "ok"

        case "END":
            guard let s = sessions[arg(0)] else { return "ok" }
            endProcess(s)
            append(s, "I", "Session ended. Send a message to resume it.")
            return "ok"

        case "NAME":
            let key = arg(0), title = String(rest(from: 1).prefix(60))
            guard !title.isEmpty else { return "err empty" }
            names[key] = title
            sessions[key]?.title = title
            UserDefaults.standard.set(names, forKey: "cc.names")
            return "ok"

        case "HIDE":
            let key = arg(0)
            if let s = sessions[key] { endProcess(s); sessions[key] = nil }
            hidden.insert(key)
            UserDefaults.standard.set(Array(hidden), forKey: "cc.hidden")
            return "ok"

        default:
            return "err unknown command"
        }
    }

    // MARK: - For the Mac UI

    struct LiveRow: Identifiable { var id: String; var title: String; var state: String; var folder: String; var kind: String }
    func liveRows() -> [LiveRow] {
        sessions.values.filter(\.running).sorted { $0.lastActivity > $1.lastActivity }
            .map { LiveRow(id: $0.key, title: names[$0.key] ?? $0.title, state: $0.state, folder: Self.abbrev($0.cwd), kind: $0.kind) }
    }
    func endAll() { for s in sessions.values { endProcess(s) } }
}
