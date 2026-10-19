import AppKit
import ClaudeMirrorCore

/// The live usage indicator outside the window — the macOS counterpart of the Windows taskbar
/// button: the Dock icon is redrawn as a dark tile with two bars, 5h and 7d, each filled to its
/// live percent and colored on its own (green < 70%, amber < 90%, red beyond). Without limit data
/// the regular app icon is restored.
@MainActor
final class UsageIndicator {
    static let shared = UsageIndicator()

    private var lastKey: String?

    func update(_ pressure: UsagePressure?) {
        let five = pressure?.fiveHourFraction
        let seven = pressure?.weeklyFraction
        let key = five == nil && seven == nil ? nil : "\(Self.percent(five) ?? -1)|\(Self.percent(seven) ?? -1)|\(pressure!.state.rawValue)"
        guard key != lastKey else { return }
        lastKey = key
        NSApp.applicationIconImage = key == nil ? nil : Self.dockImage(five: five, seven: seven)
    }

    static func percent(_ fraction: Double?) -> Int? { fraction.map { Int(($0 * 100).rounded()) } }

    /// Dock tile: a rounded dark square with two labeled bars.
    static func dockImage(five: Double?, seven: Double?) -> NSImage {
        NSImage(size: NSSize(width: 512, height: 512), flipped: true) { rect in
            let tile = rect.insetBy(dx: 50, dy: 50)
            let background = NSBezierPath(roundedRect: tile, xRadius: 92, yRadius: 92)
            NSGradient(starting: NSColor(rgb: 0x2C2C30), ending: NSColor(rgb: 0x151517))?.draw(in: background, angle: 90)
            NSColor(white: 1, alpha: 0.12).setStroke()
            background.lineWidth = 4
            background.stroke()

            let rows = [("5h", five), ("7d", seven)].filter { $0.1 != nil }
            let rowHeight: CGFloat = 92
            let gap: CGFloat = 52
            let total = CGFloat(rows.count) * rowHeight + CGFloat(max(0, rows.count - 1)) * gap
            var y = tile.midY - total / 2
            for (label, fraction) in rows {
                drawRow(label: label, fraction: fraction ?? 0,
                        in: NSRect(x: tile.minX + 40, y: y, width: tile.width - 80, height: rowHeight), fontSize: 58)
                y += rowHeight + gap
            }
            return true
        }
    }

    /// Menu bar meter: two thin bars stacked, sized for the status item.
    static func menuBarImage(five: Double?, seven: Double?) -> NSImage {
        let size = NSSize(width: 18, height: 16)
        let image = NSImage(size: size, flipped: true) { _ in
            let rows = [five, seven].compactMap { $0 }
            let barHeight: CGFloat = 5
            var y: CGFloat = rows.count == 1 ? 5.5 : 2.5
            for fraction in rows {
                let track = NSRect(x: 0, y: y, width: size.width, height: barHeight)
                NSColor(white: 0.5, alpha: 0.35).setFill()
                NSBezierPath(roundedRect: track, xRadius: 2, yRadius: 2).fill()
                let fill = NSRect(x: 0, y: y, width: max(2, size.width * min(1, fraction)), height: barHeight)
                Status.meterColor(UsagePressure.state(forFraction: fraction)).setFill()
                NSBezierPath(roundedRect: fill, xRadius: 2, yRadius: 2).fill()
                y += barHeight + 1.5
            }
            return true
        }
        image.isTemplate = false
        return image
    }

    private static func drawRow(label: String, fraction: Double, in rect: NSRect, fontSize: CGFloat) {
        let font = NSFont.systemFont(ofSize: fontSize, weight: .bold)
        let attrs: [NSAttributedString.Key: Any] = [.font: font, .foregroundColor: NSColor(white: 1, alpha: 0.85)]
        let text = label as NSString
        let textSize = text.size(withAttributes: attrs)
        text.draw(at: NSPoint(x: rect.minX, y: rect.midY - textSize.height / 2), withAttributes: attrs)

        let barX = rect.minX + textSize.width + 26
        let track = NSRect(x: barX, y: rect.midY - rect.height * 0.3, width: rect.maxX - barX, height: rect.height * 0.6)
        let radius = track.height / 2
        NSColor(white: 1, alpha: 0.16).setFill()
        NSBezierPath(roundedRect: track, xRadius: radius, yRadius: radius).fill()
        let width = max(track.height, track.width * CGFloat(min(1, max(0, fraction))))
        Status.meterColor(UsagePressure.state(forFraction: fraction)).setFill()
        NSBezierPath(roundedRect: NSRect(x: track.minX, y: track.minY, width: width, height: track.height), xRadius: radius, yRadius: radius).fill()
    }
}
