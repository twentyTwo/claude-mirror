import ClaudeMirrorCore
import SwiftUI

/// A grouped content panel in the style of System Settings: subtle fill, hairline border.
struct Card<Content: View>: View {
    var padding: CGFloat = 16
    @ViewBuilder var content: Content

    var body: some View {
        VStack(alignment: .leading, spacing: 8) { content }
            .padding(padding)
            .frame(maxWidth: .infinity, alignment: .leading)
            .background(.background.secondary, in: RoundedRectangle(cornerRadius: 10, style: .continuous))
            .overlay(RoundedRectangle(cornerRadius: 10, style: .continuous).strokeBorder(.separator.opacity(0.6)))
    }
}

/// Small uppercase-ish caption above a card's content.
struct CardHeader: View {
    var title: String
    var systemImage: String?

    init(_ title: String, systemImage: String? = nil) {
        self.title = title
        self.systemImage = systemImage
    }

    var body: some View {
        HStack(spacing: 6) {
            if let systemImage { Image(systemName: systemImage).foregroundStyle(.secondary) }
            Text(title).font(.caption.weight(.semibold)).foregroundStyle(.secondary)
        }
    }
}

/// A capsule label tinted by a status color.
struct Pill: View {
    var text: String
    var colors: StatusColors
    var solid = false

    var body: some View {
        Text(text)
            .font(.caption.weight(.semibold))
            .padding(.horizontal, 8)
            .padding(.vertical, 2)
            .foregroundStyle(solid ? Color.white : colors.text)
            .background(solid ? colors.solid : colors.tint, in: Capsule())
    }
}

/// Secondary explanatory text.
struct Detail: View {
    var text: String

    init(_ text: String) { self.text = text }

    var body: some View {
        Text(text).font(.callout).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
    }
}

/// One "At a glance" metric: a colored badge, a label, the value and a note; details in the tooltip.
struct GlanceTile: View {
    var hue: GlanceHue
    var systemImage: String
    var label: String
    var value: String
    var note: String
    var help: String

    var body: some View {
        HStack(alignment: .top, spacing: 10) {
            Image(systemName: systemImage)
                .font(.system(size: 13, weight: .semibold))
                .foregroundStyle(.white)
                .frame(width: 30, height: 30)
                .background(hue.solid, in: Circle())
            VStack(alignment: .leading, spacing: 1) {
                Text(label).font(.caption.weight(.semibold)).foregroundStyle(.secondary)
                Text(value).font(.title2.weight(.semibold)).monospacedDigit()
                Text(note).font(.caption).foregroundStyle(.secondary).lineLimit(1).truncationMode(.tail)
            }
            Spacer(minLength: 0)
        }
        .padding(.horizontal, 14)
        .padding(.vertical, 12)
        .frame(maxWidth: .infinity, alignment: .leading)
        .background(hue.tint, in: RoundedRectangle(cornerRadius: 10, style: .continuous))
        .overlay(RoundedRectangle(cornerRadius: 10, style: .continuous).strokeBorder(hue.edge))
        .help(help)
    }
}

/// Simple KPI card: caption, big number, note.
struct KpiCard: View {
    var title: String
    var value: String
    var note: String

    var body: some View {
        Card(padding: 12) {
            Text(title).font(.caption.weight(.semibold)).foregroundStyle(.secondary)
            Text(value).font(.title.weight(.semibold)).monospacedDigit()
            Text(note).font(.caption).foregroundStyle(.secondary)
        }
    }
}

/// Bulleted or numbered lines, selectable.
struct LineList: View {
    var lines: [String]
    var numbered = false

    var body: some View {
        VStack(alignment: .leading, spacing: 4) {
            ForEach(Array(lines.enumerated()), id: \.offset) { i, line in
                HStack(alignment: .firstTextBaseline, spacing: 6) {
                    Text(numbered ? "\(i + 1)." : "•").foregroundStyle(.secondary).monospacedDigit()
                    Text(line).fixedSize(horizontal: false, vertical: true)
                }
            }
        }
        .textSelection(.enabled)
    }
}

/// A scrolling page with a readable maximum width.
struct Page<Content: View>: View {
    @ViewBuilder var content: Content

    var body: some View {
        ScrollView {
            VStack(alignment: .leading, spacing: 14) { content }
                .padding(20)
                .frame(maxWidth: 1240, alignment: .leading)
                .frame(maxWidth: .infinity, alignment: .leading)
        }
    }
}

/// Shown where a page needs data that isn't there yet.
struct EmptyNote: View {
    var text: String

    var body: some View {
        Text(text).font(.callout).foregroundStyle(.secondary).frame(maxWidth: .infinity, minHeight: 80)
    }
}

extension View {
    /// Axis labels in the chart text color.
    func chartLabelStyle() -> some View { foregroundStyle(ChartColors.text) }
}
