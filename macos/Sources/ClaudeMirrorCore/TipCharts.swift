import Foundation

public enum InsightImpact: Int, Codable, Comparable, Sendable {
    case info = 0, low = 1, medium = 2, high = 3

    public static func < (a: Self, b: Self) -> Bool { a.rawValue < b.rawValue }

    public var name: String {
        switch self {
        case .info: return "Info"
        case .low: return "Low"
        case .medium: return "Medium"
        case .high: return "High"
        }
    }

    public init(from decoder: Decoder) throws {
        let c = try decoder.singleValueContainer()
        if let i = try? c.decode(Int.self) { self = InsightImpact(rawValue: i) ?? .info; return }
        switch (try? c.decode(String.self))?.lowercased() {
        case "high": self = .high
        case "medium": self = .medium
        case "low": self = .low
        default: self = .info
        }
    }

    public func encode(to encoder: Encoder) throws {
        var c = encoder.singleValueContainer()
        try c.encode(name)
    }
}

/// How a tip's numbers are drawn; each form fits a different job.
public enum TipChartKind: String, Codable, CaseIterable, Sendable {
    /// Change over time: weeks, days, hours in order.
    case line
    /// Ranking with names as labels (projects, models), drawn horizontally.
    case bars
    /// A handful of short categories side by side (weekdays).
    case column
    /// Parts of one whole (shares that add up).
    case donut
    /// One number against a target or limit.
    case meter
}

/// A few labeled values, e.g. weeks, weekdays or projects; target draws a reference line.
public struct TipChart: Codable, Hashable, Sendable {
    public var title: String
    public var unit: String
    public var labels: [String]
    public var values: [Double]
    public var target: Double?
    /// Claude's requested form; nil lets `TipCharts.resolve` infer it from the data.
    public var kind: TipChartKind?

    public init(title: String, unit: String, labels: [String], values: [Double], target: Double? = nil, kind: TipChartKind? = nil) {
        self.title = title
        self.unit = unit
        self.labels = labels
        self.values = values
        self.target = target
        self.kind = kind
    }

    enum CodingKeys: String, CodingKey {
        case title = "Title", unit = "Unit", labels = "Labels", values = "Values", target = "Target", kind = "Kind"
    }

    public init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        title = (try? c.decode(String.self, forKey: .title)) ?? ""
        unit = (try? c.decode(String.self, forKey: .unit)) ?? ""
        labels = (try? c.decode([String].self, forKey: .labels)) ?? []
        values = (try? c.decode([Double].self, forKey: .values)) ?? []
        target = try? c.decode(Double.self, forKey: .target)
        kind = (try? c.decode(String.self, forKey: .kind)).flatMap(TipCharts.parse)
    }
}

/// One finding. `detail` says why it matters; `evidence` lists the user's own numbers behind it;
/// `actions` are the concrete steps; `expected` is the payoff. `category` groups the UI:
/// "Utilization", "Cost" or "Habits".
public struct Insight: Codable, Hashable, Sendable {
    public var category: String
    public var title: String
    public var detail: String
    public var impact: InsightImpact
    public var savingsUsd: Double?
    public var evidence: [String] = []
    public var actions: [String] = []
    public var expected: String?
    /// Optional small chart that makes the point at a glance (Claude's tips only).
    public var chart: TipChart?

    public init(_ category: String, _ title: String, _ detail: String, _ impact: InsightImpact, savingsUsd: Double? = nil,
                evidence: [String] = [], actions: [String] = [], expected: String? = nil, chart: TipChart? = nil) {
        self.category = category
        self.title = title
        self.detail = detail
        self.impact = impact
        self.savingsUsd = savingsUsd
        self.evidence = evidence
        self.actions = actions
        self.expected = expected
        self.chart = chart
    }

    enum CodingKeys: String, CodingKey {
        case category = "Category", title = "Title", detail = "Detail", impact = "Impact", savingsUsd = "SavingsUsd"
        case evidence = "Evidence", actions = "Actions", expected = "Expected", chart = "Chart"
    }

    public init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        category = (try? c.decode(String.self, forKey: .category)) ?? "Habits"
        title = (try? c.decode(String.self, forKey: .title)) ?? ""
        detail = (try? c.decode(String.self, forKey: .detail)) ?? ""
        impact = (try? c.decode(InsightImpact.self, forKey: .impact)) ?? .info
        savingsUsd = try? c.decode(Double.self, forKey: .savingsUsd)
        evidence = (try? c.decode([String].self, forKey: .evidence)) ?? []
        actions = (try? c.decode([String].self, forKey: .actions)) ?? []
        expected = try? c.decode(String.self, forKey: .expected)
        chart = try? c.decode(TipChart.self, forKey: .chart)
    }
}

public enum TipCharts {
    public static let maxDonutSlices = 6

    /// The kind to draw: Claude's choice when the data supports it, otherwise inferred from the data's
    /// shape (one value → meter, time-like labels → line, long labels → bars, shares that add up → donut,
    /// short categories → column).
    public static func resolve(_ c: TipChart) -> TipChartKind {
        if let k = c.kind, fits(k, c) { return k }
        if c.values.count == 1 { return .meter }
        if c.values.count >= 3 && c.labels.allSatisfy(isTimeLabel) { return .line }
        if fits(.donut, c) && isWhole(c) { return .donut }
        if (c.labels.map(\.count).max() ?? 0) > 6 || c.values.count > 8 { return .bars }
        return .column
    }

    public static func parse(_ kind: String?) -> TipChartKind? {
        switch kind?.trimmingCharacters(in: .whitespaces).lowercased() {
        case "line": return .line
        case "bars", "bar", "hbar": return .bars
        case "column", "columns": return .column
        case "donut", "pie": return .donut
        case "meter", "gauge", "progress": return .meter
        default: return nil
        }
    }

    private static func fits(_ k: TipChartKind, _ c: TipChart) -> Bool {
        switch k {
        case .meter: return c.values.count == 1
        case .line: return c.values.count >= 3
        case .donut:
            return (2...maxDonutSlices).contains(c.values.count) && c.values.allSatisfy { $0 >= 0 } && c.values.sum > 0 && c.target == nil
        default: return c.values.count >= 2
        }
    }

    /// Shares of a whole: percentages that add up to about 100, or fractions to about 1.
    private static func isWhole(_ c: TipChart) -> Bool {
        let sum = c.values.sum
        return c.unit.trimmingCharacters(in: .whitespaces) == "%"
            ? (95...105).contains(sum)
            : c.values.allSatisfy { $0 <= 1 } && (0.95...1.05).contains(sum)
    }

    // "Sep 4", "2026-09-18", "09/18", "10:00", "06", "W38", "Week 3"
    private static let timeLabel = try! NSRegularExpression(
        pattern: #"^((Jan|Feb|Mar|Apr|May|Jun|Jul|Aug|Sep|Oct|Nov|Dec)[a-z]*\.? \d{1,2}|\d{4}-\d{2}(-\d{2})?|\d{1,2}/\d{1,2}|\d{1,2}(:\d{2})?( ?[ap]m)?|W(eek)? ?\d{1,2})$"#,
        options: [.caseInsensitive])

    private static func isTimeLabel(_ label: String) -> Bool {
        let s = label.trimmingCharacters(in: .whitespaces)
        return timeLabel.firstMatch(in: s, range: NSRange(s.startIndex..., in: s)) != nil
    }
}
