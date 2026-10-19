import Charts
import ClaudeMirrorCore
import SwiftUI

/// Leads with guidance, numbers second: where the week stands, when you work, unused hours,
/// when to start fresh, then the limit, rhythm and context charts.
struct DashboardView: View {
    @EnvironmentObject private var model: AppModel
    @Environment(\.palette) private var palette

    var body: some View {
        Page {
            headroomCard

            HStack(alignment: .top, spacing: 12) {
                companionCard("WHEN YOU WORK", "calendar",
                              model.coach?.weekdays?.headline ?? "Your weekly rhythm",
                              model.coach?.weekdays?.guidance ?? "Appears after a week of activity.")
                companionCard("UNUSED HOURS", "moon.zzz",
                              model.coach?.quiet?.headline ?? "No idle stretch found",
                              model.coach?.quiet?.guidance ?? "Your activity is spread across the day — there's no 5-hour stretch you never use.")
                freshContextCard
            }

            HStack(alignment: .top, spacing: 12) {
                Card { WeekdayChart(pattern: model.coach?.weekdays) }
                Card { GrowthChart(guide: model.coach?.context) }
            }

            HStack(alignment: .top, spacing: 12) {
                Card { WeeklyLimitChart(profile: model.profile) }
                Card { ContextSizeChart(profile: model.profile) }
            }
            Card { FiveHourWindowsChart(profile: model.profile) }

            VStack(alignment: .leading, spacing: 2) {
                Text(model.limitSourceText)
                Text("Plan tier: \(model.snapshot?.userRateLimitTier ?? model.snapshot?.organizationRateLimitTier ?? "unknown")")
                Text("Data source: \(model.engine.claudeDirectory)")
            }
            .font(.caption).foregroundStyle(.secondary).textSelection(.enabled)
        }
    }

    // MARK: This week

    private var headroomCard: some View {
        let h = model.coach?.headroom
        let (statusText, colors): (String, StatusColors) = {
            switch h?.status {
            case .room: return ("Room to use", Status.info)
            case .overpacing: return ("Running hot", Status.warning)
            case .exhausted: return ("Limit reached", Status.high)
            case .onTrack: return ("On track", Status.ok)
            case nil: return ("", Status.unknown)
            }
        }()
        return Card(padding: 20) {
            HStack(alignment: .center, spacing: 24) {
                VStack(alignment: .leading, spacing: 6) {
                    HStack(spacing: 8) {
                        Text("THIS WEEK").font(.caption.weight(.semibold)).foregroundStyle(.secondary)
                        if !statusText.isEmpty { Pill(text: statusText, colors: colors) }
                    }
                    Text(h?.headline ?? "Your week").font(.title2.weight(.semibold))
                    Text(h?.guidance ?? "Needs live limit data from Claude Code — run Claude Code once to fill its usage cache.")
                        .fixedSize(horizontal: false, vertical: true)
                        .textSelection(.enabled)
                }
                .frame(maxWidth: .infinity, alignment: .leading)
                .layoutPriority(3)

                // Used vs elapsed: when the top bar is shorter than the bottom one, there's room to spare.
                VStack(alignment: .leading, spacing: 4) {
                    Text(h.map { "\(Fmt.n0($0.usedPercent))% of the weekly limit used" } ?? "–").font(.caption).foregroundStyle(.secondary)
                    ProgressView(value: min(100, h?.usedPercent ?? 0), total: 100).tint(colors.solid)
                    Text(h.map { "\(Fmt.percent($0.elapsedFraction)) of the week gone" } ?? "–").font(.caption).foregroundStyle(.secondary)
                        .padding(.top, 6)
                    ProgressView(value: (h?.elapsedFraction ?? 0) * 100, total: 100).tint(.secondary)
                }
                .frame(maxWidth: 360)
                .layoutPriority(2)
            }
        }
    }

    private func companionCard(_ title: String, _ icon: String, _ headline: String, _ guidance: String) -> some View {
        Card {
            CardHeader(title, systemImage: icon)
            Text(headline).font(.headline).fixedSize(horizontal: false, vertical: true)
            Detail(guidance).textSelection(.enabled)
        }
        .frame(maxHeight: .infinity, alignment: .top)
    }

    @State private var showTechniques = false

    private var freshContextCard: some View {
        Card {
            CardHeader("FRESH CONTEXT", systemImage: "arrow.counterclockwise")
            Text(model.coach?.context?.headline ?? "When to start fresh").font(.headline).fixedSize(horizontal: false, vertical: true)
            Detail(model.coach?.context?.guidance ?? "Appears once you have a few sessions.").textSelection(.enabled)
            Button("How to start fresh") { showTechniques.toggle() }
                .controlSize(.small)
                .padding(.top, 2)
                .popover(isPresented: $showTechniques, arrowEdge: .bottom) {
                    ScrollView {
                        LineList(lines: CoachEngine.freshContextTechniques, numbered: true)
                            .padding(16)
                    }
                    .frame(width: 520, height: 320)
                }
        }
        .frame(maxHeight: .infinity, alignment: .top)
    }
}

// MARK: Charts

/// Shared axis styling: percent labels on the value axis.
struct PercentAxis: AxisContent {
    var body: some AxisContent {
        AxisMarks { value in
            AxisGridLine().foregroundStyle(ChartColors.grid)
            AxisValueLabel {
                if let v = value.as(Double.self) { Text("\(Fmt.n0(v))%").foregroundStyle(ChartColors.text) }
            }
        }
    }
}

struct WeekdayChart: View {
    var pattern: WeekdayPattern?
    @Environment(\.palette) private var palette

    var body: some View {
        let calibrated = pattern?.days.allSatisfy { $0.avgPercent != nil } ?? false
        CardHeader(calibrated ? "Average day · % of the weekly limit" : "Share of usage by weekday")
        if let w = pattern {
            Chart(Array(w.days.enumerated()), id: \.offset) { i, d in
                let value = calibrated ? d.avgPercent! : d.share * 100
                BarMark(x: .value("Day", label(i, d, w)), y: .value("Usage", value), width: .ratio(0.6))
                    .foregroundStyle(i == w.heaviest ? palette.second : palette.lead)
                    .cornerRadius(4)
                    .annotation(position: .top) {
                        Text("\(Fmt.n1(value))%").font(.caption2).foregroundStyle(ChartColors.text)
                    }
            }
            .chartYAxis { PercentAxis() }
            .frame(height: 230)
            Text("▲ busiest · ▼ quietest · last 30 days").font(.caption).foregroundStyle(.secondary)
        } else {
            EmptyNote(text: "Appears after a week of activity.")
        }
    }

    private func label(_ i: Int, _ d: WeekdayUsage, _ w: WeekdayPattern) -> String {
        i == w.heaviest ? d.label + " ▲" : i == w.lightest ? d.label + " ▼" : d.label
    }
}

struct GrowthChart: View {
    var guide: ContextGuide?
    @Environment(\.palette) private var palette

    private let median = "Typical session (median)"
    private let upper = "Longer sessions (p75)"

    var body: some View {
        CardHeader("How context grows per turn · last 30 days")
        if let g = guide, g.growth.count >= 2 {
            Chart {
                ForEach(g.growth, id: \.turn) { pt in
                    LineMark(x: .value("Turn", pt.turn), y: .value("Context", Double(pt.median)), series: .value("Series", median))
                        .foregroundStyle(by: .value("Series", median))
                        .interpolationMethod(.monotone)
                        .symbol(.circle)
                    LineMark(x: .value("Turn", pt.turn), y: .value("Context", Double(pt.upper)), series: .value("Series", upper))
                        .foregroundStyle(by: .value("Series", upper))
                        .interpolationMethod(.monotone)
                        .symbol(.circle)
                }
                RuleMark(y: .value("Start fresh", Double(g.freshAtTokens)))
                    .foregroundStyle(ChartColors.text)
                    .lineStyle(StrokeStyle(lineWidth: 1, dash: [4, 3]))
                    .annotation(position: .top, alignment: .leading) {
                        Text("start fresh · \(Formatting.compactTokens(g.freshAtTokens))").font(.caption2).foregroundStyle(ChartColors.text)
                    }
            }
            .chartForegroundStyleScale([median: palette.lead, upper: palette.second])
            .chartLegend(position: .top, alignment: .leading)
            .chartXAxisLabel("turn in session")
            .chartYAxis {
                AxisMarks { value in
                    AxisGridLine().foregroundStyle(ChartColors.grid)
                    AxisValueLabel { if let v = value.as(Double.self) { Text(Formatting.compactTokens(Int(v))) } }
                }
            }
            .frame(height: 230)
            Text("Where a line crosses the start-fresh mark, a hand-off and /clear pays off.").font(.caption).foregroundStyle(.secondary)
        } else {
            EmptyNote(text: "Appears once you have a few sessions.")
        }
    }
}

struct WeeklyLimitChart: View {
    var profile: UsageProfile?
    @Environment(\.palette) private var palette

    private struct Bar: Identifiable {
        var id: String { label + part }
        var label: String
        var part: String
        var value: Double
    }

    var body: some View {
        CardHeader("Weekly limit used")
        // Earlier weeks are only estimated once a reading is high enough to calibrate against;
        // until then (e.g. right after a reset) show the current week alone rather than nothing.
        let weeks = profile?.weeks.filter { $0.estimatedPercent != nil } ?? []
        if let p = profile, !weeks.isEmpty {
            let projected = CoachEngine.projected(p)
            let bars = weeks.flatMap { w -> [Bar] in
                let label = w.isCurrent ? "This week" : DateText.format(w.start, "MMM d")
                let used = w.estimatedPercent!
                let rest = w.isCurrent ? max(0, (projected ?? used) - used) : 0
                return [Bar(label: label, part: "Used", value: used), Bar(label: label, part: "Projected by reset", value: rest)]
            }
            let stacked = Dictionary(grouping: bars, by: \.label).values.map { $0.reduce(0) { $0 + $1.value } }.max() ?? 0
            let top = max(110, ((stacked + 10) / 10).rounded(.up) * 10)
            Chart {
                ForEach(bars) { b in
                    BarMark(x: .value("Week", b.label), y: .value("Percent", b.value), width: .ratio(0.55))
                        .foregroundStyle(by: .value("Part", b.part))
                        .cornerRadius(4)
                }
                RuleMark(y: .value("Limit", 100))
                    .foregroundStyle(ChartColors.text)
                    .annotation(position: .top, alignment: .leading) { Text("weekly limit").font(.caption2).foregroundStyle(ChartColors.text) }
            }
            .chartForegroundStyleScale(["Used": palette.lead, "Projected by reset": palette.lead.opacity(0.33)])
            .chartLegend(position: .top, alignment: .leading)
            .chartYScale(domain: 0...top)
            .chartYAxis { PercentAxis() }
            .frame(height: 230)
            if weeks.count < p.weeks.count {
                Detail("Earlier weeks appear once a limit reading of \(UsageProfile.minCalibrationPercent)% or more is available — they're estimated from it.")
            }
        } else {
            EmptyNote(text: "Needs live limit data from Claude Code.")
        }
    }
}

struct ContextSizeChart: View {
    var profile: UsageProfile?
    @Environment(\.palette) private var palette

    var body: some View {
        CardHeader("Share of usage by context size per turn")
        if let p = profile {
            Chart(p.contextBuckets, id: \.label) { b in
                let heavy = b.minTokens >= UsageProfile.largeContextTokens
                BarMark(x: .value("Context", b.label), y: .value("Share", b.share * 100), width: .ratio(0.55))
                    .foregroundStyle(by: .value("Size", heavy ? "150K+ context" : "Under 150K"))
                    .cornerRadius(4)
                    .annotation(position: .top) {
                        Text("\(Fmt.n1(b.share * 100))%").font(.caption2).foregroundStyle(ChartColors.text)
                    }
            }
            .chartForegroundStyleScale(["Under 150K": palette.muted, "150K+ context": palette.second])
            .chartLegend(position: .top, alignment: .leading)
            .chartYAxis { PercentAxis() }
            .frame(height: 230)
        } else {
            EmptyNote(text: "Loading…")
        }
    }
}

/// 5-hour windows of the last 30 days as columns, oldest first; near-limit windows in the second color.
/// Click or drag across the chart to read a window's start and use.
struct FiveHourWindowsChart: View {
    var profile: UsageProfile?
    @Environment(\.palette) private var palette
    @State private var selected: Double?

    var body: some View {
        if let p = profile, !p.fiveHourBlocks.isEmpty {
            let blocks = p.fiveHourBlocks
            let calibrated = p.fiveHourCalibrated
            let values = blocks.map { calibrated ? ($0.estimatedPercent ?? 0) : $0.costUsd }
            let near = calibrated && values.contains { $0 >= 90 }
            CardHeader(calibrated
                       ? "5-hour windows · last \(UsageProfile.lookbackDays) days · estimated % of the 5-hour limit"
                       : "5-hour windows · last \(UsageProfile.lookbackDays) days · API-price estimate")
            Chart {
                ForEach(Array(values.enumerated()), id: \.offset) { i, v in
                    BarMark(x: .value("Window", Double(i)), y: .value("Use", v), width: .ratio(0.7))
                        .foregroundStyle(by: .value("Kind", near ? (v >= 90 ? "90%+ (near limit)" : "Under 90%") : "Usage"))
                        .cornerRadius(2)
                        .opacity(selectedIndex == nil || selectedIndex == i ? 1 : 0.45)
                }
                if calibrated {
                    RuleMark(y: .value("Limit", 100))
                        .foregroundStyle(ChartColors.text)
                        .annotation(position: .top, alignment: .leading) { Text("5-hour limit").font(.caption2).foregroundStyle(ChartColors.text) }
                }
                if let s = selectedIndex, blocks.indices.contains(s) {
                    RuleMark(x: .value("Window", Double(s)))
                        .foregroundStyle(.clear)
                        .annotation(position: .top, overflowResolution: .init(x: .fit(to: .chart), y: .disabled)) {
                            let when = DateText.format(blocks[s].start, "EEE MMM d, HH:mm")
                            let use = calibrated ? "\(Fmt.n0(values[s]))% of the 5-hour limit" : Formatting.compactUsd(values[s])
                            Text("\(when) · \(use) · \(blocks[s].turns) turns")
                                .font(.caption)
                                .padding(6)
                                .background(.regularMaterial, in: RoundedRectangle(cornerRadius: 6))
                        }
                }
            }
            .chartForegroundStyleScale(domain: near ? ["Under 90%", "90%+ (near limit)"] : ["Usage"],
                                       range: near ? [palette.lead, palette.second] : [palette.lead])
            .chartLegend(near ? .visible : .hidden)
            .chartLegend(position: .top, alignment: .leading)
            .chartXSelection(value: $selected)
            .chartXScale(domain: -0.5...(Double(blocks.count) - 0.5))
            .chartXAxis {
                // One label per day boundary is enough to place a window in time.
                AxisMarks(values: dayStarts(blocks).map(Double.init)) { value in
                    AxisValueLabel {
                        if let v = value.as(Double.self), blocks.indices.contains(Int(v)) { Text(DateText.format(blocks[Int(v)].start, "MMM d")) }
                    }
                }
            }
            .chartYScale(domain: 0...(calibrated ? 110 : max(1, (values.max() ?? 1) * 1.1)))
            .chartYAxis {
                if calibrated {
                    PercentAxis()
                } else {
                    AxisMarks { value in
                        AxisGridLine().foregroundStyle(ChartColors.grid)
                        AxisValueLabel { if let v = value.as(Double.self) { Text("$\(Fmt.n0(v))") } }
                    }
                }
            }
            .frame(height: 260)
        } else {
            CardHeader("5-hour windows · last \(UsageProfile.lookbackDays) days")
            EmptyNote(text: "No 5-hour windows in the last 30 days.")
        }
    }

    private var selectedIndex: Int? { selected.map { Int($0.rounded()) } }

    /// Indices of the first window of each day, thinned to about eight labels.
    private func dayStarts(_ blocks: [WindowBlock]) -> [Int] {
        let clock = LocalClock.current
        var starts: [Int] = []
        var lastDay: Date?
        for (i, b) in blocks.enumerated() {
            let day = clock.day(b.start)
            if day != lastDay { starts.append(i); lastDay = day }
        }
        let step = max(1, Int((Double(starts.count) / 8).rounded(.up)))
        return starts.enumerated().filter { $0.offset % step == 0 }.map(\.element)
    }
}
