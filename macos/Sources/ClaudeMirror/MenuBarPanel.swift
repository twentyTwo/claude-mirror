import ClaudeMirrorCore
import SwiftUI

/// The menu bar panel: both limits with bars and reset times, where they come from, and the way
/// into the app — the counterpart of the Windows taskbar strip and its menu.
struct MenuBarPanel: View {
    @EnvironmentObject private var model: AppModel
    @Environment(\.openWindow) private var openWindow
    @Environment(\.openSettings) private var openSettings

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            HStack {
                Text("Claude Mirror").font(.headline)
                Spacer()
                if let p = model.pressure, p.state != .unknown {
                    Pill(text: stateLabel(p.state), colors: Status.colors(p.state))
                }
            }

            meter("5-hour window", fraction: model.pressure?.fiveHourFraction,
                  reset: model.snapshot?.rateLimits?.effectiveFiveHourResetsAt,
                  tokens: model.snapshot?.fiveHourWindow.totals.total)
            meter("Weekly limit", fraction: model.pressure?.weeklyFraction,
                  reset: model.snapshot?.rateLimits?.effectiveSevenDayResetsAt,
                  tokens: model.snapshot?.sevenDayWindow.totals.total)

            if let h = model.coach?.headroom {
                Text(h.headline).font(.callout.weight(.semibold))
            }
            Text(model.limitSourceText.isEmpty ? model.asOfText : model.limitSourceText)
                .font(.caption).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)

            Divider()

            HStack {
                Button("Open Claude Mirror") {
                    openWindow(id: "main")
                    NSApp.activate(ignoringOtherApps: true)
                }
                .keyboardShortcut(.defaultAction)
                Spacer()
                Button {
                    Task { await model.refresh() }
                } label: {
                    Image(systemName: "arrow.clockwise")
                }
                .help("Refresh")
                .disabled(model.isLoading)
                Button {
                    openSettings()
                    NSApp.activate(ignoringOtherApps: true)
                } label: {
                    Image(systemName: "gearshape")
                }
                .help("Settings…")
                Button {
                    NSApp.terminate(nil)
                } label: {
                    Image(systemName: "power")
                }
                .help("Quit Claude Mirror")
            }
        }
        .padding(16)
        .frame(width: 320)
    }

    private func stateLabel(_ state: UsagePressureState) -> String {
        switch state {
        case .high: return "Near the limit"
        case .warning: return "Getting close"
        case .ok: return "OK"
        case .unknown: return ""
        }
    }

    @ViewBuilder
    private func meter(_ title: String, fraction: Double?, reset: Date?, tokens: Int?) -> some View {
        VStack(alignment: .leading, spacing: 4) {
            HStack(alignment: .firstTextBaseline) {
                Text(title).font(.callout)
                Spacer()
                Text(fraction.map(Fmt.percent) ?? "–").font(.callout.weight(.semibold)).monospacedDigit()
            }
            ProgressView(value: min(1, fraction ?? 0))
                .tint(Status.colors(fraction.map(UsagePressure.state(forFraction:)) ?? .unknown).solid)
            HStack {
                if let reset { Text("resets \(AppModel.resetText(reset, Date()))") }
                Spacer()
                if let tokens { Text("\(Formatting.compactTokens(tokens)) tokens") }
            }
            .font(.caption).foregroundStyle(.secondary)
        }
    }
}
