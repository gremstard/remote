// Generates an .iconset for the app (a stylised Cardputer: screen above a keyboard).
import AppKit

let outDir = CommandLine.arguments.count > 1 ? CommandLine.arguments[1] : "AppIcon.iconset"
try? FileManager.default.createDirectory(atPath: outDir, withIntermediateDirectories: true)

func draw(_ size: Int) -> Data {
    let s = CGFloat(size)
    let rep = NSBitmapImageRep(bitmapDataPlanes: nil, pixelsWide: size, pixelsHigh: size, bitsPerSample: 8, samplesPerPixel: 4,
                               hasAlpha: true, isPlanar: false, colorSpaceName: .deviceRGB, bytesPerRow: 0, bitsPerPixel: 0)!
    NSGraphicsContext.saveGraphicsState()
    NSGraphicsContext.current = NSGraphicsContext(bitmapImageRep: rep)
    let body = NSRect(x: s * 0.1, y: s * 0.14, width: s * 0.8, height: s * 0.72)
    let grad = NSGradient(starting: NSColor(calibratedRed: 1.0, green: 0.55, blue: 0.15, alpha: 1), ending: NSColor(calibratedRed: 0.93, green: 0.33, blue: 0.10, alpha: 1))!
    grad.draw(in: NSBezierPath(roundedRect: body, xRadius: s * 0.12, yRadius: s * 0.12), angle: -90)
    // screen
    let screen = NSRect(x: s * 0.2, y: s * 0.5, width: s * 0.6, height: s * 0.28)
    NSColor(calibratedWhite: 0.08, alpha: 1).setFill()
    NSBezierPath(roundedRect: screen, xRadius: s * 0.03, yRadius: s * 0.03).fill()
    NSColor(calibratedRed: 0.3, green: 0.85, blue: 1, alpha: 1).setFill()
    let wifi = NSBezierPath()
    wifi.appendArc(withCenter: NSPoint(x: s * 0.5, y: s * 0.55), radius: s * 0.13, startAngle: 50, endAngle: 130)
    wifi.lineWidth = s * 0.025
    NSColor(calibratedRed: 0.3, green: 0.85, blue: 1, alpha: 1).setStroke()
    wifi.stroke()
    let wifi2 = NSBezierPath()
    wifi2.appendArc(withCenter: NSPoint(x: s * 0.5, y: s * 0.55), radius: s * 0.07, startAngle: 50, endAngle: 130)
    wifi2.lineWidth = s * 0.025
    wifi2.stroke()
    NSBezierPath(ovalIn: NSRect(x: s * 0.485, y: s * 0.535, width: s * 0.03, height: s * 0.03)).fill()
    // keys
    NSColor(calibratedWhite: 1, alpha: 0.9).setFill()
    for row in 0..<3 {
        for col in 0..<7 {
            let k = NSRect(x: s * (0.2 + CGFloat(col) * 0.087), y: s * (0.22 + CGFloat(row) * 0.08), width: s * 0.065, height: s * 0.055)
            NSBezierPath(roundedRect: k, xRadius: s * 0.012, yRadius: s * 0.012).fill()
        }
    }
    NSGraphicsContext.restoreGraphicsState()
    return rep.representation(using: .png, properties: [:])!
}

for (name, px) in [("16x16", 16), ("16x16@2x", 32), ("32x32", 32), ("32x32@2x", 64), ("128x128", 128), ("128x128@2x", 256),
                   ("256x256", 256), ("256x256@2x", 512), ("512x512", 512), ("512x512@2x", 1024)] {
    try! draw(px).write(to: URL(fileURLWithPath: "\(outDir)/icon_\(name).png"))
}
