import SwiftUI
import AppKit
import ServiceManagement
import CoreGraphics

/// UI-facing state, refreshed from the engine.
final class AppModel: ObservableObject {
    static let shared = AppModel()
    let engine = Engine()

    struct DeviceRow: Identifiable { var id: String; var name: String; var ip: String; var paired: Bool; var online: Bool }

    @Published var listeningError: String?
    @Published var connectedName: String?
    @Published var connectedIP = ""
    @Published var stats = ""
    @Published var displayName = ""
    @Published var nearby: [DeviceRow] = []
    @Published var paired: [DeviceRow] = []
    @Published var pairStatus: String?
    @Published var pairStatusOK: Bool?
    @Published var waitingCodes: [String] = []
    @Published var preview: NSImage?
    @Published var logLines: [String] = []
    @Published var hasScreen = CGPreflightScreenCaptureAccess()
    @Published var hasAX = InputInjector.hasAccessibility
    @Published var ips = localIPv4Addresses()

    @AppStorage("unicodeTyping") var unicodeTyping = false { didSet { push() } }
    @AppStorage("allowShell") var allowShell = false { didSet { push() } }
    @AppStorage("maxFPS") var maxFPS = 24 { didSet { push() } }
    @AppStorage("maxQuality") var maxQuality = 85 { didSet { push() } }
    @AppStorage("pacing") var pacing = 150 { didSet { push() } }
    @AppStorage("defaultAspect") var defaultAspect = 0 { didSet { push() } }
    @Published var launchAtLogin = SMAppService.mainApp.status == .enabled

    // Claude Code
    @AppStorage("ccAllowBypass") var ccAllowBypass = false { didSet { push() } }
    @AppStorage("ccPinned") var ccPinned = "" { didSet { push() } }
    @AppStorage("ccClaudePath") var ccClaudePath = "" { didSet { push() } }
    @Published var ccFound = false
    @Published var ccVersion = ""
    @Published var ccLogin = -1
    @Published var ccLive: [ClaudeBridge.LiveRow] = []
    var pinnedList: [String] { ccPinned.split(separator: "\n").map(String.init).filter { !$0.isEmpty } }

    private var refreshScheduled = false

    init() {
        engine.onChange = { [weak self] in self?.scheduleRefresh() }
        engine.onLog = { [weak self] line in
            DispatchQueue.main.async {
                guard let self else { return }
                self.logLines.append(line)
                if self.logLines.count > 200 { self.logLines.removeFirst(self.logLines.count - 200) }
            }
        }
        push()
        engine.start()
        Timer.scheduledTimer(withTimeInterval: 0.5, repeats: true) { [weak self] _ in self?.scheduleRefresh() }
        Timer.scheduledTimer(withTimeInterval: 2, repeats: true) { [weak self] _ in
            guard let self else { return }
            self.hasScreen = CGPreflightScreenCaptureAccess()
            self.hasAX = InputInjector.hasAccessibility
            self.ips = localIPv4Addresses()
        }
    }

    func push() {
        var s = EngineSettings()
        s.unicodeTyping = unicodeTyping
        s.allowShell = allowShell
        s.maxFPS = max(5, min(30, maxFPS))
        s.maxQuality = max(30, min(95, maxQuality))
        s.pacingMicros = UInt32(max(0, min(2000, pacing)))
        s.defaultAspect = AspectMode(rawValue: defaultAspect) ?? .fit
        engine.updateSettings(s)
        var c = CCSettings()
        c.allowBypass = ccAllowBypass
        c.pinnedFolders = pinnedList
        c.claudePath = ccClaudePath
        let e = engine
        e.queue.async { e.claude.settings = c }
    }

    func addPinnedFolder() {
        let p = NSOpenPanel()
        p.canChooseDirectories = true; p.canChooseFiles = false; p.allowsMultipleSelection = false
        p.prompt = "Pin folder"
        NSApp.activate(ignoringOtherApps: true)
        if p.runModal() == .OK, let u = p.url, !pinnedList.contains(u.path) { ccPinned = (pinnedList + [u.path]).joined(separator: "\n") }
    }
    func removePinned(_ path: String) { ccPinned = pinnedList.filter { $0 != path }.joined(separator: "\n") }

    /// Opens Terminal running `claude auth login` (a normal user sign-in; no admin rights needed).
    func signInClaude() {
        let e = engine
        e.queue.async {
            guard let path = e.claude.claudePath else { return }
            let dir = FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask)[0].appendingPathComponent("Cardputer Remote")
            try? FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
            let f = dir.appendingPathComponent("Sign in to Claude Code.command")
            let script = "#!/bin/zsh -l\nclear\necho 'Signing in to Claude Code for Cardputer Remote...'\n'\(path)' auth login\necho\necho 'Done. You can close this window.'\n"
            try? script.write(to: f, atomically: true, encoding: .utf8)
            chmod(f.path, 0o755)
            DispatchQueue.main.async { NSWorkspace.shared.open(f) }
            DispatchQueue.main.asyncAfter(deadline: .now() + 20) { e.queue.async { e.claude.refreshLoginState(force: true) } }
        }
    }
    func recheckClaude() { let e = engine; e.queue.async { e.claude.refreshLoginState(force: true) } }
    func endClaudeSession(_ id: String) { let e = engine; e.queue.async { if let s = e.claude.sessions[id] { e.claude.endProcess(s) } } }

    private func scheduleRefresh() {
        DispatchQueue.main.async { [weak self] in
            guard let self, !self.refreshScheduled else { return }
            self.refreshScheduled = true
            self.engine.queue.async {
                let e = self.engine
                let sess = e.session
                let name = sess?.name
                let ip = sess?.peer.ipString ?? ""
                let stats = sess.map { s in
                    "\(Int(s.fps.rounded())) fps · Q\(s.quality) · \(Int(s.kbps)) kbps · \(Int(s.rttMs)) ms · zoom \(String(format: "%g", s.zoom))x · \(s.remoteMode ? "REMOTE" : "VIEW")"
                } ?? ""
                let disp = sess != nil ? (e.capturer.display?.name ?? "") : ""
                let pairedIDs = Set(e.store.devices.map { $0.id })
                let nearby = e.nearby.values.filter { !pairedIDs.contains($0.id) }.sorted { $0.name < $1.name }
                    .map { DeviceRow(id: $0.id, name: $0.name, ip: $0.peer.ipString, paired: false, online: true) }
                let paired = e.store.devices.map { d in
                    DeviceRow(id: d.id, name: d.name, ip: e.nearby[d.id]?.peer.ipString ?? d.lastIP, paired: true, online: e.nearby[d.id] != nil || sess?.deviceID == d.id)
                }
                let pairStatus = e.pairStatus
                let waitingCodes = e.nearby.values.filter { $0.pairNonce != nil }.map { $0.name }.sorted()
                let img = e.lastPreview
                let err = e.startError
                let ccFound = e.claude.claudePath != nil, ccVer = e.claude.cliVersion, ccLogin = e.claude.loggedIn
                let ccLive = e.claude.liveRows()
                DispatchQueue.main.async {
                    self.refreshScheduled = false
                    self.connectedName = name
                    self.connectedIP = ip
                    self.stats = stats
                    self.displayName = disp
                    self.nearby = nearby
                    self.paired = paired
                    self.pairStatus = pairStatus?.text
                    self.pairStatusOK = pairStatus?.ok
                    self.waitingCodes = waitingCodes
                    self.listeningError = err
                    self.ccFound = ccFound; self.ccVersion = ccVer; self.ccLogin = ccLogin; self.ccLive = ccLive
                    if let img, name != nil { self.preview = NSImage(cgImage: img, size: NSSize(width: img.width, height: img.height)) }
                    else if name == nil { self.preview = nil }
                }
            }
        }
    }

    func setLaunchAtLogin(_ on: Bool) {
        do {
            if on { try SMAppService.mainApp.register() } else { try SMAppService.mainApp.unregister() }
        } catch {
            logLines.append("Launch at login: \(error.localizedDescription)")
        }
        launchAtLogin = SMAppService.mainApp.status == .enabled
    }

    static func openPrivacy(_ pane: String) {
        if let u = URL(string: "x-apple.systempreferences:com.apple.preference.security?\(pane)") { NSWorkspace.shared.open(u) }
    }
}

private struct ContentHeightKey: PreferenceKey {
    static var defaultValue: CGFloat = 0
    static func reduce(value: inout CGFloat, nextValue: () -> CGFloat) { value = max(value, nextValue()) }
}

struct ContentView: View {
    @EnvironmentObject var m: AppModel
    @State private var showLog = false
    @State private var showSettings = false
    @State private var contentHeight: CGFloat = 500
    @State private var pairCode = ""

    /// Tallest the panel may get: the screen's usable height minus some room, so the
    /// window / menu bar panel never has to be taller than the display.
    static var maxHeight: CGFloat {
        let h = NSScreen.main?.visibleFrame.height ?? 700
        return max(300, h - 60)
    }

    var body: some View {
        ScrollView(.vertical) {
            content
                .background(GeometryReader { g in Color.clear.preference(key: ContentHeightKey.self, value: g.size.height) })
        }
        .frame(width: 400, height: min(max(contentHeight, 200), Self.maxHeight))
        .onPreferenceChange(ContentHeightKey.self) { h in
            let r = h.rounded(.up)
            if abs(r - contentHeight) > 0.5 { contentHeight = r }
        }
    }

    private var content: some View {
        VStack(alignment: .leading, spacing: 10) {
            HStack {
                Image(systemName: "keyboard.badge.eye").font(.title2)
                VStack(alignment: .leading, spacing: 0) {
                    Text("Cardputer Remote").font(.headline)
                    Text(m.listeningError ?? "Listening · \(m.ips.joined(separator: ", ")) · UDP \(Proto.macPort)")
                        .font(.caption).foregroundStyle(m.listeningError == nil ? Color.secondary : Color.red)
                }
                Spacer()
            }

            if !m.hasScreen || !m.hasAX {
                GroupBox {
                    VStack(alignment: .leading, spacing: 6) {
                        Text("Permissions needed").font(.subheadline.bold())
                        permRow("Screen Recording", ok: m.hasScreen) {
                            CGRequestScreenCaptureAccess()
                            AppModel.openPrivacy("Privacy_ScreenCapture")
                        }
                        permRow("Accessibility (keyboard & mouse)", ok: m.hasAX) {
                            InputInjector.requestAccessibility()
                            AppModel.openPrivacy("Privacy_Accessibility")
                        }
                        Text("After granting Screen Recording, quit and reopen the app.").font(.caption2).foregroundStyle(.secondary)
                        Text("Only needed for screen viewing and keyboard/mouse control. Claude mode works without them.").font(.caption2).foregroundStyle(.secondary)
                    }.frame(maxWidth: .infinity, alignment: .leading)
                }
            }

            GroupBox {
                if let name = m.connectedName {
                    VStack(alignment: .leading, spacing: 6) {
                        HStack {
                            Circle().fill(.green).frame(width: 8, height: 8)
                            Text("\(name)").bold()
                            Text(m.connectedIP).font(.caption).foregroundStyle(.secondary)
                            Spacer()
                            Button("Disconnect") { m.engine.disconnect() }
                        }
                        if let img = m.preview {
                            Image(nsImage: img).resizable().interpolation(.none)
                                .frame(width: 360, height: 202.5).clipShape(RoundedRectangle(cornerRadius: 6))
                                .overlay(RoundedRectangle(cornerRadius: 6).stroke(.quaternary))
                        }
                        Text(m.stats).font(.caption.monospacedDigit()).foregroundStyle(.secondary)
                        if !m.displayName.isEmpty { Text("Display: \(m.displayName)").font(.caption).foregroundStyle(.secondary) }
                    }.frame(maxWidth: .infinity, alignment: .leading)
                } else {
                    HStack {
                        Circle().fill(.gray).frame(width: 8, height: 8)
                        Text("No Cardputer connected").foregroundStyle(.secondary)
                        Spacer()
                    }
                }
            }

            GroupBox {
                VStack(alignment: .leading, spacing: 6) {
                    Text("Pair a Cardputer").font(.subheadline.bold())
                    Text(m.waitingCodes.isEmpty
                         ? "On the Cardputer choose \"Pair with a Mac\". It shows a 6-digit code: type it here."
                         : "\(m.waitingCodes.joined(separator: ", ")) is showing a code. Type it here.")
                        .font(.caption).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
                    HStack {
                        TextField("123456", text: $pairCode)
                            .font(.system(size: 20, weight: .semibold, design: .monospaced))
                            .textFieldStyle(.roundedBorder).frame(width: 130)
                            .onSubmit { submitPair() }
                            .onChange(of: pairCode) { _, v in
                                let d = String(v.filter(\.isNumber).prefix(6))
                                if d != v { pairCode = d }
                            }
                        Button("Pair") { submitPair() }.disabled(pairCode.count != 6)
                        Spacer()
                    }
                    if let st = m.pairStatus {
                        Text(st).font(.caption)
                            .foregroundStyle(m.pairStatusOK == true ? Color.green : m.pairStatusOK == false ? Color.red : Color.secondary)
                    }
                }.frame(maxWidth: .infinity, alignment: .leading)
            }

            GroupBox("Devices") {
                VStack(alignment: .leading, spacing: 6) {
                    if m.paired.isEmpty && m.nearby.isEmpty {
                        Text("Turn on the Cardputer and join the same Wi-Fi. It shows up here.").font(.caption).foregroundStyle(.secondary)
                    }
                    ForEach(m.paired) { d in
                        HStack {
                            Image(systemName: "checkmark.seal.fill").foregroundStyle(.green)
                            Text(d.name)
                            Text(d.online ? d.ip : "offline").font(.caption).foregroundStyle(.secondary)
                            Spacer()
                            Button("Forget") { m.engine.forget(d.id) }
                        }
                    }
                    ForEach(m.nearby) { d in
                        HStack {
                            Image(systemName: "dot.radiowaves.left.and.right").foregroundStyle(.blue)
                            Text(d.name)
                            Text(d.ip).font(.caption).foregroundStyle(.secondary)
                            Spacer()
                            if m.waitingCodes.contains(d.name) { Text("showing a code").font(.caption).foregroundStyle(.orange) }
                        }
                    }
                }.frame(maxWidth: .infinity, alignment: .leading)
            }

            GroupBox("Claude Code (Claude mode on the Cardputer)") {
                VStack(alignment: .leading, spacing: 6) {
                    HStack {
                        Image(systemName: !m.ccFound ? "xmark.octagon.fill" : m.ccLogin == 1 ? "checkmark.circle.fill" : m.ccLogin == 0 ? "exclamationmark.triangle.fill" : "questionmark.circle")
                            .foregroundStyle(!m.ccFound ? .red : m.ccLogin == 1 ? .green : .orange)
                        Text(!m.ccFound ? "Claude Code CLI not found" :
                             m.ccLogin == 1 ? "Claude Code \(m.ccVersion) · signed in" :
                             m.ccLogin == 0 ? "Claude Code \(m.ccVersion) · not signed in" : "Claude Code \(m.ccVersion)")
                        Spacer()
                        if m.ccFound && m.ccLogin != 1 { Button("Sign in…") { m.signInClaude() } }
                        Button { m.recheckClaude() } label: { Image(systemName: "arrow.clockwise") }.buttonStyle(.borderless)
                    }
                    if !m.ccFound {
                        Text("Install it from claude.com/code (no admin needed), or set its path below.").font(.caption).foregroundStyle(.secondary)
                    }
                    ForEach(m.ccLive) { r in
                        HStack {
                            Circle().fill(r.state == "wait" ? Color.orange : r.state == "run" || r.state == "start" ? Color.blue : Color.green).frame(width: 7, height: 7)
                            Text(r.title).lineLimit(1)
                            Text(r.kind == "chat" ? "chat" : r.folder).font(.caption).foregroundStyle(.secondary).lineLimit(1)
                            Spacer()
                            Button("End") { m.endClaudeSession(r.id) }.controlSize(.small)
                        }
                    }
                    HStack {
                        Text("Pinned folders").font(.caption.bold())
                        Spacer()
                        Button("Add…") { m.addPinnedFolder() }.controlSize(.small)
                    }
                    ForEach(m.pinnedList, id: \.self) { f in
                        HStack {
                            Image(systemName: "folder").foregroundStyle(.secondary)
                            Text(f.replacingOccurrences(of: ClaudeBridge.home, with: "~")).font(.caption).lineLimit(1)
                            Spacer()
                            Button { m.removePinned(f) } label: { Image(systemName: "minus.circle") }.buttonStyle(.borderless)
                        }
                    }
                    Toggle("Allow \"bypass permissions\" mode from the Cardputer", isOn: $m.ccAllowBypass).font(.caption)
                    TextField("claude path (blank = auto)", text: $m.ccClaudePath).font(.caption).textFieldStyle(.roundedBorder)
                }.frame(maxWidth: .infinity, alignment: .leading)
            }

            DisclosureGroup("Settings", isExpanded: $showSettings) {
                VStack(alignment: .leading, spacing: 6) {
                    Toggle("Unicode typing (for non-US keyboard layouts)", isOn: $m.unicodeTyping)
                    Toggle("Allow shell commands from the console (sh)", isOn: $m.allowShell)
                    Stepper("Max FPS: \(m.maxFPS)", value: $m.maxFPS, in: 5...30)
                    Stepper("Max JPEG quality: \(m.maxQuality)", value: $m.maxQuality, in: 30...95, step: 5)
                    Stepper("Packet pacing: \(m.pacing) µs", value: $m.pacing, in: 0...2000, step: 50)
                    Picker("Default aspect", selection: $m.defaultAspect) {
                        Text("Fit").tag(0); Text("Fill").tag(1); Text("Stretch").tag(2)
                    }.pickerStyle(.segmented)
                    Toggle("Launch at login", isOn: Binding(get: { m.launchAtLogin }, set: { m.setLaunchAtLogin($0) }))
                }.padding(.top, 4)
            }

            DisclosureGroup("Log", isExpanded: $showLog) {
                ScrollView {
                    Text(m.logLines.suffix(60).joined(separator: "\n"))
                        .font(.caption2.monospaced()).frame(maxWidth: .infinity, alignment: .leading).textSelection(.enabled)
                }.frame(height: 120)
            }

            HStack {
                Text("v1.0").font(.caption2).foregroundStyle(.tertiary)
                Spacer()
                Button("Quit") { NSApp.terminate(nil) }
            }
        }
        .padding(14)
        .frame(width: 400)
        .fixedSize(horizontal: false, vertical: true)
    }

    private func submitPair() {
        guard pairCode.count == 6 else { return }
        m.engine.pairWithCode(pairCode)
        pairCode = ""
    }

    private func permRow(_ title: String, ok: Bool, action: @escaping () -> Void) -> some View {
        HStack {
            Image(systemName: ok ? "checkmark.circle.fill" : "exclamationmark.triangle.fill").foregroundStyle(ok ? .green : .orange)
            Text(title)
            Spacer()
            if !ok { Button("Grant…", action: action) }
        }
    }
}

final class AppDelegate: NSObject, NSApplicationDelegate {
    var window: NSWindow?

    func applicationDidFinishLaunching(_ notification: Notification) {
        if ProcessInfo.processInfo.environment["CPR_HEADLESS"] != nil { _ = AppModel.shared; return }
        let m = AppModel.shared
        // First run / missing permissions: show a window so the user isn't hunting for the menu bar icon.
        if UserDefaults.standard.bool(forKey: "launchedBefore") == false {
            UserDefaults.standard.set(true, forKey: "launchedBefore")
            showWindow()
            if !m.hasScreen { CGRequestScreenCaptureAccess() }
            if !m.hasAX { InputInjector.requestAccessibility() }
        }
    }

    func applicationWillTerminate(_ notification: Notification) {
        let e = AppModel.shared.engine
        e.queue.sync { e.claude.endAll() }
    }

    func applicationShouldHandleReopen(_ sender: NSApplication, hasVisibleWindows flag: Bool) -> Bool {
        showWindow(); return true
    }

    func showWindow() {
        if window == nil {
            let host = NSHostingController(rootView: ContentView().environmentObject(AppModel.shared))
            host.sizingOptions = [.preferredContentSize]          // window follows the (screen-capped) content size
            let w = NSWindow(contentViewController: host)
            w.styleMask = [.titled, .closable, .miniaturizable]
            w.title = "Cardputer Remote"
            w.isReleasedWhenClosed = false
            w.center()
            window = w
        }
        NSApp.activate(ignoringOtherApps: true)
        window?.makeKeyAndOrderFront(nil)
    }
}

@main
struct CardputerRemoteApp: App {
    @NSApplicationDelegateAdaptor(AppDelegate.self) var delegate
    @StateObject private var model = AppModel.shared

    init() {
        let args = CommandLine.arguments
        if let i = args.firstIndex(of: "--render-test"), i + 1 < args.count {
            SelfTest.render(outDir: args[i + 1])
            exit(0)
        }
    }

    var body: some Scene {
        MenuBarExtra {
            ContentView().environmentObject(model)
        } label: {
            Image(systemName: model.connectedName != nil ? "keyboard.fill" : "keyboard")
        }
        .menuBarExtraStyle(.window)
    }
}
