import ClaudeMirrorCore
import SwiftUI

enum AppSection: String, CaseIterable, Identifiable {
    case dashboard, breakdown, insights, tips

    var id: String { rawValue }

    var title: String {
        switch self {
        case .dashboard: return "Dashboard"
        case .breakdown: return "Breakdown"
        case .insights: return "Insights"
        case .tips: return "Personalized tips"
        }
    }

    var systemImage: String {
        switch self {
        case .dashboard: return "gauge.with.dots.needle.67percent"
        case .breakdown: return "chart.pie"
        case .insights: return "lightbulb"
        case .tips: return "sparkles"
        }
    }
}

struct ContentView: View {
    @EnvironmentObject private var model: AppModel
    @SceneStorage("section") private var section: AppSection = .dashboard

    var body: some View {
        NavigationSplitView {
            List(AppSection.allCases, selection: Binding<AppSection?>(get: { section }, set: { if let s = $0 { section = s } })) { s in
                Label(s.title, systemImage: s.systemImage)
                    .badge(s == .tips && model.aiTipsStale ? Text("Out of date") : nil)
                    .tag(s)
            }
            .navigationSplitViewColumnWidth(min: 180, ideal: 200)
        } detail: {
            Group {
                switch section {
                case .dashboard: DashboardView()
                case .breakdown: BreakdownView()
                case .insights: InsightsView()
                case .tips: TipsView()
                }
            }
            .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .topLeading)
        }
        .navigationTitle("Claude Mirror")
        .navigationSubtitle(model.windowSubtitle)
        .toolbar {
            ToolbarItemGroup(placement: .primaryAction) {
                Text(model.pressureText)
                    .font(.caption.weight(.semibold))
                    .monospacedDigit()
                    .padding(.horizontal, 10)
                    .padding(.vertical, 3)
                    .foregroundStyle(Status.colors(model.pressure?.state ?? .unknown).text)
                    .background(Status.colors(model.pressure?.state ?? .unknown).tint, in: Capsule())
                    .help(model.limitSourceText)
                Text(model.asOfText).font(.caption).foregroundStyle(.secondary).monospacedDigit()
                Button {
                    Task { await model.refresh() }
                } label: {
                    if model.isLoading {
                        ProgressView().controlSize(.small)
                    } else {
                        Label("Refresh", systemImage: "arrow.clockwise")
                    }
                }
                .help("Reload transcripts (⌘R)")
                .disabled(model.isLoading)
            }
        }
    }
}
