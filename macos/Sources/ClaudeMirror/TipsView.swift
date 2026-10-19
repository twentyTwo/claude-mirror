import Charts
import ClaudeMirrorCore
import SwiftUI

/// Claude's own read of your usage, on demand through the local Claude Code CLI: a freshness card
/// with the Analyze button, the one-line verdict, and one compact card per tip.
struct TipsView: View {
    @EnvironmentObject private var model: AppModel

    var body: some View {
        Page {
            HStack(spacing: 6) {
                Text("Personalized tips").font(.largeTitle.weight(.semibold))
                Image(systemName: "info.circle")
                    .foregroundStyle(.secondary)
                    .help("Runs your local Claude Code CLI with a 30-day usage summary (counts, model and project names, timings, limit percentages). No conversation content is sent, Claude gets no tools, and the call isn't saved as a session. Uses a little of your plan.")
            }

            FreshnessCard()

            if let error = model.aiError {
                HStack(alignment: .top, spacing: 10) {
                    Image(systemName: "exclamationmark.octagon.fill").foregroundStyle(Status.high.solid)
                    VStack(alignment: .leading, spacing: 2) {
                        Text("Couldn't get tips").font(.headline)
                        Text(error).textSelection(.enabled).fixedSize(horizontal: false, vertical: true)
                    }
                }
                .padding(12)
                .frame(maxWidth: .infinity, alignment: .leading)
                .background(Status.high.tint, in: RoundedRectangle(cornerRadius: 10))
            }

            if let summary = model.aiResult?.summary, !summary.isEmpty {
                HStack(alignment: .top, spacing: 12) {
                    Image(systemName: "quote.opening").font(.title2).foregroundStyle(.tint)
                    Text(summary).font(.headline).textSelection(.enabled).fixedSize(horizontal: false, vertical: true)
                }
                .padding(16)
                .frame(maxWidth: .infinity, alignment: .leading)
                .background(.background.secondary, in: RoundedRectangle(cornerRadius: 10))
                .overlay(RoundedRectangle(cornerRadius: 10).strokeBorder(.tint.opacity(0.6)))
            }

            // Two columns, filled alternately so the highest-impact tips sit on top of both.
            let tips = (model.aiResult?.tips ?? []).enumerated().sorted { a, b in
                a.element.impact != b.element.impact ? a.element.impact > b.element.impact : a.offset < b.offset
            }.map(\.element)
            HStack(alignment: .top, spacing: 12) {
                VStack(spacing: 12) {
                    ForEach(Array(tips.enumerated().filter { $0.offset % 2 == 0 }), id: \.offset) { TipCard(tip: $0.element) }
                }
                VStack(spacing: 12) {
                    ForEach(Array(tips.enumerated().filter { $0.offset % 2 == 1 }), id: \.offset) { TipCard(tip: $0.element) }
                }
            }
        }
    }
}

/// When the tips were generated, whether they still match the week, and the button that refreshes them.
struct FreshnessCard: View {
    @EnvironmentObject private var model: AppModel

    var body: some View {
        let state = freshness()
        HStack(spacing: 14) {
            Image(systemName: "sparkles").font(.system(size: 26)).foregroundStyle(state.colors.text)
            VStack(alignment: .leading, spacing: 4) {
                HStack(spacing: 10) {
                    Text(state.headline).font(.title3.weight(.semibold))
                    Pill(text: state.pill, colors: state.colors, solid: true)
                }
                Text(state.detail).fixedSize(horizontal: false, vertical: true)
            }
            Spacer(minLength: 12)
            if model.isAiRunning { ProgressView().controlSize(.small) }
            Picker("Model", selection: Binding(get: { model.settings.insightsModel }, set: { m in model.update { $0.insightsModel = m } })) {
                Text("Sonnet").tag("sonnet")
                Text("Haiku").tag("haiku")
                Text("Opus").tag("opus")
            }
            .labelsHidden()
            .frame(width: 110)
            .disabled(model.isAiRunning)
            .help("Model used for the analysis")
            if model.isAiRunning {
                Button("Cancel") { model.cancelAnalysis() }
            }
            Button {
                model.analyzeWithClaude()
            } label: {
                Label("Analyze with Claude", systemImage: "sparkles")
            }
            .buttonStyle(.borderedProminent)
            .disabled(model.isAiRunning || model.snapshot == nil)
        }
        .padding(16)
        .background(state.colors.tint, in: RoundedRectangle(cornerRadius: 10))
        .overlay(alignment: .leading) {
            UnevenRoundedRectangle(topLeadingRadius: 10, bottomLeadingRadius: 10).fill(state.colors.solid).frame(width: 4)
        }
    }

    private struct Freshness {
        var headline: String
        var detail: String
        var pill: String
        var colors: StatusColors
    }

    private func freshness() -> Freshness {
        if model.isAiRunning {
            return Freshness(headline: "Asking Claude (\(model.settings.insightsModel))…",
                         detail: "This usually takes about a minute. Your current tips stay below until the new ones arrive.",
                         pill: "Analyzing", colors: Status.info)
        }
        let refresh = "Press Analyze with Claude to refresh them with your latest usage."
        guard let r = model.aiResult else {
            return Freshness(headline: "No tips yet", detail: "Press Analyze with Claude to get tips based on your last 30 days of usage.",
                         pill: "Not generated", colors: Status.info)
        }
        let now = Date()
        let cost = r.costUsd.map { " (~\(Formatting.compactUsd($0)) at API prices)" } ?? ""
        let headline = "Generated \(dayText(r.generatedAt, now)) · \(agoText(now.timeIntervalSince(r.generatedAt)))"
        let reset = model.snapshot?.rateLimits?.effectiveSevenDayResetsAt
        if r.isStale(now: now, weeklyResetsAt: reset) {
            let why = reset.map { "That was before your week reset on \(DateText.when(UsageProfile.weekStart(now: now, reset: $0))), so the weekly figures in them are old." }
                ?? "That is more than a week back, so your usage has changed since."
            return Freshness(headline: headline, detail: "\(why) \(refresh)", pill: "Out of date", colors: Status.warning)
        }
        return Freshness(headline: headline, detail: "Based on your usage up to then, with \(r.model)\(cost). \(refresh)", pill: "Up to date", colors: Status.ok)
    }

    private func dayText(_ at: Date, _ now: Date) -> String {
        let cal = Calendar.current
        let days = cal.dateComponents([.day], from: cal.startOfDay(for: at), to: cal.startOfDay(for: now)).day ?? 0
        let day = days == 0 ? "today" : days == 1 ? "yesterday" : DateText.format(at, "EEE MMM d")
        return "\(day) at \(DateText.format(at, "HH:mm"))"
    }

    private func agoText(_ age: TimeInterval) -> String {
        func n(_ n: Int, _ unit: String) -> String { "\(n) \(unit)\(n == 1 ? "" : "s") ago" }
        if age < 60 { return "just now" }
        if age < 3600 { return n(Int(age / 60), "minute") }
        if age < 86_400 { return n(Int(age / 3600), "hour") }
        return n(Int(age / 86_400), "day")
    }
}

/// Scannable tip: impact + title, one line of why, a mini chart when the tip has data, two steps, the payoff.
struct TipCard: View {
    var tip: Insight
    @State private var showData = false

    var body: some View {
        Card {
            HStack(spacing: 8) {
                Pill(text: tip.impact.name, colors: Status.colors(tip.impact))
                Text(tip.category).font(.caption.weight(.semibold)).foregroundStyle(.secondary)
                Spacer()
                if !tip.evidence.isEmpty {
                    Button("Data") { showData.toggle() }
                        .controlSize(.small)
                        .help("The numbers behind this tip")
                        .popover(isPresented: $showData, arrowEdge: .bottom) {
                            LineList(lines: Array(tip.evidence.prefix(3))).padding(14).frame(width: 420, alignment: .leading)
                        }
                }
            }
            Text(tip.title).font(.title3.weight(.semibold)).fixedSize(horizontal: false, vertical: true)
            if !why.isEmpty { Detail(why) }
            if let chart = tip.chart { TipChartView(chart: chart).padding(.top, 4) }
            ForEach(Array(tip.actions.prefix(2).enumerated()), id: \.offset) { _, step in
                Label { Text(step).fixedSize(horizontal: false, vertical: true) } icon: { Image(systemName: "arrow.right").foregroundStyle(.secondary) }
                    .textSelection(.enabled)
            }
            if !expected.isEmpty {
                Label { Text(expected).fixedSize(horizontal: false, vertical: true) } icon: { Image(systemName: "chart.line.uptrend.xyaxis") }
                    .foregroundStyle(.tint)
            }
        }
    }

    private var why: String { Self.firstSentence(tip.detail) }
    private var expected: String { Self.firstSentence(tip.expected ?? "") }

    /// Older cached tips were written long; keep the first sentence so cards stay scannable.
    static func firstSentence(_ text: String) -> String {
        let t = text.trimmingCharacters(in: .whitespacesAndNewlines)
        guard let r = t.range(of: ". ") else { return t }
        return String(t[..<r.lowerBound]) + "."
    }
}

/// Draws a tip's numbers in the form that fits them: line, ranked bars, columns, donut or a meter.
struct TipChartView: View {
    var chart: TipChart
    @Environment(\.palette) private var palette

    private struct Item: Identifiable {
        var id: Int
        var label: String
        var value: Double
    }

    var body: some View {
        let kind = TipCharts.resolve(chart)
        let items = zip(chart.labels, chart.values).enumerated().map { Item(id: $0.offset, label: short($0.element.0, 14), value: $0.element.1) }
        VStack(alignment: .leading, spacing: 4) {
            Text(chart.title).font(.caption).foregroundStyle(.secondary)
            switch kind {
            case .meter: meter
            case .line: line(items)
            case .bars: bars(items)
            case .donut: donut(items)
            case .column: columns(items)
            }
        }
    }

    // MARK: Forms

    private func line(_ items: [Item]) -> some View {
        Chart {
            ForEach(items) { i in
                AreaMark(x: .value("Label", i.label), y: .value("Value", i.value))
                    .foregroundStyle(palette.lead.opacity(0.18))
                    .interpolationMethod(.monotone)
                LineMark(x: .value("Label", i.label), y: .value("Value", i.value))
                    .foregroundStyle(palette.lead)
                    .interpolationMethod(.monotone)
                    .symbol { Circle().strokeBorder(palette.lead, lineWidth: 2).background(Circle().fill(.background)).frame(width: 8, height: 8) }
            }
            targetRule(horizontal: true)
        }
        .chartYAxis { valueAxis }
        .chartYScale(domain: yDomain)
        .frame(height: 140)
    }

    /// Weekday-style categories; the largest carries the second color.
    private func columns(_ items: [Item]) -> some View {
        let max = items.map(\.value).max() ?? 0
        return Chart {
            ForEach(items) { i in
                BarMark(x: .value("Label", i.label), y: .value("Value", i.value), width: .ratio(0.6))
                    .foregroundStyle(i.value == max ? palette.second : palette.lead)
                    .cornerRadius(3)
            }
            targetRule(horizontal: true)
        }
        .chartYAxis { valueAxis }
        .chartYScale(domain: yDomain)
        .frame(height: 140)
    }

    /// A ranking read top-down, largest first, with names on the left.
    private func bars(_ items: [Item]) -> some View {
        let sorted = items.sorted { $0.value > $1.value }
        let max = sorted.first?.value ?? 0
        return Chart {
            ForEach(sorted) { i in
                BarMark(x: .value("Value", i.value), y: .value("Label", i.label), height: .ratio(0.6))
                    .foregroundStyle(i.value == max ? palette.second : palette.lead)
                    .cornerRadius(3)
                    .annotation(position: .trailing) { Text(format(i.value)).font(.caption2).foregroundStyle(ChartColors.text) }
            }
            targetRule(horizontal: false)
        }
        .chartXAxis { valueAxis }
        .chartXScale(domain: 0...(Swift.max(max, chart.target ?? 0) * 1.25))
        .frame(height: CGFloat(30 + sorted.count * 26))
    }

    /// Parts of one whole; slots take the categorical colors in fixed order.
    private func donut(_ items: [Item]) -> some View {
        let total = items.map(\.value).reduce(0, +)
        let colors = Array(palette.categorical.prefix(items.count))
        return Chart(items) { i in
            SectorMark(angle: .value("Value", i.value), innerRadius: .ratio(0.55), angularInset: 1.5)
                .foregroundStyle(by: .value("Label", "\(i.label)  \(Fmt.percent(total > 0 ? i.value / total : 0))"))
                .cornerRadius(3)
        }
        .chartForegroundStyleScale(domain: items.map { "\($0.label)  \(Fmt.percent(total > 0 ? $0.value / total : 0))" }, range: colors)
        .chartLegend(position: .trailing, alignment: .center)
        .frame(height: 150)
    }

    /// One number against its target: big figure plus a bullet bar with the target marked.
    private var meter: some View {
        let value = chart.values.first ?? 0
        let target = chart.target ?? 0
        var scale = Swift.max(value, target) * 1.15
        if chart.unit.trimmingCharacters(in: .whitespaces) == "%" && value <= 100 && target <= 100 { scale = 100 }
        let over = value > target
        return VStack(alignment: .leading, spacing: 4) {
            HStack(alignment: .lastTextBaseline, spacing: 10) {
                Text(format(value)).font(.system(size: 26, weight: .semibold)).monospacedDigit()
                Text("\(chart.labels.first ?? "") · target \(format(target))" + (over ? " · \(format(value - target)) over" : " · \(format(target - value)) to go"))
                    .font(.caption).foregroundStyle(.secondary)
            }
            Chart {
                BarMark(x: .value("Value", value), y: .value("Row", ""), height: .fixed(14))
                    .foregroundStyle(over ? palette.second : palette.lead)
                    .cornerRadius(4)
                RuleMark(x: .value("Target", target))
                    .foregroundStyle(ChartColors.text)
                    .lineStyle(StrokeStyle(lineWidth: 2))
            }
            .chartXScale(domain: 0...Swift.max(scale, 1))
            .chartYAxis(.hidden)
            .chartXAxis { valueAxis }
            .frame(height: 48)
        }
    }

    @ChartContentBuilder
    private func targetRule(horizontal: Bool) -> some ChartContent {
        if let t = chart.target {
            if horizontal {
                RuleMark(y: .value("Target", t))
                    .foregroundStyle(ChartColors.text)
                    .lineStyle(StrokeStyle(lineWidth: 1, dash: [4, 3]))
                    .annotation(position: .top, alignment: .leading) { Text("target \(format(t))").font(.caption2).foregroundStyle(ChartColors.text) }
            } else {
                RuleMark(x: .value("Target", t))
                    .foregroundStyle(ChartColors.text)
                    .lineStyle(StrokeStyle(lineWidth: 2))
            }
        }
    }

    private var valueAxis: some AxisContent {
        AxisMarks(values: .automatic(desiredCount: 3)) { value in
            AxisGridLine().foregroundStyle(ChartColors.grid)
            AxisValueLabel { if let v = value.as(Double.self) { Text(format(v)) } }
        }
    }

    private var yDomain: ClosedRange<Double> {
        let top = Swift.max(chart.values.max() ?? 0, chart.target ?? 0)
        let low = Swift.min(0, chart.values.min() ?? 0)
        return low...Swift.max(low + 1, top * 1.15)
    }

    private func format(_ v: Double) -> String {
        let unit = chart.unit.trimmingCharacters(in: .whitespaces)
        func number(_ v: Double) -> String { abs(v) >= 10_000 ? Formatting.compactTokens(Int(v)) : Fmt.n1(v) }
        switch unit {
        case "$", "usd", "USD": return v == 0 ? "$0" : abs(v) >= 100 ? "$" + Fmt.fixed(v, 0) : Formatting.compactUsd(v)
        case "%": return "\(Fmt.n1(v))%"
        case "tok", "tokens": return Formatting.compactTokens(Int(v))
        case "": return number(v)
        default: return "\(number(v)) \(unit)"
        }
    }

    private func short(_ label: String, _ max: Int) -> String {
        label.count > max ? String(label.prefix(max - 1)) + "…" : label
    }
}
