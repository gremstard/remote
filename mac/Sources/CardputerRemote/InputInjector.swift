import Foundation
import AppKit
import CoreGraphics
import Carbon.HIToolbox

/// Converts Cardputer input (USB-HID usage codes + modifier mask) into real macOS keyboard/mouse events.
final class InputInjector {
    private let src = CGEventSource(stateID: .hidSystemState)
    private(set) var heldMods: Mods = []
    private var buttonsDown: Set<Int> = []       // 0 left, 1 right, 2 middle
    private var lastClick: (time: TimeInterval, button: Int, pos: CGPoint, count: Int) = (0, -1, .zero, 0)
    var unicodeTyping = false

    static var hasAccessibility: Bool { AXIsProcessTrusted() }
    static func requestAccessibility() {
        let opts = [kAXTrustedCheckOptionPrompt.takeUnretainedValue() as String: true] as CFDictionary
        _ = AXIsProcessTrustedWithOptions(opts)
    }

    // MARK: HID usage -> macOS virtual keycode (ANSI positions)
    static let hidToVK: [Int: Int] = {
        var m: [Int: Int] = [:]
        let letters: [Int] = [kVK_ANSI_A, kVK_ANSI_B, kVK_ANSI_C, kVK_ANSI_D, kVK_ANSI_E, kVK_ANSI_F, kVK_ANSI_G, kVK_ANSI_H, kVK_ANSI_I,
                              kVK_ANSI_J, kVK_ANSI_K, kVK_ANSI_L, kVK_ANSI_M, kVK_ANSI_N, kVK_ANSI_O, kVK_ANSI_P, kVK_ANSI_Q, kVK_ANSI_R,
                              kVK_ANSI_S, kVK_ANSI_T, kVK_ANSI_U, kVK_ANSI_V, kVK_ANSI_W, kVK_ANSI_X, kVK_ANSI_Y, kVK_ANSI_Z]
        for (i, vk) in letters.enumerated() { m[0x04 + i] = vk }
        let digits: [Int] = [kVK_ANSI_1, kVK_ANSI_2, kVK_ANSI_3, kVK_ANSI_4, kVK_ANSI_5, kVK_ANSI_6, kVK_ANSI_7, kVK_ANSI_8, kVK_ANSI_9, kVK_ANSI_0]
        for (i, vk) in digits.enumerated() { m[0x1E + i] = vk }
        m[0x28] = kVK_Return; m[0x29] = kVK_Escape; m[0x2A] = kVK_Delete; m[0x2B] = kVK_Tab; m[0x2C] = kVK_Space
        m[0x2D] = kVK_ANSI_Minus; m[0x2E] = kVK_ANSI_Equal; m[0x2F] = kVK_ANSI_LeftBracket; m[0x30] = kVK_ANSI_RightBracket
        m[0x31] = kVK_ANSI_Backslash; m[0x33] = kVK_ANSI_Semicolon; m[0x34] = kVK_ANSI_Quote; m[0x35] = kVK_ANSI_Grave
        m[0x36] = kVK_ANSI_Comma; m[0x37] = kVK_ANSI_Period; m[0x38] = kVK_ANSI_Slash; m[0x39] = kVK_CapsLock
        let fkeys: [Int] = [kVK_F1, kVK_F2, kVK_F3, kVK_F4, kVK_F5, kVK_F6, kVK_F7, kVK_F8, kVK_F9, kVK_F10, kVK_F11, kVK_F12]
        for (i, vk) in fkeys.enumerated() { m[0x3A + i] = vk }
        let fhigh: [Int] = [kVK_F13, kVK_F14, kVK_F15, kVK_F16, kVK_F17, kVK_F18, kVK_F19, kVK_F20]
        for (i, vk) in fhigh.enumerated() { m[0x68 + i] = vk }
        m[0x4A] = kVK_Home; m[0x4B] = kVK_PageUp; m[0x4C] = kVK_ForwardDelete; m[0x4D] = kVK_End; m[0x4E] = kVK_PageDown
        m[0x4F] = kVK_RightArrow; m[0x50] = kVK_LeftArrow; m[0x51] = kVK_DownArrow; m[0x52] = kVK_UpArrow
        m[0x75] = kVK_Help
        return m
    }()

    /// US layout characters for unicode typing mode: usage -> (plain, shifted)
    static let hidToChar: [Int: (String, String)] = {
        var m: [Int: (String, String)] = [:]
        for i in 0..<26 {
            let c = String(UnicodeScalar(UInt8(97 + i)))
            m[0x04 + i] = (c, c.uppercased())
        }
        let d = ["1", "2", "3", "4", "5", "6", "7", "8", "9", "0"], s = ["!", "@", "#", "$", "%", "^", "&", "*", "(", ")"]
        for i in 0..<10 { m[0x1E + i] = (d[i], s[i]) }
        m[0x2C] = (" ", " "); m[0x2D] = ("-", "_"); m[0x2E] = ("=", "+"); m[0x2F] = ("[", "{"); m[0x30] = ("]", "}")
        m[0x31] = ("\\", "|"); m[0x33] = (";", ":"); m[0x34] = ("'", "\""); m[0x35] = ("`", "~"); m[0x36] = (",", "<")
        m[0x37] = (".", ">"); m[0x38] = ("/", "?")
        return m
    }()

    private func cgFlags(_ m: Mods) -> CGEventFlags {
        var f: CGEventFlags = []
        if m.contains(.shift) { f.insert(.maskShift) }
        if m.contains(.ctrl) { f.insert(.maskControl) }
        if m.contains(.opt) { f.insert(.maskAlternate) }
        if m.contains(.cmd) { f.insert(.maskCommand) }
        if m.contains(.fn) { f.insert(.maskSecondaryFn) }
        return f
    }

    // MARK: Modifiers

    /// Mirror the physical modifier state of the Cardputer (needed for Cmd-Tab switching, Shift-click, etc.)
    func setHeldModifiers(_ newMods: Mods) {
        let order: [(Mods, Int)] = [(.ctrl, kVK_Control), (.opt, kVK_Option), (.cmd, kVK_Command), (.shift, kVK_Shift)]
        var cur = heldMods
        for (flag, vk) in order where cur.contains(flag) != newMods.contains(flag) {
            if newMods.contains(flag) { cur.insert(flag) } else { cur.remove(flag) }
            if let e = CGEvent(keyboardEventSource: src, virtualKey: CGKeyCode(vk), keyDown: newMods.contains(flag)) {
                e.type = .flagsChanged
                e.flags = cgFlags(cur)
                e.post(tap: .cghidEventTap)
            }
        }
        heldMods = newMods.subtracting(.fn)
    }

    // MARK: Keys

    func keyTap(usage: Int, mods: Mods) {
        var all = heldMods.union(mods)
        var vkOpt = InputInjector.hidToVK[usage]

        // "Real fn" combos: translate the ones macOS keyboards do in hardware.
        if all.contains(.fn) {
            if let mapped = fnTranslate(usage: usage, mods: all) {
                if mapped { return }
            }
        }

        // Unicode mode: layout-independent typing of plain characters.
        if unicodeTyping, all.isDisjoint(with: [.ctrl, .opt, .cmd, .fn]), let pair = InputInjector.hidToChar[usage] {
            typeText(all.contains(.shift) ? pair.1 : pair.0)
            return
        }
        guard let vk = vkOpt else { return }
        var flags = cgFlags(all)
        switch vk {
        case kVK_LeftArrow, kVK_RightArrow, kVK_UpArrow, kVK_DownArrow:
            flags.insert(.maskNumericPad); flags.insert(.maskSecondaryFn)
        case kVK_Home, kVK_End, kVK_PageUp, kVK_PageDown, kVK_ForwardDelete, kVK_Help,
             kVK_F1, kVK_F2, kVK_F3, kVK_F4, kVK_F5, kVK_F6, kVK_F7, kVK_F8, kVK_F9, kVK_F10, kVK_F11, kVK_F12:
            flags.insert(.maskSecondaryFn)
        default: break
        }
        all.remove(.fn)
        vkOpt = vk
        post(vk: vk, flags: flags)
    }

    private func post(vk: Int, flags: CGEventFlags) {
        for down in [true, false] {
            guard let e = CGEvent(keyboardEventSource: src, virtualKey: CGKeyCode(vk), keyDown: down) else { continue }
            e.flags = flags
            e.post(tap: .cghidEventTap)
        }
    }

    /// Press a combination like "cmd+shift+4" or "ctrl+up".
    func combo(_ spec: String) -> Bool {
        var mods: Mods = []
        var key: Int?
        for raw in spec.lowercased().split(separator: "+").map(String.init) {
            switch raw {
            case "cmd", "command", "⌘": mods.insert(.cmd)
            case "ctrl", "control", "^": mods.insert(.ctrl)
            case "opt", "option", "alt", "⌥": mods.insert(.opt)
            case "shift", "⇧": mods.insert(.shift)
            case "fn", "globe": mods.insert(.fn)
            default: key = InputInjector.namedKey(raw)
            }
        }
        guard let k = key else { return false }
        var flags = cgFlags(mods.union(heldMods))
        if [kVK_LeftArrow, kVK_RightArrow, kVK_UpArrow, kVK_DownArrow].contains(k) { flags.insert(.maskNumericPad); flags.insert(.maskSecondaryFn) }
        post(vk: k, flags: flags)
        return true
    }

    static func namedKey(_ n: String) -> Int? {
        let named: [String: Int] = [
            "space": kVK_Space, "spc": kVK_Space, "enter": kVK_Return, "return": kVK_Return, "tab": kVK_Tab, "esc": kVK_Escape, "escape": kVK_Escape,
            "delete": kVK_Delete, "backspace": kVK_Delete, "bksp": kVK_Delete, "fwddel": kVK_ForwardDelete, "del": kVK_ForwardDelete,
            "up": kVK_UpArrow, "down": kVK_DownArrow, "left": kVK_LeftArrow, "right": kVK_RightArrow,
            "home": kVK_Home, "end": kVK_End, "pgup": kVK_PageUp, "pageup": kVK_PageUp, "pgdn": kVK_PageDown, "pagedown": kVK_PageDown,
            "f1": kVK_F1, "f2": kVK_F2, "f3": kVK_F3, "f4": kVK_F4, "f5": kVK_F5, "f6": kVK_F6, "f7": kVK_F7, "f8": kVK_F8,
            "f9": kVK_F9, "f10": kVK_F10, "f11": kVK_F11, "f12": kVK_F12, "f13": kVK_F13, "f14": kVK_F14, "f15": kVK_F15,
            "f16": kVK_F16, "f17": kVK_F17, "f18": kVK_F18, "f19": kVK_F19, "f20": kVK_F20,
            "-": kVK_ANSI_Minus, "minus": kVK_ANSI_Minus, "=": kVK_ANSI_Equal, "plus": kVK_ANSI_Equal, "equal": kVK_ANSI_Equal,
            "[": kVK_ANSI_LeftBracket, "]": kVK_ANSI_RightBracket, "\\": kVK_ANSI_Backslash, ";": kVK_ANSI_Semicolon,
            "'": kVK_ANSI_Quote, "`": kVK_ANSI_Grave, ",": kVK_ANSI_Comma, ".": kVK_ANSI_Period, "/": kVK_ANSI_Slash,
        ]
        if let k = named[n] { return k }
        if n.count == 1, let ch = n.unicodeScalars.first {
            for (usage, pair) in hidToChar where pair.0 == String(ch) { return hidToVK[usage] }
        }
        return nil
    }

    /// Returns true if handled.
    private func fnTranslate(usage: Int, mods: Mods) -> Bool? {
        let rest = mods.subtracting(.fn)
        func tap(_ vk: Int, _ m: Mods = []) { var f = cgFlags(rest.union(m)); f.insert(.maskSecondaryFn); post(vk: vk, flags: f) }
        switch usage {
        case 0x52: tap(kVK_PageUp); return true
        case 0x51: tap(kVK_PageDown); return true
        case 0x50: tap(kVK_Home); return true
        case 0x4F: tap(kVK_End); return true
        case 0x2A: tap(kVK_ForwardDelete); return true
        case 0x1E...0x27: // 1..0 -> F1..F10
            let f: [Int] = [kVK_F1, kVK_F2, kVK_F3, kVK_F4, kVK_F5, kVK_F6, kVK_F7, kVK_F8, kVK_F9, kVK_F10]
            tap(f[usage - 0x1E]); return true
        case 0x2D: tap(kVK_F11); return true
        case 0x2E: tap(kVK_F12); return true
        case 0x09: // Globe+F: toggle full screen
            post(vk: kVK_ANSI_F, flags: [.maskControl, .maskCommand]); return true
        case 0x08: // Globe+E: Emoji & Symbols
            post(vk: kVK_Space, flags: [.maskControl, .maskCommand]); return true
        default:
            // Globe+A (Dock), Globe+C (Control Center), Globe+N (Notifications), Globe+Q (Quick Note), Globe+D (Dictation)...
            if let vk = InputInjector.hidToVK[usage] {
                let flags = cgFlags(mods)
                post(vk: vk, flags: flags)
                return true
            }
            return nil
        }
    }

    /// Tap the Globe / fn key on its own.
    func globeTap() {
        for down in [true, false] {
            if let e = CGEvent(keyboardEventSource: src, virtualKey: CGKeyCode(kVK_Function), keyDown: down) {
                e.type = .flagsChanged
                e.flags = down ? cgFlags(heldMods).union(.maskSecondaryFn) : cgFlags(heldMods)
                e.post(tap: .cghidEventTap)
            }
            usleep(30_000)
        }
    }

    /// Type arbitrary text, layout-independent.
    func typeText(_ text: String) {
        let utf16 = Array(text.utf16)
        var i = 0
        while i < utf16.count {
            let chunk = Array(utf16[i..<min(i + 16, utf16.count)])
            for down in [true, false] {
                guard let e = CGEvent(keyboardEventSource: src, virtualKey: 0, keyDown: down) else { continue }
                e.flags = []
                chunk.withUnsafeBufferPointer { e.keyboardSetUnicodeString(stringLength: chunk.count, unicodeString: $0.baseAddress) }
                e.post(tap: .cghidEventTap)
            }
            i += 16
            if utf16.count > 16 { usleep(2000) }
        }
    }

    // MARK: Mouse

    var cursorLocation: CGPoint { CGEvent(source: nil)?.location ?? .zero }

    private func clampToScreens(_ p: CGPoint) -> CGPoint {
        var count: UInt32 = 0
        var id: CGDirectDisplayID = 0
        if CGGetDisplaysWithPoint(p, 1, &id, &count) == .success, count > 0 { return p }
        // Clamp into the display that contains the current cursor.
        let cur = cursorLocation
        var curID: CGDirectDisplayID = CGMainDisplayID()
        CGGetDisplaysWithPoint(cur, 1, &curID, &count)
        let b = CGDisplayBounds(curID)
        return CGPoint(x: min(max(p.x, b.minX), b.maxX - 1), y: min(max(p.y, b.minY), b.maxY - 1))
    }

    func moveMouse(dx: Double, dy: Double) {
        let cur = cursorLocation
        let target = clampToScreens(CGPoint(x: cur.x + dx, y: cur.y + dy))
        moveMouse(to: target, dx: dx, dy: dy)
    }

    func moveMouse(to target: CGPoint, dx: Double = 0, dy: Double = 0) {
        let type: CGEventType
        let button: CGMouseButton
        if buttonsDown.contains(0) { type = .leftMouseDragged; button = .left }
        else if buttonsDown.contains(1) { type = .rightMouseDragged; button = .right }
        else if buttonsDown.contains(2) { type = .otherMouseDragged; button = .center }
        else { type = .mouseMoved; button = .left }
        guard let e = CGEvent(mouseEventSource: src, mouseType: type, mouseCursorPosition: target, mouseButton: button) else { return }
        e.setIntegerValueField(.mouseEventDeltaX, value: Int64(dx.rounded()))
        e.setIntegerValueField(.mouseEventDeltaY, value: Int64(dy.rounded()))
        e.flags = cgFlags(heldMods)
        e.post(tap: .cghidEventTap)
    }

    func mouseButton(_ b: Int, down: Bool) {
        let pos = cursorLocation
        let types: [(CGEventType, CGEventType, CGMouseButton)] = [(.leftMouseDown, .leftMouseUp, .left), (.rightMouseDown, .rightMouseUp, .right), (.otherMouseDown, .otherMouseUp, .center)]
        guard b >= 0, b < 3 else { return }
        let t = types[b]
        if down {
            if buttonsDown.contains(b) { return }
            let now = ProcessInfo.processInfo.systemUptime
            if lastClick.button == b, now - lastClick.time < NSEvent.doubleClickInterval, hypot(pos.x - lastClick.pos.x, pos.y - lastClick.pos.y) < 6 {
                lastClick = (now, b, pos, min(lastClick.count + 1, 3))
            } else {
                lastClick = (now, b, pos, 1)
            }
            buttonsDown.insert(b)
        } else {
            if !buttonsDown.contains(b) { return }
            buttonsDown.remove(b)
        }
        guard let e = CGEvent(mouseEventSource: src, mouseType: down ? t.0 : t.1, mouseCursorPosition: pos, mouseButton: t.2) else { return }
        e.setIntegerValueField(.mouseEventClickState, value: Int64(lastClick.count))
        if b == 2 { e.setIntegerValueField(.mouseEventButtonNumber, value: 2) }
        e.flags = cgFlags(heldMods)
        e.post(tap: .cghidEventTap)
    }

    func click(_ b: Int, count: Int = 1) {
        for _ in 0..<max(1, count) { mouseButton(b, down: true); mouseButton(b, down: false) }
    }

    var isDragging: Bool { !buttonsDown.isEmpty }

    /// Scroll by "lines" (positive dy = content moves down / scroll up like a wheel).
    func scroll(dx: Double, dy: Double) {
        var x = dx, y = dy
        if heldMods.contains(.shift), x == 0 { x = y; y = 0 }   // Shift + wheel = horizontal
        guard let e = CGEvent(scrollWheelEvent2Source: src, units: .pixel, wheelCount: 2, wheel1: Int32(y.rounded()), wheel2: Int32(x.rounded()), wheel3: 0) else { return }
        e.flags = cgFlags(heldMods)
        e.post(tap: .cghidEventTap)
    }

    // MARK: Media / system keys (NX_KEYTYPE_*)
    enum Media: Int32 {
        case volUp = 0, volDown = 1, brightUp = 2, brightDown = 3, mute = 7, play = 16, next = 17, prev = 18, illumUp = 21, illumDown = 22
    }

    func media(_ key: Media) {
        for down in [true, false] {
            let flags = NSEvent.ModifierFlags(rawValue: down ? 0xA00 : 0xB00)
            let data1 = Int((key.rawValue << 16) | ((down ? 0xA : 0xB) << 8))
            let ev = NSEvent.otherEvent(with: .systemDefined, location: .zero, modifierFlags: flags, timestamp: 0,
                                        windowNumber: 0, context: nil, subtype: 8, data1: data1, data2: -1)
            ev?.cgEvent?.post(tap: .cghidEventTap)
        }
    }

    /// Safety: release everything (on disconnect).
    func releaseAll() {
        for b in buttonsDown { mouseButton(b, down: false) }
        buttonsDown.removeAll()
        setHeldModifiers([])
    }
}
