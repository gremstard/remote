import Foundation
import CoreVideo
import CoreGraphics
import AppKit

/// Offline check of the render + JPEG pipeline (`CardputerRemote --render-test <dir>`).
enum SelfTest {
    static func makeFrame() -> CVPixelBuffer? {
        let w = 2880, h = 1800
        var pbOut: CVPixelBuffer?
        CVPixelBufferCreate(nil, w, h, kCVPixelFormatType_32BGRA, [kCVPixelBufferCGImageCompatibilityKey: true, kCVPixelBufferCGBitmapContextCompatibilityKey: true] as CFDictionary, &pbOut)
        guard let pb = pbOut else { return nil }
        CVPixelBufferLockBaseAddress(pb, [])
        let ctx = CGContext(data: CVPixelBufferGetBaseAddress(pb), width: w, height: h, bitsPerComponent: 8, bytesPerRow: CVPixelBufferGetBytesPerRow(pb),
                            space: CGColorSpace(name: CGColorSpace.sRGB)!, bitmapInfo: CGImageAlphaInfo.premultipliedFirst.rawValue | CGBitmapInfo.byteOrder32Little.rawValue)!
        ctx.setFillColor(CGColor(red: 0.95, green: 0.95, blue: 0.97, alpha: 1)); ctx.fill(CGRect(x: 0, y: 0, width: w, height: h))
        ctx.setFillColor(CGColor(red: 0.2, green: 0.4, blue: 0.9, alpha: 1)); ctx.fill(CGRect(x: 0, y: h - 80, width: w, height: 80))
        let ns = NSGraphicsContext(cgContext: ctx, flipped: false)
        NSGraphicsContext.saveGraphicsState(); NSGraphicsContext.current = ns
        for i in 0..<40 {
            ("Line \(i): The quick brown fox jumps over the lazy dog 0123456789" as NSString)
                .draw(at: NSPoint(x: 60, y: h - 160 - i * 40), withAttributes: [.font: NSFont.systemFont(ofSize: 26), .foregroundColor: NSColor.black])
        }
        NSGraphicsContext.restoreGraphicsState()
        CVPixelBufferUnlockBaseAddress(pb, [])
        return pb
    }

    static func render(outDir: String) {
        let w = 2880, h = 1800
        guard let pb = makeFrame() else { print("FAIL: no pixel buffer"); return }
        let r = FrameRenderer()
        let cases: [(String, CGRect, AspectMode, ColorMode, Int)] = [
            ("full_fit", CGRect(x: 0, y: 0, width: w, height: h), .fit, .normal, 1),
            ("full_stretch", CGRect(x: 0, y: 0, width: w, height: h), .stretch, .normal, 1),
            ("zoom4_read", CGRect(x: 40, y: 60, width: 720, height: 405), .fill, .normal, 1),
            ("zoom4_dark", CGRect(x: 40, y: 60, width: 720, height: 405), .fill, .invertGray, 2),
            ("zoom24", CGRect(x: 60, y: 140, width: 120, height: 67.5), .fill, .highContrast, 0),
        ]
        var ok = true
        for (name, region, asp, col, sh) in cases {
            let req = RenderRequest(region: region, aspect: asp, color: col, sharpen: sh, cursor: CGPoint(x: region.midX, y: region.midY),
                                    cursorSize: 13, caret: nil, dragging: false)
            let t0 = Date()
            guard let img = r.render(pb, req), let jpg = r.encodeJPEG(img, quality: 70) else { print("FAIL \(name)"); ok = false; continue }
            let ms = Date().timeIntervalSince(t0) * 1000
            let b = [UInt8](jpg)
            var markers: [String] = []
            var i = 2
            while i + 4 < b.count, b[i] == 0xFF {
                markers.append(String(format: "%02X", b[i + 1]))
                if b[i + 1] == 0xDA { break }
                i += 2 + (Int(b[i + 2]) << 8 | Int(b[i + 3]))
            }
            let baseline = markers.contains("C0") && !markers.contains("C2")
            let hasAPPn = markers.contains { ["E1", "E2", "EE", "FE"].contains($0) }
            if !baseline || hasAPPn || img.width != 240 || img.height != 135 { ok = false }
            print(String(format: "%-13@ %3dx%3d  %6d bytes  %5.1f ms  baseline=%@ appN=%@ markers=%@", name, img.width, img.height, jpg.count, ms,
                         baseline ? "yes" : "NO", hasAPPn ? "YES" : "no", markers.joined(separator: ",")))
            try? jpg.write(to: URL(fileURLWithPath: outDir).appendingPathComponent("\(name).jpg"))
        }
        print(ok ? "RENDER TEST PASSED" : "RENDER TEST FAILED")
    }
}
