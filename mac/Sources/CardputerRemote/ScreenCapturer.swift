import Foundation
import ScreenCaptureKit
import CoreMedia
import CoreVideo
import AppKit

/// Geometry of the display currently being captured.
struct DisplayInfo {
    var id: CGDirectDisplayID
    var name: String
    var boundsPoints: CGRect      // global coordinates, top-left origin
    var pixelWidth: Int           // size of captured frames
    var pixelHeight: Int
    var scale: CGFloat { CGFloat(pixelWidth) / max(1, boundsPoints.width) }

    /// Convert a global point (top-left origin) into captured-frame pixel coordinates.
    func toPixels(_ p: CGPoint) -> CGPoint {
        CGPoint(x: (p.x - boundsPoints.minX) * scale, y: (p.y - boundsPoints.minY) * scale)
    }
    func toPixels(_ r: CGRect) -> CGRect {
        let o = toPixels(r.origin)
        return CGRect(x: o.x, y: o.y, width: r.width * scale, height: r.height * scale)
    }
    func toGlobal(_ p: CGPoint) -> CGPoint {
        CGPoint(x: boundsPoints.minX + p.x / scale, y: boundsPoints.minY + p.y / scale)
    }
}

/// Continuous capture of one display with ScreenCaptureKit; keeps only the latest frame.
final class ScreenCapturer: NSObject, SCStreamOutput, SCStreamDelegate {
    private var stream: SCStream?
    private let lock = NSLock()
    private var latest: CVPixelBuffer?
    private var _display: DisplayInfo?
    private let outputQueue = DispatchQueue(label: "capture.output", qos: .userInteractive)
    private(set) var isRunning = false
    var onError: ((String) -> Void)?

    var display: DisplayInfo? { lock.lock(); defer { lock.unlock() }; return _display }

    func latestFrame() -> CVPixelBuffer? {
        lock.lock(); defer { lock.unlock() }
        return latest
    }

    static func displayList() -> [CGDirectDisplayID] {
        var count: UInt32 = 0
        CGGetActiveDisplayList(0, nil, &count)
        var ids = [CGDirectDisplayID](repeating: 0, count: Int(count))
        CGGetActiveDisplayList(count, &ids, &count)
        // Main display first, then left-to-right.
        return ids.sorted { a, b in
            if CGDisplayIsMain(a) != 0 { return true }
            if CGDisplayIsMain(b) != 0 { return false }
            return CGDisplayBounds(a).minX < CGDisplayBounds(b).minX
        }
    }

    static func displayName(_ id: CGDirectDisplayID) -> String {
        for screen in NSScreen.screens {
            if let n = screen.deviceDescription[NSDeviceDescriptionKey("NSScreenNumber")] as? NSNumber, n.uint32Value == id {
                return screen.localizedName
            }
        }
        return CGDisplayIsBuiltin(id) != 0 ? "Built-in Display" : "Display \(id)"
    }

    func start(displayID: CGDirectDisplayID, fps: Int) async throws {
        await stop()
        let content = try await SCShareableContent.excludingDesktopWindows(false, onScreenWindowsOnly: true)
        guard let scDisplay = content.displays.first(where: { $0.displayID == displayID }) ?? content.displays.first else {
            throw NSError(domain: "Capture", code: 1, userInfo: [NSLocalizedDescriptionKey: "No display available"])
        }
        let id = scDisplay.displayID
        let bounds = CGDisplayBounds(id)
        var pw = Int(CGDisplayCopyDisplayMode(id)?.pixelWidth ?? Int(bounds.width))
        var ph = Int(CGDisplayCopyDisplayMode(id)?.pixelHeight ?? Int(bounds.height))
        // Cap huge displays to keep CPU/GPU use reasonable (still far above 240x135).
        let maxW = 3840
        if pw > maxW { ph = ph * maxW / pw; pw = maxW }

        let config = SCStreamConfiguration()
        config.width = pw
        config.height = ph
        config.minimumFrameInterval = CMTime(value: 1, timescale: CMTimeScale(max(5, min(60, fps))))
        config.queueDepth = 4
        config.showsCursor = false          // we draw our own, high-visibility cursor
        config.pixelFormat = kCVPixelFormatType_32BGRA
        config.colorSpaceName = CGColorSpace.sRGB

        let filter = SCContentFilter(display: scDisplay, excludingWindows: [])
        let s = SCStream(filter: filter, configuration: config, delegate: self)
        try s.addStreamOutput(self, type: .screen, sampleHandlerQueue: outputQueue)
        try await s.startCapture()

        let info = DisplayInfo(id: id, name: ScreenCapturer.displayName(id), boundsPoints: bounds, pixelWidth: pw, pixelHeight: ph)
        lock.withLock {
            stream = s
            latest = nil
            _display = info
            isRunning = true
        }
    }

    func stop() async {
        let s: SCStream? = lock.withLock {
            let s = stream
            stream = nil
            latest = nil
            isRunning = false
            return s
        }
        if let s { try? await s.stopCapture() }
    }

    /// Refresh display bounds (e.g. after resolution / arrangement changes).
    func refreshGeometry() {
        lock.lock(); defer { lock.unlock() }
        guard var d = _display else { return }
        d.boundsPoints = CGDisplayBounds(d.id)
        _display = d
    }

    func stream(_ stream: SCStream, didOutputSampleBuffer sampleBuffer: CMSampleBuffer, of type: SCStreamOutputType) {
        guard type == .screen, sampleBuffer.isValid else { return }
        guard let attachments = CMSampleBufferGetSampleAttachmentsArray(sampleBuffer, createIfNecessary: false) as? [[SCStreamFrameInfo: Any]],
              let statusRaw = attachments.first?[.status] as? Int,
              let status = SCFrameStatus(rawValue: statusRaw), status == .complete,
              let pb = sampleBuffer.imageBuffer else { return }
        lock.lock(); latest = pb; lock.unlock()
    }

    func stream(_ stream: SCStream, didStopWithError error: Error) {
        lock.lock(); isRunning = false; self.stream = nil; lock.unlock()
        onError?(error.localizedDescription)
    }
}

/// Frontmost window & text caret lookup helpers.
enum FocusTracker {
    /// Bounds (global points, top-left origin) of the frontmost app's main on-screen window.
    static func frontWindowBounds() -> CGRect? {
        guard let app = NSWorkspace.shared.frontmostApplication else { return nil }
        let pid = app.processIdentifier
        guard let list = CGWindowListCopyWindowInfo([.optionOnScreenOnly, .excludeDesktopElements], kCGNullWindowID) as? [[String: Any]] else { return nil }
        for w in list {
            guard (w[kCGWindowOwnerPID as String] as? Int32) == pid,
                  (w[kCGWindowLayer as String] as? Int) == 0,
                  let b = w[kCGWindowBounds as String] as? [String: CGFloat],
                  let r = CGRect(dictionaryRepresentation: b as CFDictionary),
                  r.width > 80, r.height > 60 else { continue }
            return r
        }
        return nil
    }

    /// Bounds of the text caret / selection in the focused UI element (needs Accessibility permission).
    static func caretBounds() -> CGRect? {
        let system = AXUIElementCreateSystemWide()
        AXUIElementSetMessagingTimeout(system, 0.08)
        var focused: CFTypeRef?
        guard AXUIElementCopyAttributeValue(system, kAXFocusedUIElementAttribute as CFString, &focused) == .success,
              let f = focused, CFGetTypeID(f) == AXUIElementGetTypeID() else { return nil }
        let el = f as! AXUIElement
        AXUIElementSetMessagingTimeout(el, 0.08)
        var rangeVal: CFTypeRef?
        if AXUIElementCopyAttributeValue(el, kAXSelectedTextRangeAttribute as CFString, &rangeVal) == .success, let rv = rangeVal {
            var boundsVal: CFTypeRef?
            if AXUIElementCopyParameterizedAttributeValue(el, kAXBoundsForRangeParameterizedAttribute as CFString, rv, &boundsVal) == .success,
               let bv = boundsVal, CFGetTypeID(bv) == AXValueGetTypeID() {
                var rect = CGRect.zero
                if AXValueGetValue(bv as! AXValue, .cgRect, &rect), rect.width < 4000, rect.height > 0 {
                    return CGRect(x: rect.minX, y: rect.minY, width: max(2, rect.width), height: rect.height)
                }
            }
        }
        // Fall back to the focused element's frame (e.g. a button or list row).
        var posVal: CFTypeRef?, sizeVal: CFTypeRef?
        if AXUIElementCopyAttributeValue(el, kAXPositionAttribute as CFString, &posVal) == .success,
           AXUIElementCopyAttributeValue(el, kAXSizeAttribute as CFString, &sizeVal) == .success,
           let pv = posVal, let sv = sizeVal {
            var p = CGPoint.zero, s = CGSize.zero
            AXValueGetValue(pv as! AXValue, .cgPoint, &p)
            AXValueGetValue(sv as! AXValue, .cgSize, &s)
            if s.width > 0, s.width < 1200, s.height < 600 { return CGRect(origin: p, size: s) }
        }
        return nil
    }
}
