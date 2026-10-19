import Charts
import ClaudeMirrorCore
import SwiftUI

/// Tips to use the subscription fully and spend fewer tokens: an "At a glance" strip, daily tokens,
/// and the local rule-based recommendations.
struct InsightsView: View {
    @EnvironmentObject private var model: AppModel

    var body: some View {
        Page {
            HStack(alignment: .bottom) {
                VStack(alignment: .leading, spacing: 2) {
                    Text("Insights").font(.largeTitle.weight(.semibold))
                    Detail("Based on your last 30 days · limit charts are on the Dashboard · Claude's own take is under Personalized tips")
                }
                Spacer()
                Picker("Your plan", selection: Binding(get: { model.settings.plan }, set: { p in model.update { $0.plan = p } })) {
                    Text("Not set").tag(SubscriptionPlan.unknown)
                    Text("Pro ($20/mo)").tag(SubscriptionPlan.pro)
                    Text("Max 5x ($100/mo)").tag(SubscriptionPlan.max5x)
                    Text("Max 20x ($200/mo)").tag(SubscriptionPlan.max20x)
                }
                .frame(width: 260)
            }

            Text("At a glance").font(.title3.weight(.semibold)).padding(.top, 4)
            AtAGlance()

            Card {
                CardHeader("Daily token usage (last 30 days)")
                DailyTokensChart(snapshot: model.snapshot)
            }

            Text("What to do").font(.title3.weight(.semibold)).padding(.top, 4)
            ForEach(Array(model.ruleInsights.enumerated()), id: \.offset) { _, insight in
                ActionCard(insight: insight)
            }
        }
    }
}

/// Usage on the top row, habits below; token breakdowns are in the tooltips.
struct AtAGlance: View {
    @EnvironmentObject private var model: AppModel

    var body: some View {
        let s = model.snapshot
        let rl = s?.rateLimits
        let p = model.profile
        let completed = p?.completedWeeks ?? []
        let avgWeek = completed.isEmpty ? nil : completed.map { $0.estimatedPercent! }.reduce(0, +) / Double(completed.count)
        let asOf = s?.asOf ?? Date()
        let recentSessions = (s?.sessions ?? []).filter { $0.startedAt >= asOf.addingTimeInterval(-30 * 86_400) }.count
        let columns = Array(repeating: GridItem(.flexible(), spacing: 12), count: 4)

        LazyVGrid(columns: columns, spacing: 12) {
            GlanceTile(hue: .blue, systemImage: "clock", label: "Last 5 hours",
                       value: s.map { Formatting.compactTokens($0.fiveHourWindow.totals.total) } ?? "–",
                       note: limitNote(rl?.effectiveFiveHourPercent, rl?.effectiveFiveHourResetsAt, model.pressure?.fiveHourFraction, model.settings.fiveHourTokenBudget, asOf),
                       help: s.map { AppModel.tokenDetail($0.fiveHourWindow.totals, $0.fiveHourWindow.estimatedCostUsd, $0.fiveHourWindow.hasUnknownCost) + resetLine(rl?.effectiveFiveHourResetsAt) } ?? "")
            GlanceTile(hue: .violet, systemImage: "calendar", label: "Last 7 days",
                       value: s.map { Formatting.compactTokens($0.sevenDayWindow.totals.total) } ?? "–",
                       note: limitNote(rl?.effectiveSevenDayPercent, rl?.effectiveSevenDayResetsAt, model.pressure?.weeklyFraction, model.settings.weeklyTokenBudget, asOf),
                       help: s.map { AppModel.tokenDetail($0.sevenDayWindow.totals, $0.sevenDayWindow.estimatedCostUsd, $0.sevenDayWindow.hasUnknownCost) + resetLine(rl?.effectiveSevenDayResetsAt) } ?? "")
            GlanceTile(hue: .teal, systemImage: "sum", label: "All time",
                       value: s.map { Formatting.compactTokens($0.grandTotal.total) } ?? "–", note: "tokens",
                       help: s.map { AppModel.tokenDetail($0.grandTotal, $0.totalEstimatedCostUsd, $0.hasUnknownCost) } ?? "")
            GlanceTile(hue: .green, systemImage: "dollarsign", label: "Estimated cost",
                       value: s.map { Formatting.compactUsd($0.totalEstimatedCostUsd) + ($0.hasUnknownCost ? "+" : "") } ?? "–",
                       note: "at API prices",
                       help: s?.hasUnknownCost == true ? "some models have no price, so the real figure is higher" : "at API list prices")

            GlanceTile(hue: .orange, systemImage: "speedometer", label: "Plan capacity used",
                       value: avgWeek.map { "\(Fmt.n0($0))%" } ?? "–",
                       note: completed.isEmpty ? "needs live limit data" : "avg week · last \(completed.count) wk",
                       help: "Estimated share of the weekly limit used, averaged over recent completed weeks")
            GlanceTile(hue: .pink, systemImage: "sparkles", label: "On Opus",
                       value: p.map { "\(Fmt.n0($0.opusShare * 100))%" } ?? "–", note: "of usage · 30 days",
                       help: "Share of usage on Opus models, last 30 days")
            GlanceTile(hue: .red, systemImage: "text.alignleft", label: "Heavy context",
                       value: p.map { "\(Fmt.n0($0.largeContextShare * 100))%" } ?? "–", note: "of usage over 150K",
                       help: "Share of usage from turns carrying more than 150K tokens of context, last 30 days")
            GlanceTile(hue: .amber, systemImage: "bubble.left.and.bubble.right", label: "Sessions",
                       value: Fmt.grouped(recentSessions), note: "last 30 days",
                       help: "\(Fmt.grouped(s?.sessions.count ?? 0)) all time")
        }
    }

    /// "24% · resets in 2h 05m" from real limits, else the budget share.
    private func limitNote(_ percent: Int?, _ reset: Date?, _ fraction: Double?, _ budget: Int, _ now: Date) -> String {
        if model.snapshot?.rateLimits != nil {
            return percent.map { "\($0)% · resets \(AppModel.resetText(reset, now))" } ?? "no limit data"
        }
        if budget > 0, let f = fraction { return "\(Fmt.percent(f)) of \(Formatting.compactTokens(budget)) budget" }
        return "no budget set"
    }

    private func resetLine(_ reset: Date?) -> String {
        reset.map { "\nresets \(DateText.when($0))" } ?? ""
    }
}

/// Daily tokens as an area: a trend over time, with idle days drawn as zero rather than skipped.
struct DailyTokensChart: View {
    var snapshot: UsageSnapshot?
    @Environment(\.palette) private var palette
    @State private var selected: Date?

    var body: some View {
        let clock = LocalClock.current
        let last = clock.day(snapshot?.asOf ?? Date())
        let byDay = Dictionary((snapshot?.daily ?? []).map { ($0.date, Double($0.totals.total)) }, uniquingKeysWith: +)
        let days = (0..<30).map { clock.addDays($0 - 29, to: last) }
        let points = days.map { (day: $0, tokens: byDay[$0] ?? 0) }
        let hovered = selected.flatMap { s in points.first { clock.day(s) == $0.day } }

        Chart {
            ForEach(points, id: \.day) { p in
                AreaMark(x: .value("Day", p.day, unit: .day), y: .value("Tokens", p.tokens))
                    .foregroundStyle(palette.lead.opacity(0.25))
                    .interpolationMethod(.monotone)
                LineMark(x: .value("Day", p.day, unit: .day), y: .value("Tokens", p.tokens))
                    .foregroundStyle(palette.lead)
                    .lineStyle(StrokeStyle(lineWidth: 2))
                    .interpolationMethod(.monotone)
            }
            if let h = hovered {
                RuleMark(x: .value("Day", h.day, unit: .day))
                    .foregroundStyle(ChartColors.grid)
                    .annotation(position: .top, overflowResolution: .init(x: .fit(to: .chart), y: .disabled)) {
                        Text("\(DateText.format(h.day, "MMM d")) · \(Formatting.compactTokens(Int(h.tokens))) tokens")
                            .font(.caption)
                            .padding(6)
                            .background(.regularMaterial, in: RoundedRectangle(cornerRadius: 6))
                    }
            }
        }
        .chartXSelection(value: $selected)
        .chartXAxis {
            AxisMarks(values: .stride(by: .day, count: 5)) { _ in
                AxisValueLabel(format: .dateTime.month(.abbreviated).day())
            }
        }
        .chartYAxis {
            AxisMarks { value in
                AxisGridLine().foregroundStyle(ChartColors.grid)
                AxisValueLabel { if let v = value.as(Double.self) { Text(Formatting.compactTokens(Int(v))) } }
            }
        }
        .frame(height: 240)
    }
}

/// Concise recommendation: impact + title, the next step and the payoff; everything else in a popover.
struct ActionCard: View {
    var insight: Insight
    @State private var showDetails = false

    var body: some View {
        Card(padding: 12) {
            HStack(alignment: .center, spacing: 8) {
                Pill(text: impactLabel, colors: Status.colors(insight.impact))
                Text(insight.title).font(.headline).fixedSize(horizontal: false, vertical: true)
                Spacer()
                if !insight.evidence.isEmpty || !insight.detail.isEmpty || insight.actions.count > 1 {
                    Button("Details") { showDetails.toggle() }
                        .controlSize(.small)
                        .help("All steps and the numbers behind this")
                        .popover(isPresented: $showDetails, arrowEdge: .bottom) { details }
                }
            }
            if let next = insight.actions.first {
                Label { Text(next).fixedSize(horizontal: false, vertical: true) } icon: { Image(systemName: "arrow.right").foregroundStyle(.secondary) }
                    .textSelection(.enabled)
            }
            if let expected = insight.expected, !expected.isEmpty {
                Label { Text(expected).fixedSize(horizontal: false, vertical: true) } icon: { Image(systemName: "chart.line.uptrend.xyaxis") }
                    .foregroundStyle(.tint)
            }
        }
    }

    private var impactLabel: String {
        switch insight.impact {
        case .high: return "High impact"
        case .medium: return "Medium"
        case .low: return "Low"
        case .info: return "Info"
        }
    }

    private var details: some View {
        ScrollView {
            VStack(alignment: .leading, spacing: 10) {
                if !insight.actions.isEmpty { LineList(lines: Array(insight.actions.prefix(3)), numbered: true) }
                if !insight.evidence.isEmpty { LineList(lines: insight.evidence).foregroundStyle(.secondary) }
                if !insight.detail.isEmpty { Detail(insight.detail) }
            }
            .padding(16)
            .frame(width: 520, alignment: .leading)
        }
        .frame(maxHeight: 420)
    }
}
