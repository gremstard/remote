import Foundation
import CoreImage
import CoreImage.CIFilterBuiltins
import CoreGraphics
import ImageIO
import UniformTypeIdentifiers

enum ColorMode: Int, CaseIterable {
    case normal, grayscale, highContrast, invert, invertGray, warm
    var label: String {
        switch self {
        case .normal: return "NORMAL"
        case .grayscale: return "GRAYSCALE"
        case .highContrast: return "HI-CONTRAST"
        case .invert: return "INVERT"
        case .invertGray: return "DARK READER"
        case .warm: return "NIGHT (WARM)"
        }
    }
}

enum AspectMode: Int, CaseIterable {
    case fit, fill, stretch
    var label: String {
        switch self {
        case .fit: return "FIT (letterbox)"
        case .fill: return "FILL (crop)"
        case .stretch: return "STRETCH"
        }
    }
}

struct RenderRequest {
    var region: CGRect            // captured-frame pixels, top-left origin
    var aspect: AspectMode
    var color: ColorMode
    var sharpen: Int              // 0 off, 1 normal, 2 high
    var cursor: CGPoint?          // captured-frame pixels
    var cursorSize: CGFloat       // output pixels
    var caret: CGRect?            // captured-frame pixels
    var dragging: Bool
}

/// Crops / scales / filters a captured frame down to the Cardputer's 240x135 panel and JPEG-encodes it.
final class FrameRenderer {
    let outW = Proto.outW, outH = Proto.outH
    private let ci = CIContext(options: [
        .workingColorSpace: CGColorSpace(name: CGColorSpace.sRGB)!,
        .outputColorSpace: CGColorSpace(name: CGColorSpace.sRGB)!,
        .cacheIntermediates: false,
        .priorityRequestLow: false,
    ])
    private let sRGB = CGColorSpace(name: CGColorSpace.sRGB)!

    func render(_ pb: CVPixelBuffer, _ req: RenderRequest) -> CGImage? {
        let src = CIImage(cvPixelBuffer: pb)
        let H = src.extent.height
        var region = req.region.integral.intersection(src.extent.applying(.identity))
        if region.width < 4 || region.height < 4 { region = src.extent }

        // Destination rect inside the 240x135 canvas.
        var dest = CGRect(x: 0, y: 0, width: outW, height: outH)
        if req.aspect == .fit {
            let s = min(CGFloat(outW) / region.width, CGFloat(outH) / region.height)
            let w = (region.width * s).rounded(), h = (region.height * s).rounded()
            dest = CGRect(x: ((CGFloat(outW) - w) / 2).rounded(), y: ((CGFloat(outH) - h) / 2).rounded(), width: w, height: h)
        }
        let sx = dest.width / region.width, sy = dest.height / region.height

        // CoreImage uses a bottom-left origin.
        let ciRect = CGRect(x: region.minX, y: H - region.maxY, width: region.width, height: region.height)
        var img = src.cropped(to: ciRect).transformed(by: CGAffineTransform(translationX: -ciRect.minX, y: -ciRect.minY))

        if sx < 1 || sy < 1 {
            let f = CIFilter.lanczosScaleTransform()
            f.inputImage = img
            f.scale = Float(sy)
            f.aspectRatio = Float(sx / sy)
            img = f.outputImage ?? img
        } else {
            // Upscaling (deep zoom): keep pixels crisp-ish with bilinear.
            img = img.samplingLinear().transformed(by: CGAffineTransform(scaleX: sx, y: sy))
        }
        img = img.cropped(to: CGRect(x: 0, y: 0, width: dest.width, height: dest.height))

        switch req.color {
        case .normal: break
        case .grayscale:
            img = img.applyingFilter("CIColorControls", parameters: [kCIInputSaturationKey: 0])
        case .highContrast:
            img = img.applyingFilter("CIColorControls", parameters: [kCIInputSaturationKey: 0, kCIInputContrastKey: 1.9, kCIInputBrightnessKey: 0.02])
        case .invert:
            img = img.applyingFilter("CIColorInvert")
        case .invertGray:
            img = img.applyingFilter("CIColorControls", parameters: [kCIInputSaturationKey: 0, kCIInputContrastKey: 1.35]).applyingFilter("CIColorInvert")
        case .warm:
            img = img.applyingFilter("CITemperatureAndTint", parameters: ["inputNeutral": CIVector(x: 6500, y: 0), "inputTargetNeutral": CIVector(x: 3400, y: 0)])
                .applyingFilter("CIColorControls", parameters: [kCIInputBrightnessKey: -0.06])
        }

        if req.sharpen > 0 {
            let f = CIFilter.unsharpMask()
            f.inputImage = img
            f.radius = 1.0
            f.intensity = req.sharpen == 1 ? 0.45 : 1.0
            img = (f.outputImage ?? img).cropped(to: img.extent)
        }

        guard let small = ci.createCGImage(img, from: CGRect(x: 0, y: 0, width: dest.width, height: dest.height), format: .RGBA8, colorSpace: sRGB) else { return nil }
        guard let ctx = CGContext(data: nil, width: outW, height: outH, bitsPerComponent: 8, bytesPerRow: outW * 4, space: sRGB,
                                  bitmapInfo: CGImageAlphaInfo.noneSkipLast.rawValue) else { return nil }
        ctx.setFillColor(CGColor(gray: 0, alpha: 1))
        ctx.fill(CGRect(x: 0, y: 0, width: outW, height: outH))
        // CGContext is bottom-left origin; dest is top-left.
        ctx.interpolationQuality = .none
        ctx.draw(small, in: CGRect(x: dest.minX, y: CGFloat(outH) - dest.maxY, width: dest.width, height: dest.height))

        func map(_ p: CGPoint) -> CGPoint {
            CGPoint(x: dest.minX + (p.x - region.minX) * sx, y: CGFloat(outH) - (dest.minY + (p.y - region.minY) * sy))
        }

        if let caret = req.caret {
            let a = map(CGPoint(x: caret.minX, y: caret.minY)), b = map(CGPoint(x: caret.maxX, y: caret.maxY))
            let r = CGRect(x: min(a.x, b.x) - 1, y: min(a.y, b.y) - 1, width: max(2, abs(b.x - a.x) + 2), height: max(3, abs(b.y - a.y) + 2))
            if r.intersects(CGRect(x: 0, y: 0, width: outW, height: outH)) {
                ctx.setStrokeColor(CGColor(red: 1, green: 0.85, blue: 0, alpha: 0.9))
                ctx.setLineWidth(1)
                ctx.stroke(r)
            }
        }

        if let c = req.cursor {
            let p = map(c)
            if p.x > -20, p.x < CGFloat(outW) + 20, p.y > -20, p.y < CGFloat(outH) + 20 {
                drawCursor(ctx, at: p, size: req.cursorSize, dragging: req.dragging)
            }
        }
        return ctx.makeImage()
    }

    private func drawCursor(_ ctx: CGContext, at p: CGPoint, size: CGFloat, dragging: Bool) {
        // Classic arrow, tip at p, pointing up-left (y grows downward in screen space -> negative here).
        let s = size / 14.0
        let pts: [CGPoint] = [(0, 0), (0, 14), (3.5, 10.5), (6, 16), (8.5, 15), (6, 9.5), (10.5, 9.5)].map { CGPoint(x: p.x + $0.0 * s, y: p.y - $0.1 * s) }
        ctx.saveGState()
        ctx.setLineJoin(.round)
        ctx.beginPath()
        ctx.addLines(between: pts)
        ctx.closePath()
        ctx.setFillColor(dragging ? CGColor(red: 1, green: 0.35, blue: 0.3, alpha: 1) : CGColor(gray: 1, alpha: 1))
        ctx.setStrokeColor(CGColor(gray: 0, alpha: 1))
        ctx.setLineWidth(max(1, s * 1.3))
        ctx.drawPath(using: .fillStroke)
        ctx.restoreGState()
    }

    /// Baseline JPEG without APPn/COM segments (TJpgDec on the ESP32 wants it lean).
    func encodeJPEG(_ image: CGImage, quality: Int) -> Data? {
        let data = NSMutableData()
        guard let dest = CGImageDestinationCreateWithData(data, UTType.jpeg.identifier as CFString, 1, nil) else { return nil }
        let props: [CFString: Any] = [
            kCGImageDestinationLossyCompressionQuality: Double(max(10, min(95, quality))) / 100.0,
            kCGImagePropertyJFIFDictionary: [kCGImagePropertyJFIFIsProgressive: false],
        ]
        CGImageDestinationAddImage(dest, image, props as CFDictionary)
        guard CGImageDestinationFinalize(dest) else { return nil }
        return FrameRenderer.stripMetadata(data as Data)
    }

    static func stripMetadata(_ jpg: Data) -> Data {
        let b = [UInt8](jpg)
        guard b.count > 4, b[0] == 0xFF, b[1] == 0xD8 else { return jpg }
        var out: [UInt8] = [0xFF, 0xD8]
        out.reserveCapacity(b.count)
        var i = 2
        while i + 4 <= b.count {
            guard b[i] == 0xFF else { break }
            let marker = b[i + 1]
            if marker == 0xDA { break } // start of scan: copy the rest verbatim
            let len = Int(b[i + 2]) << 8 | Int(b[i + 3])
            let isJunk = (marker >= 0xE1 && marker <= 0xEF) || marker == 0xFE
            if !isJunk { out.append(contentsOf: b[i..<min(b.count, i + 2 + len)]) }
            i += 2 + len
        }
        if i < b.count { out.append(contentsOf: b[i...]) }
        return Data(out)
    }

    /// Full-resolution PNG of the current frame (for the "screenshot" command).
    func pngData(_ pb: CVPixelBuffer) -> Data? {
        let img = CIImage(cvPixelBuffer: pb)
        return ci.pngRepresentation(of: img, format: .RGBA8, colorSpace: sRGB)
    }
}
