import Charts
import ClaudeMirrorCore
import SwiftUI

/// Projects, sessions and models under one sidebar item, switched with a segmented control.
struct BreakdownView: View {
    enum Tab: String, CaseIterable, Identifiable {
        case projects = "Projects", sessions = "Sessions", models = "Models"
        var id: String { rawValue }
    }

    // Survives leaving and coming back to the Breakdown item.
    @AppStorage("breakdownTab") private var tab: Tab = .projects

    var body: some View {
        Group {
            switch tab {
            case .projects: ProjectsTab()
            case .sessions: SessionsTab()
            case .models: ModelsTab()
            }
        }
        .toolbar {
            ToolbarItem(placement: .principal) {
                Picker("Breakdown", selection: $tab) {
                    ForEach(Tab.allCases) { Text($0.rawValue).tag($0) }
                }
                .pickerStyle(.segmented)
                .labelsHidden()
                .frame(width: 280)
            }
        }
    }
}

// MARK: Shared breakdown data

/// Last-30-day cost per entity: the top five by name, the rest folded into "Other" (categorical
/// colors are never cycled). The donut and the daily chart use the same order, so a color means
/// the same entity in both.
struct EntityBreakdown {
    struct Entity: Identifiable {
        var id: String { name }
        var name: String
        var cost: Double
        var color: Color
        var byDay: [Date: Double]
    }

    var entities: [Entity]
    var days: [Date]
    var total: Double

    static let topEntities = 5

    init(snapshot: UsageSnapshot?, cost: CostEstimator, palette: Palette, key: (UsageRecord) -> String) {
        let clock = LocalClock.current
        let asOf = snapshot?.asOf ?? Date()
        let from = clock.addDays(-29, to: clock.day(asOf))
        days = (0..<30).map { clock.addDays($0, to: from) }
        let recent = (snapshot?.records ?? []).filter { clock.day($0.timestamp) >= from && !$0.model.hasPrefix("<") }

        var groups: [(name: String, cost: Double, items: [UsageRecord])] = []
        var index: [String: Int] = [:]
        for r in recent {
            let name = key(r)
            let k = name.lowercased()
            if let i = index[k] {
                groups[i].items.append(r)
                groups[i].cost += cost.cost(r)
            } else {
                index[k] = groups.count
                groups.append((name, cost.cost(r), [r]))
            }
        }
        groups = groups.filter { $0.cost > 0 }.sorted { $0.cost > $1.cost }
        total = groups.reduce(0) { $0 + $1.cost }

        func byDay(_ items: [UsageRecord]) -> [Date: Double] {
            items.reduce(into: [:]) { $0[clock.day($1.timestamp), default: 0] += cost.cost($1) }
        }
        var entities = groups.prefix(Self.topEntities).enumerated().map { i, g in
            Entity(name: g.name, cost: g.cost, color: palette.categorical[i], byDay: byDay(g.items))
        }
        let rest = groups.dropFirst(Self.topEntities)
        if !rest.isEmpty {
            entities.append(Entity(name: "Other (\(rest.count))", cost: rest.reduce(0) { $0 + $1.cost }, color: palette.muted,
                                   byDay: byDay(rest.flatMap(\.items))))
        }
        self.entities = entities
    }

    var domain: [String] { entities.map(\.name) }
    var range: [Color] { entities.map(\.color) }
}

/// Donut of each entity's share of estimated cost, legend on the right.
struct ShareDonut: View {
    var breakdown: EntityBreakdown

    var body: some View {
        if breakdown.entities.isEmpty {
            EmptyNote(text: "No priced usage in the last 30 days.")
        } else {
            Chart(breakdown.entities) { e in
                SectorMark(angle: .value("Cost", e.cost), innerRadius: .ratio(0.58), angularInset: 1.5)
                    .foregroundStyle(by: .value("Name", e.name))
                    .cornerRadius(3)
            }
            .chartForegroundStyleScale(domain: breakdown.domain, range: breakdown.range)
            .chartLegend(position: .trailing, alignment: .center) {
                VStack(alignment: .leading, spacing: 4) {
                    ForEach(breakdown.entities) { e in
                        HStack(spacing: 6) {
                            Circle().fill(e.color).frame(width: 8, height: 8)
                            Text(e.name).lineLimit(1).truncationMode(.middle)
                            Spacer(minLength: 4)
                            Text(Fmt.percent(breakdown.total > 0 ? e.cost / breakdown.total : 0)).foregroundStyle(.secondary).monospacedDigit()
                        }
                        .font(.caption)
                        .help("\(e.name): \(Formatting.compactUsd(e.cost))")
                    }
                }
                .frame(maxWidth: 200)
            }
            .frame(height: 250)
        }
    }
}

/// Daily estimated cost over 30 days, stacked by entity.
struct DailyStackChart: View {
    var breakdown: EntityBreakdown

    private struct Point: Identifiable {
        var id: String { name + "\(day.timeIntervalSince1970)" }
        var day: Date
        var name: String
        var cost: Double
    }

    var body: some View {
        let points = breakdown.entities.flatMap { e in breakdown.days.map { Point(day: $0, name: e.name, cost: e.byDay[$0] ?? 0) } }
        Chart(points) { p in
            BarMark(x: .value("Day", p.day, unit: .day), y: .value("Cost", p.cost))
                .foregroundStyle(by: .value("Name", p.name))
        }
        .chartForegroundStyleScale(domain: breakdown.domain, range: breakdown.range)
        .chartLegend(position: .top, alignment: .leading)
        .chartXAxis {
            AxisMarks(values: .stride(by: .day, count: 5)) { _ in
                AxisValueLabel(format: .dateTime.month(.abbreviated).day())
            }
        }
        .chartYAxis {
            AxisMarks { value in
                AxisGridLine().foregroundStyle(ChartColors.grid)
                AxisValueLabel { if let v = value.as(Double.self) { Text(Formatting.compactUsd(v)) } }
            }
        }
        .frame(height: 250)
    }
}

/// A plain table built from a grid, for tables that sit inside a scrolling page.
struct GridTable: View {
    var headers: [String]
    var rows: [[(String, String?)]]

    var body: some View {
        Card(padding: 12) {
            Grid(alignment: .leading, horizontalSpacing: 16, verticalSpacing: 8) {
                GridRow {
                    ForEach(Array(headers.enumerated()), id: \.offset) { i, h in
                        Text(h).font(.caption.weight(.semibold)).foregroundStyle(.secondary)
                            .gridColumnAlignment(i == 0 ? .leading : .trailing)
                    }
                }
                Divider()
                ForEach(Array(rows.enumerated()), id: \.offset) { _, row in
                    GridRow {
                        ForEach(Array(row.enumerated()), id: \.offset) { i, cell in
                            VStack(alignment: i == 0 ? .leading : .trailing, spacing: 1) {
                                Text(cell.0).monospacedDigit()
                                if let sub = cell.1 {
                                    Text(sub).font(.caption).foregroundStyle(.secondary).lineLimit(1).truncationMode(.middle)
                                }
                            }
                            .help(cell.1 ?? "")
                        }
                    }
                }
            }
            .textSelection(.enabled)
        }
    }
}

// MARK: Projects

struct ProjectsTab: View {
    @EnvironmentObject private var model: AppModel
    @Environment(\.palette) private var palette

    var body: some View {
        let breakdown = EntityBreakdown(snapshot: model.snapshot, cost: model.engine.cost, palette: palette, key: UsageProfile.projectName)
        Page {
            Detail("Charts cover the last 30 days at API list prices · the table is all time")
            HStack(alignment: .top, spacing: 12) {
                Card {
                    CardHeader("Share of est. cost")
                    ShareDonut(breakdown: breakdown)
                }
                Card {
                    CardHeader("Models per project · share of all usage")
                    ModelsPerProjectChart(profile: model.profile)
                }
            }
            Card {
                CardHeader("Daily est. cost by project")
                DailyStackChart(breakdown: breakdown)
            }
            GridTable(headers: ["Project", "Tokens", "Est. cost", "Sessions", "Last used"],
                      rows: (model.snapshot?.projects ?? []).map { p in
                          [(p.displayName, p.fullPath),
                           (Formatting.compactTokens(p.totals.total), nil),
                           (p.hasUnknownCost ? "n/a" : Formatting.compactUsd(p.estimatedCostUsd), nil),
                           (String(p.sessions), nil),
                           (DateText.format(p.lastUsed, "yyyy-MM-dd HH:mm"), nil)]
                      })
        }
    }
}

/// Top six projects as horizontal bars of their share of all usage, split by model family.
struct ModelsPerProjectChart: View {
    var profile: UsageProfile?
    @Environment(\.palette) private var palette

    private struct Part: Identifiable {
        var id: String { project + family }
        var project: String
        var family: String
        var share: Double
    }

    var body: some View {
        let top = Array((profile?.projects ?? []).prefix(6))
        if top.isEmpty {
            EmptyNote(text: "No usage in the last 30 days.")
        } else {
            let parts = top.flatMap { x -> [Part] in
                let name = x.name.count > 18 ? String(x.name.prefix(17)) + "…" : x.name
                return [Part(project: name, family: "Opus", share: x.share * x.opusShare * 100),
                        Part(project: name, family: "Sonnet", share: x.share * x.sonnetShare * 100),
                        Part(project: name, family: "Other", share: x.share * max(0, 1 - x.opusShare - x.sonnetShare) * 100)]
            }
            Chart(parts) { p in
                BarMark(x: .value("Share", p.share), y: .value("Project", p.project), height: .ratio(0.6))
                    .foregroundStyle(by: .value("Model", p.family))
            }
            .chartForegroundStyleScale(["Opus": palette.categorical[0], "Sonnet": palette.categorical[1], "Other": palette.categorical[2]])
            .chartLegend(position: .top, alignment: .leading)
            .chartXAxis {
                AxisMarks { value in
                    AxisGridLine().foregroundStyle(ChartColors.grid)
                    AxisValueLabel { if let v = value.as(Double.self) { Text("\(Fmt.n0(v))%") } }
                }
            }
            .frame(height: CGFloat(70 + top.count * 34))
        }
    }
}

// MARK: Sessions

struct SessionRow: Identifiable {
    var id: String
    var title: String
    var meta: String
    var started: Date
    var duration: TimeInterval
    var turns: Int
    var tools: Int
    var tokens: Int
    var detail: String
    var cost: Double
    var costText: String
    var searchText: String
}

struct SessionsTab: View {
    @EnvironmentObject private var model: AppModel
    @State private var filter = ""
    @State private var sortOrder = [KeyPathComparator(\SessionRow.started, order: .reverse)]
    @State private var selection = Set<SessionRow.ID>()

    var body: some View {
        let all = rows()
        let shown = (filter.isEmpty ? all : all.filter { $0.searchText.localizedCaseInsensitiveContains(filter) }).sorted(using: sortOrder)
        let asOf = model.snapshot?.asOf ?? Date()
        let recent = (model.snapshot?.sessions ?? []).filter { $0.startedAt >= asOf.addingTimeInterval(-30 * 86_400) }

        VStack(alignment: .leading, spacing: 12) {
            Detail("Every session, all time · averages cover the last 30 days")
            HStack(spacing: 12) {
                KpiCard(title: "Sessions · last 30 days", value: Fmt.grouped(recent.count),
                        note: "\(Fmt.grouped(model.snapshot?.sessions.count ?? 0)) all time")
                KpiCard(title: "Average length",
                        value: recent.isEmpty ? "–" : AppModel.durationText(recent.map(\.duration).reduce(0, +) / Double(recent.count)),
                        note: "first to last turn")
                KpiCard(title: "Average turns",
                        value: recent.isEmpty ? "–" : Fmt.grouped(Double(recent.map(\.messages).reduce(0, +)) / Double(recent.count)),
                        note: "Claude responses per session")
                KpiCard(title: "Average est. cost",
                        value: recent.isEmpty ? "–" : Formatting.compactUsd(recent.map(\.estimatedCostUsd).reduce(0, +) / Double(recent.count)),
                        note: "per session, API list price")
            }

            Table(shown, selection: $selection, sortOrder: $sortOrder) {
                TableColumn("Session", value: \.title) { row in
                    VStack(alignment: .leading, spacing: 1) {
                        Text(row.title).fontWeight(.semibold).lineLimit(1)
                        Text(row.meta).font(.caption).foregroundStyle(.secondary).lineLimit(1)
                    }
                    .help(row.id)
                }
                .width(min: 220, ideal: 360)
                TableColumn("Started", value: \.started) { Text(DateText.format($0.started, "MMM d, HH:mm")).monospacedDigit() }
                    .width(min: 90, ideal: 110)
                TableColumn("Length", value: \.duration) { Text(AppModel.durationText($0.duration)).monospacedDigit() }
                    .width(min: 60, ideal: 70)
                TableColumn("Turns", value: \.turns) { Text(Fmt.grouped($0.turns)).monospacedDigit() }
                    .width(min: 50, ideal: 60)
                TableColumn("Tools", value: \.tools) { Text(Fmt.grouped($0.tools)).monospacedDigit().help("Tool calls Claude made") }
                    .width(min: 50, ideal: 60)
                TableColumn("Tokens", value: \.tokens) { row in
                    VStack(alignment: .leading, spacing: 1) {
                        Text(Formatting.compactTokens(row.tokens)).monospacedDigit()
                        Text(row.detail).font(.caption).foregroundStyle(.secondary).lineLimit(1)
                    }
                }
                .width(min: 120, ideal: 170)
                TableColumn("Est. cost", value: \.cost) { Text($0.costText).monospacedDigit() }
                    .width(min: 60, ideal: 80)
            }
            .tableStyle(.inset(alternatesRowBackgrounds: true))
            .contextMenu(forSelectionType: SessionRow.ID.self) { ids in
                if let id = ids.first {
                    Button("Copy Session ID") {
                        NSPasteboard.general.clearContents()
                        NSPasteboard.general.setString(id, forType: .string)
                    }
                }
            }
        }
        .padding(20)
        .searchable(text: $filter, placement: .toolbar, prompt: "Filter by title, project, branch, model…")
    }

    private func rows() -> [SessionRow] {
        (model.snapshot?.sessions ?? []).map { s in
            let shortId = String(s.sessionId.prefix(8))
            let meta = [s.projectDisplayName, s.gitBranch.map { "⎇ " + $0 }, AppModel.shortModel(s.primaryModel), shortId]
                .compactMap { $0 }.filter { !$0.isEmpty }
            let cacheRead = s.totals.total > 0 ? Double(s.totals.cacheRead) / Double(s.totals.total) : 0
            return SessionRow(
                id: s.sessionId,
                title: s.title ?? "Untitled session",
                meta: meta.joined(separator: "  ·  "),
                started: s.startedAt,
                duration: s.duration,
                turns: s.messages,
                tools: s.toolCalls,
                tokens: s.totals.total,
                detail: "peak ctx \(Formatting.compactTokens(s.peakContextTokens)) · \(Fmt.percent(cacheRead)) cache",
                cost: s.hasUnknownCost ? -1 : s.estimatedCostUsd,
                costText: s.hasUnknownCost ? "n/a" : Formatting.compactUsd(s.estimatedCostUsd),
                searchText: [s.title, s.projectDisplayName, s.gitBranch, s.primaryModel, s.sessionId].compactMap { $0 }.joined(separator: " "))
        }
    }
}

// MARK: Models

struct ModelsTab: View {
    @EnvironmentObject private var model: AppModel
    @Environment(\.palette) private var palette

    var body: some View {
        let breakdown = EntityBreakdown(snapshot: model.snapshot, cost: model.engine.cost, palette: palette) { AppModel.shortModel($0.model) }
        let models = (model.snapshot?.models ?? []).filter { !$0.model.hasPrefix("<") && $0.totals.total > 0 }
        let grand = max(1, (model.snapshot?.models ?? []).reduce(0) { $0 + $1.totals.total })
        Page {
            Detail("Charts cover the last 30 days at API list prices · the table is all time")
            HStack(alignment: .top, spacing: 12) {
                Card {
                    CardHeader("Share of est. cost")
                    ShareDonut(breakdown: breakdown)
                }
                Card {
                    CardHeader("Average est. cost per turn")
                    CostPerTurnChart(snapshot: model.snapshot, cost: model.engine.cost)
                }
            }
            Card {
                CardHeader("Daily est. cost by model")
                DailyStackChart(breakdown: breakdown)
            }
            GridTable(headers: ["Model", "Tokens", "Share", "Est. cost"],
                      rows: models.map { m in
                          [(m.model, nil),
                           (Formatting.compactTokens(m.totals.total), nil),
                           (Fmt.percent(Double(m.totals.total) / Double(grand)), nil),
                           (m.hasUnknownCost ? "n/a" : Formatting.compactUsd(m.estimatedCostUsd), nil)]
                      })
        }
    }
}

/// Average estimated cost per turn by model over 30 days, most expensive on top.
struct CostPerTurnChart: View {
    var snapshot: UsageSnapshot?
    var cost: CostEstimator
    @Environment(\.palette) private var palette

    private struct Item: Identifiable {
        var id: String { name }
        var name: String
        var perTurn: Double
        var turns: Int
    }

    var body: some View {
        let clock = LocalClock.current
        let from = clock.addDays(-29, to: clock.day(snapshot?.asOf ?? Date()))
        let recent = (snapshot?.records ?? []).filter { clock.day($0.timestamp) >= from && !$0.model.hasPrefix("<") }
        let items = Dictionary(grouping: recent) { AppModel.shortModel($0.model) }
            .map { Item(name: $0.key, perTurn: $0.value.reduce(0) { $0 + cost.cost($1) } / Double($0.value.count), turns: $0.value.count) }
            .filter { $0.perTurn > 0 }
            .sorted { $0.perTurn > $1.perTurn }
            .prefix(8)
        if items.isEmpty {
            EmptyNote(text: "No priced usage in the last 30 days.")
        } else {
            Chart(Array(items)) { m in
                BarMark(x: .value("Per turn", m.perTurn), y: .value("Model", m.name), height: .ratio(0.6))
                    .foregroundStyle(palette.lead)
                    .cornerRadius(4)
                    .annotation(position: .trailing) {
                        Text("\(Formatting.compactUsd(m.perTurn)) · \(Fmt.grouped(m.turns)) turns").font(.caption2).foregroundStyle(ChartColors.text)
                    }
            }
            .chartXAxis {
                AxisMarks { value in
                    AxisGridLine().foregroundStyle(ChartColors.grid)
                    AxisValueLabel { if let v = value.as(Double.self) { Text(Formatting.compactUsd(v)) } }
                }
            }
            .frame(height: CGFloat(60 + items.count * 34))
        }
    }
}
