import Foundation

/// One billable assistant response extracted from a transcript line.
public struct UsageRecord: Hashable, Sendable {
    public var timestamp: Date
    public var sessionId: String
    public var uuid: String
    public var sessionCwd: String?
    public var projectFolder: String
    public var model: String
    public var inputTokens: Int
    public var outputTokens: Int
    public var cacheCreationTokens: Int
    public var cacheReadTokens: Int
    public var gitBranch: String?
    public var toolCalls: Int
    public var responseId: String?

    public init(timestamp: Date, sessionId: String, uuid: String, sessionCwd: String?, projectFolder: String, model: String,
                inputTokens: Int, outputTokens: Int, cacheCreationTokens: Int, cacheReadTokens: Int,
                gitBranch: String? = nil, toolCalls: Int = 0, responseId: String? = nil) {
        self.timestamp = timestamp
        self.sessionId = sessionId
        self.uuid = uuid
        self.sessionCwd = sessionCwd
        self.projectFolder = projectFolder
        self.model = model
        self.inputTokens = inputTokens
        self.outputTokens = outputTokens
        self.cacheCreationTokens = cacheCreationTokens
        self.cacheReadTokens = cacheReadTokens
        self.gitBranch = gitBranch
        self.toolCalls = toolCalls
        self.responseId = responseId
    }

    public var totalTokens: Int { inputTokens + outputTokens + cacheCreationTokens + cacheReadTokens }
}

/// Aggregated token counters. Totals include cache traffic.
public struct UsageTotals: Hashable, Sendable {
    public var input: Int
    public var output: Int
    public var cacheCreation: Int
    public var cacheRead: Int

    public init(input: Int, output: Int, cacheCreation: Int, cacheRead: Int) {
        self.input = input
        self.output = output
        self.cacheCreation = cacheCreation
        self.cacheRead = cacheRead
    }

    public var total: Int { input + output + cacheCreation + cacheRead }

    public static let zero = UsageTotals(input: 0, output: 0, cacheCreation: 0, cacheRead: 0)

    public static func + (a: UsageTotals, b: UsageTotals) -> UsageTotals {
        UsageTotals(input: a.input + b.input, output: a.output + b.output,
                    cacheCreation: a.cacheCreation + b.cacheCreation, cacheRead: a.cacheRead + b.cacheRead)
    }
}

public struct DailyUsage: Hashable, Sendable {
    /// Local start of the day.
    public var date: Date
    public var totals: UsageTotals
    public var estimatedCostUsd: Double
    public var hasUnknownCost: Bool
}

public struct ProjectUsage: Hashable, Sendable {
    public var displayName: String
    public var fullPath: String
    public var totals: UsageTotals
    public var estimatedCostUsd: Double
    public var hasUnknownCost: Bool
    public var sessions: Int
    public var lastUsed: Date
}

public struct ModelUsage: Hashable, Sendable {
    public var model: String
    public var totals: UsageTotals
    public var estimatedCostUsd: Double
    public var hasUnknownCost: Bool
}

public struct SessionSummary: Hashable, Sendable {
    public var sessionId: String
    public var projectDisplayName: String
    public var startedAt: Date
    public var endedAt: Date
    public var messages: Int
    public var totals: UsageTotals
    public var estimatedCostUsd: Double
    public var hasUnknownCost: Bool
    /// Claude Code's generated (or user-set) session title, when the transcript has one.
    public var title: String?
    public var projectFullPath: String = ""
    public var gitBranch: String?
    /// Model that produced the most turns in the session.
    public var primaryModel: String = ""
    public var toolCalls: Int = 0
    /// Largest context (input + cache) seen on a single turn.
    public var peakContextTokens: Int = 0

    public var duration: TimeInterval { endedAt.timeIntervalSince(startedAt) }
}

/// Token usage inside a rolling window ending at "now" (5-hour or 7-day).
public struct WindowUsage: Hashable, Sendable {
    public var label: String
    public var windowStart: Date
    public var totals: UsageTotals
    public var estimatedCostUsd: Double
    public var hasUnknownCost: Bool

    public init(label: String, windowStart: Date, totals: UsageTotals, estimatedCostUsd: Double, hasUnknownCost: Bool) {
        self.label = label
        self.windowStart = windowStart
        self.totals = totals
        self.estimatedCostUsd = estimatedCostUsd
        self.hasUnknownCost = hasUnknownCost
    }
}

public struct UsageSnapshot: Sendable {
    public var asOf: Date
    public var records: [UsageRecord]
    public var daily: [DailyUsage]
    public var projects: [ProjectUsage]
    public var models: [ModelUsage]
    public var sessions: [SessionSummary]
    public var fiveHourWindow: WindowUsage
    public var sevenDayWindow: WindowUsage
    public var grandTotal: UsageTotals
    public var totalEstimatedCostUsd: Double
    public var hasUnknownCost: Bool
    public var userRateLimitTier: String?
    public var organizationRateLimitTier: String?
    public var rateLimits: RateLimitInfo?
}

public enum UsagePressureState: Int, Comparable, Sendable {
    case unknown = 0, ok = 1, warning = 2, high = 3

    public static func < (a: Self, b: Self) -> Bool { a.rawValue < b.rawValue }
}

/// Fraction of budget consumed per window (nil = no budget configured) plus the worst-case state.
public struct UsagePressure: Hashable, Sendable {
    public static let warningThreshold = 0.70
    public static let highThreshold = 0.90

    public var fiveHourFraction: Double?
    public var weeklyFraction: Double?
    public var state: UsagePressureState

    public init(fiveHourFraction: Double?, weeklyFraction: Double?, state: UsagePressureState) {
        self.fiveHourFraction = fiveHourFraction
        self.weeklyFraction = weeklyFraction
        self.state = state
    }

    public static func evaluate(fiveHour: WindowUsage, sevenDay: WindowUsage, fiveHourBudget: Int, weeklyBudget: Int) -> UsagePressure {
        let five = fiveHourBudget > 0 ? min(1.0, Double(fiveHour.totals.total) / Double(fiveHourBudget)) : nil
        let week = weeklyBudget > 0 ? min(1.0, Double(sevenDay.totals.total) / Double(weeklyBudget)) : nil
        return fromFractions(five, week, severity: nil)
    }

    /// Pressure from Claude Code's real rate limits (percent + severity).
    public static func fromRateLimits(_ info: RateLimitInfo) -> UsagePressure {
        let five = info.effectiveFiveHourPercent.map { min(1.0, Double($0) / 100.0) }
        let week = info.effectiveSevenDayPercent.map { min(1.0, Double($0) / 100.0) }
        return fromFractions(five, week, severity: info.drivingLimit?.severity)
    }

    /// The state of a single fraction by the thresholds alone (per-window colors).
    public static func state(forFraction fraction: Double) -> UsagePressureState {
        severityState(nil, fraction)
    }

    private static func fromFractions(_ five: Double?, _ week: Double?, severity: String?) -> UsagePressure {
        var state = UsagePressureState.unknown
        for f in [five, week].compactMap({ $0 }) {
            let s = severityState(severity, f)
            if s > state { state = s }
        }
        return UsagePressure(fiveHourFraction: five, weeklyFraction: week, state: state)
    }

    private static func severityState(_ severity: String?, _ fraction: Double) -> UsagePressureState {
        switch severity {
        case "critical", "locked": return .high
        case "warning": return .warning
        default:
            return fraction >= highThreshold ? .high : fraction >= warningThreshold ? .warning : .ok
        }
    }
}

public enum Formatting {
    public static func compactTokens(_ tokens: Int) -> String {
        switch tokens {
        case 1_000_000_000...: return Fmt.n1(Double(tokens) / 1_000_000_000) + "B"
        case 1_000_000...: return Fmt.n1(Double(tokens) / 1_000_000) + "M"
        case 1_000...: return Fmt.n1(Double(tokens) / 1_000) + "K"
        default: return String(tokens)
        }
    }

    public static func compactUsd(_ usd: Double) -> String {
        switch usd {
        case 1000...: return "$" + Fmt.fixed(usd, 0)
        case 10...: return "$" + Fmt.fixed(usd, 1)
        case 1...: return "$" + Fmt.fixed(usd, 2)
        default: return "$" + Fmt.fixed(usd, 3)
        }
    }
}
