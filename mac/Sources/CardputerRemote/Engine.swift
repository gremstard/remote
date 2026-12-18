import Foundation
import AppKit
import CoreGraphics

enum FollowMode: Int { case off, mouse, caret
    var label: String { ["FOLLOW: OFF", "FOLLOW: MOUSE", "FOLLOW: TEXT CARET"][rawValue] }
}

struct PairedDevice: Codable, Equatable {
    var id: String
    var name: String
    var keyHex: String
    var lastIP: String
    var key: Data { Data(hex: keyHex) ?? Data() }
}

/// Persisted pairings (UserDefaults).
final class DeviceStore {
    private let defaultsKey = "pairedDevices.v1"
    private(set) var devices: [PairedDevice] = []
    init() {
        if let d = UserDefaults.standard.data(forKey: defaultsKey), let list = try? JSONDecoder().decode([PairedDevice].self, from: d) { devices = list }
    }
    func get(_ id: String) -> PairedDevice? { devices.first { $0.id == id } }
    func upsert(_ d: PairedDevice) {
        devices.removeAll { $0.id == d.id }
        devices.append(d); save()
    }
    func remove(_ id: String) { devices.removeAll { $0.id == id }; save() }
    private func save() {
        if let d = try? JSONEncoder().encode(devices) { UserDefaults.standard.set(d, forKey: defaultsKey) }
    }
}

struct EngineSettings {
    var unicodeTyping = false
    var allowShell = false
    var maxFPS = 24
    var maxQuality = 85
    var pacingMicros: UInt32 = 150
    var defaultAspect = AspectMode.fit
}

/// Live state of one connected Cardputer.
final class Session {
    let deviceID: String
    let name: String
    let key: Data
    var peer: Peer
    let nonce: String
    var lastSeq: UInt64 = 0
    var lastHeard = Date()
    let started = Date()

    // View
    var zoom: Double = 1
    var focus: CGPoint?                 // centre of view, captured-frame pixels
    var follow: FollowMode = .off
    var sharpen = 1
    var color = ColorMode.normal
    var aspect = AspectMode.fit
    var windowFocus = false
    var cursorMode = 1                  // 0 hidden, 1 auto-hide, 2 always
    var remoteMode = false
    var fpsCap = 20
    var videoOn = true
    var displayIndex = 0
    var claudeOnly = false              // Claude mode: no screen capture, no input
    var ccCache: [Int: String] = [:]    // replies to recent Claude requests (retransmit-safe)

    // Streaming
    var frameID: UInt32 = 0
    var inflight: (id: UInt32, sent: TimeInterval)?
    var lastSentData: Data?
    var lastSendTime: TimeInterval = 0
    var quality = 70
    var forceFrame = true

    // Stats (rolling)
    var sentFrames = 0, ackedFrames = 0, lostFrames = 0, bytesSent = 0
    var rttSum: Double = 0
    var lastAdapt: TimeInterval = 0
    var fps: Double = 0, kbps: Double = 0, rttMs: Double = 0
    var lastStatTime: TimeInterval = 0, statFrames = 0, statBytes = 0

    // Tracking
    var lastCursor: CGPoint = .zero
    var lastCursorMove: TimeInterval = 0
    var caretGlobal: CGRect?
    var windowGlobal: CGRect?

    init(deviceID: String, name: String, key: Data, peer: Peer, nonce: String) {
        self.deviceID = deviceID; self.name = name; self.key = key; self.peer = peer; self.nonce = nonce
    }
}

struct NearbyDevice {
    var id: String
    var name: String
    var peer: Peer
    var paired: Bool
    var lastSeen: Date
    var pairNonce: String? = nil      // set while the Cardputer shows a pairing code
    var pairSeen = Date.distantPast
}

/// Everything network/streaming/input related runs on `queue`.
final class Engine {
    static let zoomSteps: [Double] = [1, 1.25, 1.5, 2, 2.5, 3, 4, 5, 6, 8, 10, 12, 16, 20, 24]

    let queue = DispatchQueue(label: "engine", qos: .userInteractive)
    private let axQueue = DispatchQueue(label: "engine.ax", qos: .userInitiated)
    private var socket: UDPSocket?
    let capturer = ScreenCapturer()
    let renderer = FrameRenderer()
    let injector = InputInjector()
    lazy var commands: CommandRunner = {
        let c = CommandRunner(injector: injector)
        c.allowShell = { [weak self] in self?.settings.allowShell ?? false }
        c.engineCommand = { [weak self] line in self?.consoleViewCommand(line) }
        return c
    }()
    let store = DeviceStore()

    var settings = EngineSettings()
    private(set) var session: Session?
    private(set) var nearby: [String: NearbyDevice] = [:]
    private var challenges: [String: (nonce: String, peer: Peer, time: Date)] = [:]
    /// Pairing attempts sent after the user typed a code (one per Cardputer showing a code).
    private var pairAttempts: [String: (name: String, key: Data, macNonce: String, time: Date)] = [:]
    private var pairStarted: Date?
    private var pairBad = 0
    /// Shown under the code field in the Mac UI.
    private(set) var pairStatus: (text: String, ok: Bool?)? = nil

    private var frameTimer: DispatchSourceTimer?
    private var housekeepingTimer: DispatchSourceTimer?
    private var axBusy = false
    private var lastAXPoll: TimeInterval = 0
    private var lastWindowPoll: TimeInterval = 0
    private var restartingCapture = false
    var lastPreview: CGImage?
    /// CPR_TESTPATTERN=1: stream a synthetic frame instead of the screen (protocol testing).
    lazy var testFrame: CVPixelBuffer? = ProcessInfo.processInfo.environment["CPR_TESTPATTERN"] != nil ? SelfTest.makeFrame() : nil
    lazy var testDisplay: DisplayInfo? = testFrame != nil ? DisplayInfo(id: CGMainDisplayID(), name: "Test pattern", boundsPoints: CGRect(x: 0, y: 0, width: 1440, height: 900), pixelWidth: 2880, pixelHeight: 1800) : nil

    var onChange: (() -> Void)?
    var onLog: ((String) -> Void)?
    var startError: String?
    lazy var claude: ClaudeBridge = {
        let b = ClaudeBridge(queue: queue)
        b.onLog = { [weak self] s in self?.log(s) }
        b.onChange = { [weak self] in self?.notify() }
        return b
    }()

    /// ASCII-only (the Cardputer fonts have no glyphs for curly quotes etc.)
    lazy var macName: String = {
        let raw = (Host.current().localizedName ?? "Mac").replacingOccurrences(of: "\u{2019}", with: "'")
        let ascii = String(raw.unicodeScalars.filter { $0.isASCII && $0.value >= 32 }.map(Character.init))
        return ascii.isEmpty ? "Mac" : String(ascii.prefix(40))
    }()

    func start() {
        queue.async { [self] in
            do {
                socket = try UDPSocket(port: Proto.macPort, queue: queue) { [weak self] data, peer in self?.receive(data, from: peer) }
                log("Listening on UDP \(Proto.macPort)")
            } catch {
                startError = error.localizedDescription
                log("ERROR: \(error.localizedDescription)")
            }
            let hk = DispatchSource.makeTimerSource(queue: queue)
            hk.schedule(deadline: .now() + 1, repeating: 1.0)
            hk.setEventHandler { [weak self] in self?.housekeeping() }
            hk.resume()
            housekeepingTimer = hk
            claude.refreshLoginState()
            notify()
        }
        capturer.onError = { [weak self] msg in
            self?.queue.async { self?.log("Capture stopped: \(msg)"); self?.osd("O", "CAPTURE ERROR") }
        }
        NotificationCenter.default.addObserver(forName: NSApplication.didChangeScreenParametersNotification, object: nil, queue: nil) { [weak self] _ in
            self?.queue.async { self?.restartCapture() }
        }
    }

    func log(_ s: String) {
        let f = DateFormatter(); f.dateFormat = "HH:mm:ss"
        onLog?("\(f.string(from: Date()))  \(s)")
    }

    private func notify() { onChange?() }

    // MARK: Sending

    private func send(_ text: String, to peer: Peer) { socket?.send(Data(("\(Proto.magic) " + text).utf8), to: peer) }

    func osd(_ color: String, _ text: String) {
        guard let s = session else { return }
        send("O \(color) \(Engine.ascii(text))", to: s.peer)
    }

    /// The Cardputer's bitmap fonts are ASCII-only.
    static func ascii(_ s: String) -> String {
        var out = ""
        for u in s.unicodeScalars {
            switch u.value {
            case 32..<127: out.unicodeScalars.append(u)
            case 0x2018, 0x2019, 0x2032: out += "'"
            case 0x201C, 0x201D: out += "\""
            case 0x2013, 0x2014, 0x2212: out += "-"
            case 0x2026: out += "..."
            case 0x00A0, 0x202F, 0x2009, 0x2007: out += " "
            case 0x00B0: out += "deg"
            case 0x2022, 0x00B7: out += "*"
            case 0x2192: out += "->"
            case 0x00C0...0x00FF:
                let d = String(u).decomposedStringWithCanonicalMapping.unicodeScalars.first!
                out += d.isASCII ? String(d) : "?"
            default: out += u.properties.isWhitespace ? " " : "?"
            }
        }
        return out
    }

    private func sendLines(_ lines: [String]) {
        guard let s = session else { return }
        var batch = ""
        for raw in lines {
            let line = String(Engine.ascii(raw.replacingOccurrences(of: "\t", with: "  ")).prefix(300))
            if batch.utf8.count + line.utf8.count + 1 > 1100 {
                send("R " + batch, to: s.peer); batch = ""
                usleep(1500)
            }
            batch += (batch.isEmpty ? "" : "\n") + line
        }
        if !batch.isEmpty { send("R " + batch, to: s.peer) }
        send("RE", to: s.peer)
    }

    // MARK: Receiving

    private func receive(_ data: Data, from peer: Peer) {
        guard let text = String(data: data, encoding: .utf8), text.hasPrefix(Proto.magic + " ") else { return }
        let firstLineEnd = text.firstIndex(of: "\n") ?? text.endIndex
        let header = text[..<firstLineEnd].split(separator: " ", omittingEmptySubsequences: true).map(String.init)
        guard header.count >= 3 else { return }
        let kind = header[1], devid = header[2]

        switch kind {
        case "HI":
            let paired = header.count > 3 && header[3] == "1"
            let name = header.count > 4 ? header[4...].joined(separator: " ") : devid
            let isNew = nearby[devid] == nil
            nearby[devid] = NearbyDevice(id: devid, name: name, peer: Peer(ip: peer.ip, port: Proto.devicePort), paired: paired, lastSeen: Date())
            if isNew { notify() }

        case "PAIRREQ2":
            // "PAIRREQ2 <devid> <nonce> <name>": the Cardputer is showing a pairing code.
            guard header.count > 3 else { return }
            let name = header.count > 4 ? header[4...].joined(separator: " ") : devid
            var dev = nearby[devid] ?? NearbyDevice(id: devid, name: name, peer: Peer(ip: peer.ip, port: Proto.devicePort), paired: false, lastSeen: Date())
            let changed = dev.pairNonce != header[3]
            dev.name = name; dev.peer = Peer(ip: peer.ip, port: Proto.devicePort); dev.lastSeen = Date()
            dev.pairNonce = header[3]; dev.pairSeen = Date()
            nearby[devid] = dev
            if changed {
                notify()
                if let c = ProcessInfo.processInfo.environment["CPR_TESTCODE"] { pairWithCode(c) }   // tests only
            }

        case "PAIROK":
            // The Cardputer accepted our code and proves it derived the same key.
            guard header.count > 3, let a = pairAttempts[devid] else { return }
            guard Crypto.equal(Crypto.hmacHex(key: a.key, "PAIRDEV" + devid + a.macNonce), header[3]) else { return }
            if store.get(devid)?.keyHex != a.key.hex {
                store.upsert(PairedDevice(id: devid, name: a.name, keyHex: a.key.hex, lastIP: peer.ipString))
                UserDefaults.standard.synchronize()
                log("Paired with \(a.name)")
            }
            send("PAIRDONE \(macName)", to: Peer(ip: peer.ip, port: Proto.devicePort))   // Cardputer saves only after this
            nearby[devid]?.paired = true
            nearby[devid]?.pairNonce = nil
            pairStatus = ("Paired with \(a.name)", true)
            pairStarted = nil
            notify()

        case "PAIRBAD":
            // Wrong code (only report it if no other Cardputer accepted).
            guard pairAttempts[devid] != nil else { return }
            pairAttempts[devid] = nil
            pairBad += 1
            if pairStatus?.ok != true && pairAttempts.isEmpty {
                pairStatus = ("Wrong code. Check the code on the Cardputer and try again.", false)
                pairStarted = nil
                notify()
            }

        case "CONN":
            guard let dev = store.get(devid) else {
                send("ERR NOTPAIRED", to: Peer(ip: peer.ip, port: Proto.devicePort))
                return
            }
            // CONN arrives both via broadcast and unicast: reuse a fresh challenge so both copies agree.
            var nonce = Crypto.randomHex(12)
            if let existing = challenges[devid], existing.peer.ip == peer.ip, Date().timeIntervalSince(existing.time) < 4 {
                nonce = existing.nonce
            }
            challenges[devid] = (nonce, Peer(ip: peer.ip, port: Proto.devicePort), Date())
            send("CHAL \(nonce) \(macName)", to: Peer(ip: peer.ip, port: Proto.devicePort))
            _ = dev

        case "AUTH":
            guard header.count > 3, let dev = store.get(devid), let ch = challenges[devid], ch.peer.ip == peer.ip,
                  Date().timeIntervalSince(ch.time) < 10 else { return }
            let expect = Crypto.hmacHex(key: dev.key, "AUTH" + ch.nonce)
            guard Crypto.equal(expect, header[3]) else { log("Auth failed for \(devid)"); return }
            challenges[devid] = nil
            beginSession(dev, peer: ch.peer, nonce: ch.nonce, claudeOnly: header.count > 4 && header[4] == "CL")

        case "C":
            guard let s = session, s.deviceID == devid, peer.ip == s.peer.ip, header.count >= 5,
                  let seq = UInt64(header[3]) else { return }
            let body = firstLineEnd < text.endIndex ? String(text[text.index(after: firstLineEnd)...]) : ""
            let expect = Crypto.hmacHex(key: s.key, "\(s.nonce):\(seq):\(body)", bytes: 8)
            guard seq > s.lastSeq, Crypto.equal(expect, header[4]) else { return }
            s.lastSeq = seq
            s.lastHeard = Date()
            for line in body.split(separator: "\n", omittingEmptySubsequences: true) {
                handleCommand(String(line), s)
                if session !== s { break }
            }
        default:
            break
        }
    }

    // MARK: Session lifecycle

    private func beginSession(_ dev: PairedDevice, peer: Peer, nonce: String, claudeOnly: Bool = false) {
        if let old = session { injector.releaseAll(); log("Replacing session with \(old.name)") }
        let s = Session(deviceID: dev.id, name: dev.name, key: dev.key, peer: peer, nonce: nonce)
        s.claudeOnly = claudeOnly
        s.fpsCap = min(20, settings.maxFPS)
        s.quality = min(70, settings.maxQuality)
        s.aspect = settings.defaultAspect
        session = s
        var d = dev; d.lastIP = peer.ipString; store.upsert(d)
        send("SESS \(macName)", to: peer)
        log("Connected: \(dev.name) @ \(peer.ipString)" + (claudeOnly ? " (Claude)" : ""))
        if claudeOnly {
            frameTimer?.cancel(); frameTimer = nil
            Task { await capturer.stop() }
            s.videoOn = false
            claude.refreshLoginState()
            notify()
            return
        }
        injector.unicodeTyping = settings.unicodeTyping
        if !InputInjector.hasAccessibility { osd("R", "MAC: ALLOW ACCESSIBILITY FOR INPUT") }
        if ProcessInfo.processInfo.environment["CPR_NOCAPTURE"] == nil { startCapture(displayIndex: 0) }
        startFrameTimer()
        notify()
    }

    func endSession(reason: String, notifyDevice: Bool = true) {
        guard let s = session else { return }
        if notifyDevice { send("BYE \(reason)", to: s.peer) }
        injector.releaseAll()
        session = nil
        frameTimer?.cancel(); frameTimer = nil
        Task { await capturer.stop() }
        log("Disconnected \(s.name): \(reason)")
        notify()
    }

    private func startCapture(displayIndex: Int) {
        let ids = ScreenCapturer.displayList()
        guard !ids.isEmpty else { return }
        let idx = ((displayIndex % ids.count) + ids.count) % ids.count
        session?.displayIndex = idx
        let id = ids[idx]
        let fps = settings.maxFPS + 6
        restartingCapture = true
        Task { [weak self] in
            guard let self else { return }
            do {
                try await self.capturer.start(displayID: id, fps: fps)
                self.queue.async {
                    self.restartingCapture = false
                    self.session?.focus = nil
                    self.session?.forceFrame = true
                    if let d = self.capturer.display, ids.count > 1 { self.osd("O", "MONITOR \(idx + 1)/\(ids.count): \(d.name)") }
                    self.notify()
                }
            } catch {
                self.queue.async {
                    self.restartingCapture = false
                    self.log("Screen capture failed: \(error.localizedDescription)")
                    self.osd("R", "ALLOW SCREEN RECORDING ON MAC")
                }
            }
        }
    }

    private func restartCapture() {
        guard let s = session else { return }
        startCapture(displayIndex: s.displayIndex)
    }

    private func startFrameTimer() {
        frameTimer?.cancel()
        let t = DispatchSource.makeTimerSource(flags: .strict, queue: queue)
        t.schedule(deadline: .now() + 0.05, repeating: .milliseconds(5), leeway: .milliseconds(1))
        t.setEventHandler { [weak self] in self?.frameTick() }
        t.resume()
        frameTimer = t
    }

    private func housekeeping() {
        let now = Date()
        nearby = nearby.filter { now.timeIntervalSince($0.value.lastSeen) < 6 }
        challenges = challenges.filter { now.timeIntervalSince($0.value.time) < 15 }
        if let t = pairStarted, now.timeIntervalSince(t) > 5 {
            pairStarted = nil
            pairAttempts = [:]
            pairStatus = ("The Cardputer didn't answer. Is it still showing the code?", false)
            notify()
        }
        for (id, d) in nearby where d.pairNonce != nil && now.timeIntervalSince(d.pairSeen) > 4 { nearby[id]?.pairNonce = nil; notify() }
        if let s = session {
            if now.timeIntervalSince(s.lastHeard) > 6 {
                endSession(reason: "timeout", notifyDevice: true)
            } else if !s.claudeOnly {
                sendStatus(s)
            }
        }
        claude.housekeeping()
        notify()
    }

    private func sendStatus(_ s: Session) {
        let ids = ScreenCapturer.displayList()
        let app = Engine.ascii(NSWorkspace.shared.frontmostApplication?.localizedName ?? "-").replacingOccurrences(of: " ", with: "_")
        let z = s.zoom == s.zoom.rounded() ? String(Int(s.zoom)) : String(format: "%g", s.zoom)
        send("ST fps=\(Int(s.fps.rounded())) q=\(s.quality) kb=\(Int(s.kbps)) rtt=\(Int(s.rttMs)) mon=\(s.displayIndex + 1)/\(ids.count) z=\(z) fol=\(s.follow.rawValue) app=\(app)", to: s.peer)
    }

    // MARK: View geometry

    private func baseRegion(_ s: Session, _ d: DisplayInfo) -> CGRect {
        let full = CGRect(x: 0, y: 0, width: d.pixelWidth, height: d.pixelHeight)
        if s.windowFocus, let w = s.windowGlobal {
            let r = d.toPixels(w).intersection(full)
            if r.width > 40, r.height > 40 { return r }
        }
        return full
    }

    private func viewRegion(_ s: Session, _ d: DisplayInfo, base: CGRect) -> CGRect {
        var w = base.width, h = base.height
        if s.aspect == .fill || s.zoom > 1.001 {
            let a = Double(Proto.outW) / Double(Proto.outH)
            if Double(base.width / base.height) > a { h = base.height; w = h * a } else { w = base.width; h = w / a }
            w /= s.zoom; h /= s.zoom
        }
        let f = s.focus ?? CGPoint(x: base.midX, y: base.midY)
        let x = min(max(f.x - w / 2, base.minX), base.maxX - w)
        let y = min(max(f.y - h / 2, base.minY), base.maxY - h)
        s.focus = CGPoint(x: x + w / 2, y: y + h / 2)
        return CGRect(x: x, y: y, width: w, height: h)
    }

    /// Edge-push follow: keep the target inside the inner part of the view, smoothly.
    private func applyFollow(_ s: Session, region: CGRect, target: CGRect) {
        guard var f = s.focus else { return }
        let mx = region.width * 0.22, my = region.height * 0.22
        var dx: CGFloat = 0, dy: CGFloat = 0
        if target.minX < region.minX + mx { dx = target.minX - (region.minX + mx) }
        else if target.maxX > region.maxX - mx { dx = target.maxX - (region.maxX - mx) }
        if target.minY < region.minY + my { dy = target.minY - (region.minY + my) }
        else if target.maxY > region.maxY - my { dy = target.maxY - (region.maxY - my) }
        // Jump if the target is far away (e.g. cursor teleported), else glide.
        let far = abs(dx) > region.width * 1.5 || abs(dy) > region.height * 1.5
        let k: CGFloat = far ? 1 : 0.4
        f.x += dx * k; f.y += dy * k
        s.focus = f
    }

    // MARK: Frame loop

    private func frameTick() {
        guard let s = session, s.videoOn, !restartingCapture else { return }
        let now = ProcessInfo.processInfo.systemUptime
        let interval = 1.0 / Double(max(5, min(s.fpsCap, settings.maxFPS)))
        if let inf = s.inflight {
            if now - inf.sent < 0.30 { return }        // waiting for ACK
            s.lostFrames += 1; s.inflight = nil         // assume lost
        }
        if now - s.lastSendTime < interval { return }
        guard let pb = testFrame ?? capturer.latestFrame(), let d = testDisplay ?? capturer.display else { return }

        // Cursor & focus tracking
        let cursorG = injector.cursorLocation
        if cursorG != s.lastCursor { s.lastCursor = cursorG; s.lastCursorMove = now }
        if s.follow == .caret, now - lastAXPoll > 0.15, !axBusy {
            axBusy = true; lastAXPoll = now
            axQueue.async { [weak self] in
                let r = FocusTracker.caretBounds()
                self?.queue.async { self?.session?.caretGlobal = r; self?.axBusy = false }
            }
        }
        if s.windowFocus, now - lastWindowPoll > 0.3 {
            lastWindowPoll = now
            s.windowGlobal = FocusTracker.frontWindowBounds()
        }

        let base = baseRegion(s, d)
        var region = viewRegion(s, d, base: base)
        let cursorPx = d.toPixels(cursorG)
        if s.zoom > 1.001 {
            switch s.follow {
            case .mouse:
                applyFollow(s, region: region, target: CGRect(x: cursorPx.x - 2, y: cursorPx.y - 2, width: 4, height: 4))
            case .caret:
                if let c = s.caretGlobal, now - s.lastCursorMove > 0.6 { applyFollow(s, region: region, target: d.toPixels(c)) }
                else { applyFollow(s, region: region, target: CGRect(x: cursorPx.x - 2, y: cursorPx.y - 2, width: 4, height: 4)) }
            case .off: break
            }
            region = viewRegion(s, d, base: base)
        }

        let showCursor: Bool
        switch s.cursorMode {
        case 0: showCursor = false
        case 2: showCursor = true
        default: showCursor = s.remoteMode || now - s.lastCursorMove < 2.0 || injector.isDragging
        }
        let req = RenderRequest(region: region, aspect: s.aspect, color: s.color, sharpen: s.sharpen,
                                cursor: showCursor ? cursorPx : nil, cursorSize: 13,
                                caret: s.follow == .caret ? s.caretGlobal.map { d.toPixels($0) } : nil,
                                dragging: injector.isDragging)
        guard let img = renderer.render(pb, req) else { return }
        guard var jpg = renderer.encodeJPEG(img, quality: s.quality) else { return }
        if jpg.count > 60_000, let j2 = renderer.encodeJPEG(img, quality: max(20, s.quality - 30)) { jpg = j2 }
        if jpg.count > 160_000 { return }

        if testFrame != nil { s.forceFrame = true }   // test pattern: measure raw throughput
        let unchanged = jpg == s.lastSentData
        if unchanged && !s.forceFrame && now - s.lastSendTime < 1.0 { return }
        s.forceFrame = false
        lastPreview = img
        sendFrame(jpg, s, now: now)
        adaptQuality(s, now: now)
    }

    private func sendFrame(_ jpg: Data, _ s: Session, now: TimeInterval) {
        s.frameID &+= 1
        if s.frameID == 0 { s.frameID = 1 }
        let total = (jpg.count + Proto.chunkSize - 1) / Proto.chunkSize
        guard total > 0, total <= 120 else { return }
        let fid = s.frameID
        jpg.withUnsafeBytes { raw in
            let bytes = raw.bindMemory(to: UInt8.self)
            for i in 0..<total {
                var pkt = Data(capacity: 7 + Proto.chunkSize)
                pkt.append(0xAA)
                pkt.append(UInt8(fid & 0xFF)); pkt.append(UInt8((fid >> 8) & 0xFF)); pkt.append(UInt8((fid >> 16) & 0xFF)); pkt.append(UInt8((fid >> 24) & 0xFF))
                pkt.append(UInt8(total)); pkt.append(UInt8(i))
                let start = i * Proto.chunkSize, end = min(jpg.count, start + Proto.chunkSize)
                pkt.append(contentsOf: UnsafeBufferPointer(rebasing: bytes[start..<end]))
                socket?.send(pkt, to: s.peer)
                if settings.pacingMicros > 0, i + 1 < total { usleep(settings.pacingMicros) }
            }
        }
        s.inflight = (fid, now)
        s.lastSentData = jpg
        s.lastSendTime = now
        s.sentFrames += 1
        s.bytesSent += jpg.count
        s.statFrames += 1
        s.statBytes += jpg.count
        if now - s.lastStatTime >= 1.0 {
            let dt = now - s.lastStatTime
            s.fps = Double(s.statFrames) / dt
            s.kbps = Double(s.statBytes) * 8 / 1000 / dt
            s.statFrames = 0; s.statBytes = 0; s.lastStatTime = now
        }
    }

    private func handleAck(_ fid: UInt32, _ s: Session) {
        guard let inf = s.inflight, inf.id == fid else { return }
        let rtt = ProcessInfo.processInfo.systemUptime - inf.sent
        s.rttSum += rtt
        s.ackedFrames += 1
        s.rttMs = s.rttMs * 0.8 + rtt * 1000 * 0.2
        s.inflight = nil
    }

    private func adaptQuality(_ s: Session, now: TimeInterval) {
        guard now - s.lastAdapt > 2.0, s.sentFrames >= 8 else { return }
        let loss = Double(s.lostFrames) / Double(max(1, s.sentFrames))
        let avgRtt = s.ackedFrames > 0 ? s.rttSum / Double(s.ackedFrames) : 1
        let target = 1.0 / Double(s.fpsCap)
        if loss > 0.12 || avgRtt > target * 1.6 { s.quality = max(25, s.quality - (loss > 0.3 ? 12 : 6)) }
        else if loss < 0.03 && avgRtt < target * 0.9 { s.quality = min(settings.maxQuality, s.quality + 4) }
        s.sentFrames = 0; s.ackedFrames = 0; s.lostFrames = 0; s.rttSum = 0; s.lastAdapt = now
    }

    // MARK: Commands from the Cardputer

    private func handleCommand(_ line: String, _ s: Session) {
        let p = line.split(separator: " ", maxSplits: 1, omittingEmptySubsequences: false).map(String.init)
        let cmd = p[0]
        let arg = p.count > 1 ? p[1] : ""
        let nums = arg.split(separator: " ").compactMap { Double($0) }
        func i(_ k: Int) -> Int { k < nums.count ? Int(nums[k]) : 0 }

        switch cmd {
        case "PING": break
        case "ACK": if let f = UInt32(arg) { handleAck(f, s) }
        case "VID": s.videoOn = arg != "0"; s.forceFrame = true; s.inflight = nil
        case "KF": s.forceFrame = true; s.inflight = nil
        case "MODE": s.remoteMode = arg == "R"; s.forceFrame = true
        case "BYE", "STOP": endSession(reason: "closed on Cardputer", notifyDevice: false)

        // --- view ---
        case "Z+": setZoom(s, step: +1)
        case "Z-": setZoom(s, step: -1)
        case "Z0": s.zoom = 1; s.focus = nil; osd("C", "ZOOM RESET 1x"); s.forceFrame = true
        case "ZS": if let z = nums.first { s.zoom = max(1, min(24, z)); osd("C", "ZOOM \(fmtZoom(s.zoom))"); s.forceFrame = true }
        case "ZR": readZoom(s)
        case "U", "D", "L", "R": pan(s, cmd)
        case "F": s.follow = FollowMode(rawValue: (s.follow.rawValue + 1) % 3)!; osd("C", s.follow.label)
        case "F0", "F1", "F2": s.follow = FollowMode(rawValue: Int(cmd.dropFirst())!)!; osd("C", s.follow.label)
        case "S": s.sharpen = (s.sharpen + 1) % 3; osd("G", ["SHARPEN: OFF", "SHARPEN: NORMAL", "SHARPEN: HIGH"][s.sharpen]); s.forceFrame = true
        case "COL": s.color = ColorMode(rawValue: (s.color.rawValue + 1) % ColorMode.allCases.count)!; osd("G", "COLOR: " + s.color.label); s.forceFrame = true
        case "ASP": s.aspect = AspectMode(rawValue: (s.aspect.rawValue + 1) % AspectMode.allCases.count)!; osd("G", "ASPECT: " + s.aspect.label); s.forceFrame = true
        case "WIN":
            s.windowFocus.toggle(); s.focus = nil; s.windowGlobal = FocusTracker.frontWindowBounds()
            osd("C", s.windowFocus ? "WINDOW FOCUS: ON" : "WINDOW FOCUS: OFF"); s.forceFrame = true
        case "MON": startCapture(displayIndex: s.displayIndex + 1); osd("O", "SWITCHING MONITOR...")
        case "FPS":
            let opts = [10, 15, 20, 25, 30].filter { $0 <= settings.maxFPS }
            let next = opts.first { $0 > s.fpsCap } ?? opts.first ?? 10
            s.fpsCap = next; osd("Y", "FPS CAP: \(next)")
        case "CUR": s.cursorMode = (s.cursorMode + 1) % 3; osd("Y", ["CURSOR: HIDDEN", "CURSOR: AUTO", "CURSOR: ALWAYS"][s.cursorMode]); s.forceFrame = true
        case "INFO":
            osd("W", "\(Int(s.fps.rounded()))FPS Q\(s.quality) \(Int(s.kbps))kbps \(Int(s.rttMs))ms")
        case "SHOT":
            if let pb = capturer.latestFrame(), let png = renderer.pngData(pb) {
                let f = DateFormatter(); f.dateFormat = "yyyy-MM-dd 'at' HH.mm.ss"
                let url = FileManager.default.homeDirectoryForCurrentUser.appendingPathComponent("Desktop/Cardputer Shot \(f.string(from: Date())).png")
                do { try png.write(to: url); osd("G", "SAVED TO DESKTOP") } catch { osd("R", "SAVE FAILED") }
            }

        // --- input ---
        case "K":
            if nums.count >= 1 { injector.keyTap(usage: i(0), mods: Mods(rawValue: i(1))) }
        case "M":
            injector.setHeldModifiers(Mods(rawValue: i(0)))
        case "MM":
            if nums.count >= 2 { injector.moveMouse(dx: nums[0], dy: nums[1]); s.lastCursorMove = ProcessInfo.processInfo.systemUptime }
        case "MB":
            if nums.count >= 2 { injector.mouseButton(i(0), down: i(1) != 0); s.forceFrame = true }
        case "MC":
            injector.click(i(0), count: max(1, i(1)))
        case "SC":
            if nums.count >= 2 { injector.scroll(dx: nums[0], dy: nums[1]) }
        case "G": injector.globeTap(); osd("Y", "GLOBE / FN")
        case "TXT": injector.typeText(arg)
        case "CC":
            // CC <reqid> <VERB> <args...>  ->  "CC <reqid>\n<payload>"
            let q = arg.split(separator: " ", maxSplits: 2, omittingEmptySubsequences: false).map(String.init)
            guard q.count >= 2, let rid = Int(q[0]) else { break }
            let verb = q[1], rest = q.count > 2 ? q[2] : ""
            var reply: String
            if verb != "POLL", verb != "LIST", verb != "INFO", let cached = s.ccCache[rid] { reply = cached }
            else {
                reply = claude.handle(verb, rest)
                if verb != "POLL" {
                    s.ccCache[rid] = reply
                    if s.ccCache.count > 40, let mn = s.ccCache.keys.min() { s.ccCache[mn] = nil }
                }
            }
            send("CC \(rid)\n" + reply, to: s.peer)
        case "A":
            if let o = commands.action(arg) { osd("C", o) } else { osd("R", "UNKNOWN ACTION") }
        case "X":
            log("Console: \(arg)")
            commands.run(arg) { [weak self] lines in self?.queue.async { self?.sendLines(lines) } }
        default:
            break
        }
    }

    private func fmtZoom(_ z: Double) -> String { z == z.rounded() ? "\(Int(z))x" : String(format: "%gx", z) }

    private func setZoom(_ s: Session, step: Int) {
        let steps = Engine.zoomSteps
        let idx = steps.lastIndex { $0 <= s.zoom + 0.001 } ?? 0
        let newIdx = max(0, min(steps.count - 1, idx + step))
        let wasOne = s.zoom <= 1.001
        s.zoom = steps[newIdx]
        if wasOne, s.zoom > 1, let d = capturer.display, s.follow != .off || s.remoteMode {
            s.focus = d.toPixels(injector.cursorLocation)   // zoom toward the cursor
        }
        if s.zoom <= 1.001 { s.focus = nil }
        osd("Y", "ZOOM \(fmtZoom(s.zoom))")
        s.forceFrame = true
    }

    /// One-key "read text here": zoom to a legible level around the caret (or the cursor) and follow it.
    private func readZoom(_ s: Session) {
        guard let d = capturer.display else { return }
        let caret = FocusTracker.caretBounds()
        let pointsWide = d.boundsPoints.width
        let ideal = Double(pointsWide / 300)
        let z = Engine.zoomSteps.min { abs($0 - ideal) < abs($1 - ideal) } ?? 4
        if s.zoom > 1.001 && abs(s.zoom - z) < 0.01 {
            s.zoom = 1; s.focus = nil; osd("C", "READ ZOOM OFF"); s.forceFrame = true; return
        }
        s.zoom = max(2, z)
        if let c = caret, CGRect(origin: .zero, size: CGSize(width: d.pixelWidth, height: d.pixelHeight)).contains(d.toPixels(CGPoint(x: c.midX, y: c.midY))) {
            s.focus = d.toPixels(CGPoint(x: c.midX, y: c.midY)); s.follow = .caret; s.caretGlobal = c
            osd("C", "READ \(fmtZoom(s.zoom)) @ TEXT CARET")
        } else {
            s.focus = d.toPixels(injector.cursorLocation); s.follow = .mouse
            osd("C", "READ \(fmtZoom(s.zoom)) @ MOUSE")
        }
        s.forceFrame = true
    }

    private func pan(_ s: Session, _ dir: String) {
        guard let d = capturer.display else { return }
        let base = baseRegion(s, d)
        let r = viewRegion(s, d, base: base)
        var f = s.focus ?? CGPoint(x: r.midX, y: r.midY)
        switch dir {
        case "U": f.y -= r.height * 0.25
        case "D": f.y += r.height * 0.25
        case "L": f.x -= r.width * 0.25
        default: f.x += r.width * 0.25
        }
        s.focus = f
        if s.follow != .off { s.follow = .off; osd("Y", "PAN (FOLLOW OFF)") }
        s.forceFrame = true
    }

    /// View commands available from the console ("zoom 4", "mon 2", ...)
    private func consoleViewCommand(_ line: String) -> String? {
        // Called from CommandRunner on the engine queue.
        guard let s = session else { return nil }
        let p = line.lowercased().split(separator: " ").map(String.init)
        guard p.count == 2, let n = Double(p[1]) else { return nil }
        switch p[0] {
        case "zoom", "z": s.zoom = max(1, min(24, n)); if s.zoom == 1 { s.focus = nil }; s.forceFrame = true; return "zoom \(fmtZoom(s.zoom))"
        case "mon", "monitor": startCapture(displayIndex: Int(n) - 1); return "monitor \(Int(n))"
        case "fps": s.fpsCap = max(5, min(settings.maxFPS, Int(n))); return "fps cap \(s.fpsCap)"
        case "color": s.color = ColorMode(rawValue: Int(n) % ColorMode.allCases.count) ?? .normal; s.forceFrame = true; return "color \(s.color.label)"
        case "sharp": s.sharpen = max(0, min(2, Int(n))); s.forceFrame = true; return "sharpen \(s.sharpen)"
        case "quality", "q": s.quality = max(20, min(95, Int(n))); return "quality \(s.quality)"
        default: return nil
        }
    }

    // MARK: Pairing (called from UI)

    /// The user typed the code shown on a Cardputer. Both sides derive the key from the code plus
    /// two random nonces and prove it to each other; nothing secret goes over the network.
    func pairWithCode(_ raw: String) {
        let code = raw.filter(\.isNumber)
        queue.async { [self] in
            guard code.count == 6 else { pairStatus = ("Type the 6-digit code shown on the Cardputer.", false); notify(); return }
            let waiting = nearby.values.filter { $0.pairNonce != nil && Date().timeIntervalSince($0.pairSeen) < 4 }
            guard !waiting.isEmpty else {
                pairStatus = ("No Cardputer is showing a code. On it, choose \"Pair with a Mac\".", false)
                notify(); return
            }
            pairAttempts = [:]
            for d in waiting {
                let macNonce = Crypto.randomHex(12)
                let key = Crypto.hmac(key: Data(code.utf8), "CPRKEY" + d.pairNonce! + macNonce)
                pairAttempts[d.id] = (d.name, key, macNonce, Date())
                let proof = Crypto.hmacHex(key: key, "PAIRMAC" + d.id + macNonce)
                for _ in 0..<2 { send("PAIRTRY \(d.id) \(macNonce) \(proof) \(macName)", to: d.peer) }
            }
            pairStarted = Date()
            pairStatus = ("Pairing...", nil)
            notify()
        }
    }

    func forget(_ id: String) {
        queue.async { [self] in
            if session?.deviceID == id { endSession(reason: "unpaired on Mac") }
            store.remove(id)
            notify()
        }
    }

    func disconnect() { queue.async { [self] in endSession(reason: "disconnected from Mac") } }

    func updateSettings(_ s: EngineSettings) {
        queue.async { [self] in
            settings = s
            injector.unicodeTyping = s.unicodeTyping
            if let sess = session { sess.fpsCap = min(sess.fpsCap, s.maxFPS); sess.quality = min(sess.quality, s.maxQuality) }
        }
    }
}
