import AppKit
import ClaudeMirrorCore
import SwiftUI

extension NSColor {
    convenience init(rgb: UInt32, alpha: CGFloat = 1) {
        self.init(srgbRed: CGFloat((rgb >> 16) & 0xFF) / 255, green: CGFloat((rgb >> 8) & 0xFF) / 255,
                  blue: CGFloat(rgb & 0xFF) / 255, alpha: alpha)
    }

    /// A color that resolves per appearance, so views and charts follow light/dark without being rebuilt.
    static func adaptive(light: NSColor, dark: NSColor) -> NSColor {
        NSColor(name: nil) { appearance in
            appearance.bestMatch(from: [.darkAqua, .aqua]) == .darkAqua ? dark : light
        }
    }
}

extension Color {
    static func adaptive(light: UInt32, dark: UInt32, lightAlpha: CGFloat = 1, darkAlpha: CGFloat = 1) -> Color {
        Color(nsColor: .adaptive(light: NSColor(rgb: light, alpha: lightAlpha), dark: NSColor(rgb: dark, alpha: darkAlpha)))
    }
}

/// One status hue in three strengths: `solid` for bars, `tint` for a pill background over a card,
/// and `text` for the label on that tint (4.5:1 or better on it).
struct StatusColors {
    var solid: Color
    var tint: Color
    var text: Color

    /// Dark surfaces need a stronger tint than light ones for the pill to read as a shape.
    init(lightSolid: UInt32, lightText: UInt32, darkSolid: UInt32, darkText: UInt32) {
        solid = .adaptive(light: lightSolid, dark: darkSolid)
        tint = .adaptive(light: lightSolid, dark: darkSolid, lightAlpha: 0x29 / 255.0, darkAlpha: 0x38 / 255.0)
        text = .adaptive(light: lightText, dark: darkText)
    }
}

/// Limit states (green/amber/red) plus the neutral info and unknown badges.
enum Status {
    static let ok = StatusColors(lightSolid: 0x1B7F4D, lightText: 0x0E6B3C, darkSolid: 0x4CC38A, darkText: 0x6FD8A4)
    static let warning = StatusColors(lightSolid: 0xB48200, lightText: 0x7A5200, darkSolid: 0xF5A623, darkText: 0xFFC35C)
    static let high = StatusColors(lightSolid: 0xC42B1C, lightText: 0xA3221A, darkSolid: 0xFF6B5E, darkText: 0xFF9A90)
    static let info = StatusColors(lightSolid: 0x2B6CB0, lightText: 0x1D5694, darkSolid: 0x5AA9F5, darkText: 0x8CC4FF)
    static let unknown = StatusColors(lightSolid: 0x6E6E6E, lightText: 0x454545, darkSolid: 0x8A8A8A, darkText: 0xCFCFCF)

    static func colors(_ state: UsagePressureState) -> StatusColors {
        switch state {
        case .high: return high
        case .warning: return warning
        case .ok: return ok
        case .unknown: return unknown
        }
    }

    static func colors(_ impact: InsightImpact) -> StatusColors {
        switch impact {
        case .high: return high
        case .medium: return warning
        case .low: return info
        case .info: return unknown
        }
    }

    /// Fixed (appearance-independent) bar colors for the Dock icon and menu bar meter: green < 70%, amber < 90%, red beyond.
    static func meterColor(_ state: UsagePressureState) -> NSColor {
        switch state {
        case .high: return NSColor(rgb: 0xFF6B5E)
        case .warning: return NSColor(rgb: 0xF5A623)
        case .ok: return NSColor(rgb: 0x4CC38A)
        case .unknown: return NSColor(rgb: 0x8A8A8A)
        }
    }
}

/// The validated reference chart palette: eight categorical slots (blue, orange, aqua, amber, pink,
/// green, violet, red) per appearance, plus muted, text and grid colors.
enum ChartColors {
    private static let lightSlots: [UInt32] = [0x2A78D6, 0xEB6834, 0x1BAF7A, 0xEDA100, 0xE87BA4, 0x008300, 0x4A3AA7, 0xE34948]
    private static let darkSlots: [UInt32] = [0x3987E5, 0xD95926, 0x199E70, 0xC98500, 0xD55181, 0x008300, 0x9085E9, 0xE66767]

    static let muted = Color.adaptive(light: 0xB8B7B2, dark: 0x6B6A66)
    static let text = Color.adaptive(light: 0x52514E, dark: 0xC3C2B7)
    static let grid = Color.adaptive(light: 0xE5E4E0, dark: 0x3A3A37)

    /// The eight slots reordered by a color theme; the first is the lead series, the second the one set against it.
    static func categorical(_ theme: AppColorTheme) -> [Color] {
        ColorThemes.definition(theme).chartSlots.map { Color.adaptive(light: lightSlots[$0], dark: darkSlots[$0]) }
    }
}

/// A color theme: an accent plus an order of the eight reference chart slots. The first three are the
/// theme's chart colors; each order keeps neighboring slots distinguishable in both appearances.
struct ColorThemeDefinition {
    var id: AppColorTheme
    var name: String
    var description: String
    var chartSlots: [Int]
    /// Accent fill (light appearance) and its lighter dark-appearance shade; nil follows the macOS accent color.
    var accent: (light: UInt32, dark: UInt32)?
}

enum ColorThemes {
    static let all: [ColorThemeDefinition] = [
        .init(id: .default, name: "macOS default", description: "your macOS accent color with blue, orange and teal charts",
              chartSlots: [0, 1, 2, 3, 4, 5, 6, 7], accent: nil),
        .init(id: .claude, name: "Claude", description: "Claude orange accent with orange, blue and teal charts",
              chartSlots: [1, 0, 2, 3, 4, 5, 6, 7], accent: (0xB5573A, 0xF0A58A)),
        .init(id: .ocean, name: "Ocean", description: "blue accent with blue, teal and amber charts",
              chartSlots: [0, 2, 3, 4, 5, 7, 6, 1], accent: (0x1F62B5, 0x7DB2F0)),
        .init(id: .forest, name: "Forest", description: "teal accent with teal, amber and violet charts",
              chartSlots: [2, 3, 6, 1, 0, 4, 5, 7], accent: (0x0B736C, 0x4FC4BA)),
        .init(id: .twilight, name: "Twilight", description: "violet accent with violet, teal and amber charts",
              chartSlots: [6, 2, 3, 4, 5, 7, 0, 1], accent: (0x5F33C2, 0xAB8DF0)),
        .init(id: .rose, name: "Rose", description: "rose accent with pink, blue and amber charts",
              chartSlots: [4, 0, 3, 2, 1, 6, 5, 7], accent: (0xA32C69, 0xE586B4)),
    ]

    static func definition(_ id: AppColorTheme) -> ColorThemeDefinition { all.first { $0.id == id } ?? all[0] }

    static func accent(_ id: AppColorTheme) -> Color {
        guard let a = definition(id).accent else { return Color(nsColor: .controlAccentColor) }
        return .adaptive(light: a.light, dark: a.dark)
    }
}

/// The chart colors for the current color theme, handed down the view tree.
struct Palette {
    var categorical: [Color]

    var lead: Color { categorical[0] }
    var second: Color { categorical[1] }
    var third: Color { categorical[2] }
    var muted: Color { ChartColors.muted }

    static func forTheme(_ theme: AppColorTheme) -> Palette { Palette(categorical: ChartColors.categorical(theme)) }
}

private struct PaletteKey: EnvironmentKey {
    static let defaultValue = Palette.forTheme(.default)
}

extension EnvironmentValues {
    var palette: Palette {
        get { self[PaletteKey.self] }
        set { self[PaletteKey.self] = newValue }
    }
}

/// "At a glance" tile hues: one per metric, translucent tints so the tiles read in both appearances.
struct GlanceHue {
    var solid: Color
    var tint: Color
    var edge: Color

    init(light: UInt32, dark: UInt32) {
        solid = .adaptive(light: light, dark: dark)
        tint = .adaptive(light: light, dark: dark, lightAlpha: 0x1F / 255.0, darkAlpha: 0x26 / 255.0)
        edge = .adaptive(light: light, dark: dark, lightAlpha: 0x4D / 255.0, darkAlpha: 0x59 / 255.0)
    }

    static let blue = GlanceHue(light: 0x1F6FD6, dark: 0x4C8DF0)
    static let violet = GlanceHue(light: 0x7646E0, dark: 0x9B72F8)
    static let teal = GlanceHue(light: 0x0E8A82, dark: 0x1FB5AA)
    static let green = GlanceHue(light: 0x1F8A3F, dark: 0x3BB560)
    static let orange = GlanceHue(light: 0xC2620F, dark: 0xF2994A)
    static let pink = GlanceHue(light: 0xC23A80, dark: 0xE6629F)
    static let red = GlanceHue(light: 0xC93035, dark: 0xF0595E)
    static let amber = GlanceHue(light: 0x9C7300, dark: 0xE0AE10)
}

extension AppThemePreference {
    /// Applied app-wide, so the main window, the menu bar panel and Settings all follow it.
    var appearance: NSAppearance? {
        switch self {
        case .system: return nil
        case .light: return NSAppearance(named: .aqua)
        case .dark: return NSAppearance(named: .darkAqua)
        }
    }

    var label: String {
        switch self {
        case .system: return "Use macOS setting"
        case .light: return "Light"
        case .dark: return "Dark"
        }
    }
}
