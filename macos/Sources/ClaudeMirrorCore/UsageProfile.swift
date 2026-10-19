import Foundation

/// One 7-day limit window; estimatedPercent is calibrated against real limit readings.
public struct WeekEstimate: Hashable, Sendable {
    public var start: Date
    public var end: Date
    public var costUsd: Double
    public var estimatedPercent: Double?
    public var isCurrent: Bool
}

/// A 5-hour usage window as Claude opens them: it starts with the first message after the previous one expired.
public struct WindowBlock: Hashable, Sendable {
    public var start: Date
    public var turns: Int
    public var costUsd: Double
    public var estimatedPercent: Double?
}

public struct ProjectProfile: Hashable, Sendable {
    public var name: String
    public var sessions: Int
    public var turns: Int
    public var costUsd: Double
    public var share: Double
    public var opusShare: Double
    public var avgContextTokens: Int
    public var peakContextTokens: Int
    public var sonnetShare: Double
}

/// Turns whose context (input + cache) falls in [minTokens, maxTokens), with their share of usage.
public struct ContextBucket: Hashable, Sendable {
    public var label: String
    public var minTokens: Int
    public var maxTokens: Int
    public var turns: Int
    public var costUsd: Double
    public var share: Double
}

/// Derived usage statistics shared by the rule-based insights and the summary sent to Claude:
/// calibrated weekly/5-hour utilization history, working rhythm and a per-project profile. Costs are
/// API list-price estimates and serve as the proxy for limit consumption: the cost spent in a window
/// divided by its real percent gives "dollars per percent", which converts other windows to percents.
/// Remembered readings (`Calibration`) are preferred; the current window is the fallback.
public struct UsageProfile: Sendable {
    public static let lookbackDays = 30
    public static let fiveHours: TimeInterval = 5 * 3600
    public static let week: TimeInterval = 7 * 86_400
    /// A pause this long ends a "work stretch".
    public static let stretchGap: TimeInterval = 2 * 3600
    /// Below this real percent the reading is too coarse to scale other windows from.
    public static let minCalibrationPercent = 3
    public static let largeContextTokens = 150_000

    private static let buckets: [(label: String, min: Int, max: Int)] = [
        ("<50K", 0, 50_000),
        ("50–150K", 50_000, 150_000),
        ("150–300K", 150_000, 300_000),
        ("300–500K", 300_000, 500_000),
        ("500K+", 500_000, Int.max),
    ]

    public var asOf: Date
    /// Last 30 days, oldest first.
    public var recent: [UsageRecord]
    public var recentCostUsd: Double

    public var weeklyPercent: Int?
    public var weeklyResetsAt: Date?
    public var fiveHourPercent: Int?
    public var fiveHourResetsAt: Date?

    /// Up to 4 completed weeks plus the current one, oldest first (empty without weekly limit data).
    public var weeks: [WeekEstimate]
    /// API-price dollars per percent of the weekly limit (nil without enough data).
    public var weeklyCostPerPercent: Double?
    /// 5-hour windows opened in the last 30 days, oldest first.
    public var fiveHourBlocks: [WindowBlock]
    public var fiveHourCalibrated: Bool

    /// Turns per local hour of day (24) and per weekday, Monday first (7).
    public var turnsByHour: [Int]
    public var turnsByWeekday: [Int]
    /// [weekday Monday-first][local hour] turn counts.
    public var turnsByWeekdayHour: [[Int]]
    public var contextBuckets: [ContextBucket]
    /// Cost-weighted shares of the last 30 days.
    public var opusShare: Double
    public var largeContextShare: Double
    public var activeDays: Int
    public var idleDays: Int
    /// Most common local hour a work stretch starts, and the average stretch length.
    public var commonStartHour: Int?
    public var avgStretchHours: Double
    public var stretches: Int

    /// Projects by usage, largest first.
    public var projects: [ProjectProfile]

    public var currentWeek: WeekEstimate? { weeks.last { $0.isCurrent } }
    public var completedWeeks: [WeekEstimate] { weeks.filter { !$0.isCurrent && $0.estimatedPercent != nil } }

    /// Start of the limit week containing `now`. Resets repeat every 7 days, so a reset time that has
    /// already passed (limit data from an old cache) is rolled forward.
    public static func weekStart(now: Date, reset: Date) -> Date {
        if reset > now {
            return reset.addingTimeInterval(-week * (reset.timeIntervalSince(now) / week).rounded(.up))
        }
        return reset.addingTimeInterval(week * (now.timeIntervalSince(reset) / week).rounded(.down))
    }

    public static func contextTokens(_ r: UsageRecord) -> Int { r.inputTokens + r.cacheReadTokens + r.cacheCreationTokens }

    public static func projectName(_ r: UsageRecord) -> String {
        TranscriptLoader.friendlyName(r.sessionCwd ?? TranscriptLoader.decodeProjectFolder(r.projectFolder))
    }

    public static func isOpus(_ r: UsageRecord) -> Bool { r.model.lowercased().contains("opus") }

    public static func build(_ s: UsageSnapshot, cost estimator: CostEstimator, calibration: Calibration? = nil) -> UsageProfile {
        let now = s.asOf
        let clock = LocalClock.current
        let cost = estimator.cost
        let all = s.records.stableSorted { $0.timestamp < $1.timestamp }
        let from = now.addingTimeInterval(-Double(lookbackDays) * 86_400)
        let recent = all.filter { $0.timestamp >= from }

        let rl = s.rateLimits
        let weeklyPct = rl?.effectiveSevenDayPercent
        let weeklyReset = rl?.effectiveSevenDayResetsAt
        let fivePct = rl?.effectiveFiveHourPercent
        let fiveReset = rl?.effectiveFiveHourResetsAt
        // The percents describe usage up to when they were fetched, which can be minutes before `now`.
        let readAt = rl.map { $0.fetchedAt < now ? $0.fetchedAt : now } ?? now

        // Rhythm.
        var byHour = [Int](repeating: 0, count: 24)
        var byWeekday = [Int](repeating: 0, count: 7)
        var grid = [[Int]](repeating: [Int](repeating: 0, count: 24), count: 7)
        for r in recent {
            let wd = clock.weekdayIndex(r.timestamp)
            let h = clock.hour(r.timestamp)
            byHour[h] += 1
            byWeekday[wd] += 1
            grid[wd][h] += 1
        }
        let recentCost = recent.sum(cost)
        let activeDays = Set(recent.map { clock.day($0.timestamp) }).count
        let spanDays = recent.isEmpty ? 0 : min(lookbackDays, Int((now.timeIntervalSince(recent[0].timestamp) / 86_400).rounded(.up)))

        var stretchStarts: [Date] = []
        var stretchHours: [Double] = []
        var i = 0
        while i < recent.count {
            if i > 0 && recent[i].timestamp.timeIntervalSince(recent[i - 1].timestamp) < stretchGap { i += 1; continue }
            var j = i
            while j + 1 < recent.count && recent[j + 1].timestamp.timeIntervalSince(recent[j].timestamp) < stretchGap { j += 1 }
            stretchStarts.append(recent[i].timestamp)
            stretchHours.append(recent[j].timestamp.timeIntervalSince(recent[i].timestamp) / 3600)
            i += 1
        }
        let commonStart: Int? = stretchStarts.count >= 3
            ? stretchStarts.orderedGroups { clock.hour($0) }
                .sorted { $0.items.count != $1.items.count ? $0.items.count > $1.items.count : $0.key < $1.key }
                .first?.key
            : nil

        var weeklyPerPercent: Double?
        let weeks = buildWeeks(all, now: now, readAt: readAt, pct: weeklyPct, reset: weeklyReset, cost: cost,
                               remembered: calibration?.weeklyDollarsPerPercent, perPercent: &weeklyPerPercent)
        var calibrated = false
        let blocks = buildBlocks(all, now: now, readAt: readAt, pct: fivePct, reset: fiveReset, cost: cost,
                                 remembered: calibration?.fiveHourDollarsPerPercent, calibrated: &calibrated)

        return UsageProfile(
            asOf: now, recent: recent, recentCostUsd: recentCost,
            weeklyPercent: weeklyPct, weeklyResetsAt: weeklyReset, fiveHourPercent: fivePct, fiveHourResetsAt: fiveReset,
            weeks: weeks, weeklyCostPerPercent: weeklyPerPercent, fiveHourBlocks: blocks, fiveHourCalibrated: calibrated,
            turnsByHour: byHour, turnsByWeekday: byWeekday, turnsByWeekdayHour: grid,
            contextBuckets: buildContextBuckets(recent, cost, recentCost),
            opusShare: recentCost > 0 ? recent.filter(isOpus).sum(cost) / recentCost : 0,
            largeContextShare: recentCost > 0 ? recent.filter { contextTokens($0) >= largeContextTokens }.sum(cost) / recentCost : 0,
            activeDays: activeDays, idleDays: max(0, spanDays - activeDays),
            commonStartHour: commonStart,
            avgStretchHours: stretchHours.average,
            stretches: stretchStarts.count,
            projects: buildProjects(recent, cost))
    }

    private static func buildWeeks(_ all: [UsageRecord], now: Date, readAt: Date, pct: Int?, reset: Date?, cost: (UsageRecord) -> Double,
                                   remembered: Double?, perPercent: inout Double?) -> [WeekEstimate] {
        perPercent = nil
        guard let pct, let reset, reset > now, let first = all.first else { return [] }
        let currentStart = reset.addingTimeInterval(-week)
        let currentCost = all.filter { $0.timestamp >= currentStart && $0.timestamp <= now }.sum(cost)
        let readCost = all.filter { $0.timestamp >= currentStart && $0.timestamp <= readAt }.sum(cost)
        perPercent = remembered ?? (pct >= minCalibrationPercent && readCost > 0 ? readCost / Double(pct) : nil)

        var weeks: [WeekEstimate] = []
        for i in stride(from: 4, through: 1, by: -1) {
            let start = currentStart.addingTimeInterval(-week * Double(i))
            let end = start.addingTimeInterval(week)
            if end <= first.timestamp { continue } // before Claude Code was in use
            let c = all.filter { $0.timestamp >= start && $0.timestamp < end }.sum(cost)
            weeks.append(WeekEstimate(start: start, end: end, costUsd: c, estimatedPercent: perPercent.map { min(100, c / $0) }, isCurrent: false))
        }
        weeks.append(WeekEstimate(start: currentStart, end: now, costUsd: currentCost, estimatedPercent: Double(pct), isCurrent: true))
        return weeks
    }

    private static func buildBlocks(_ all: [UsageRecord], now: Date, readAt: Date, pct: Int?, reset: Date?, cost: (UsageRecord) -> Double,
                                    remembered: Double?, calibrated: inout Bool) -> [WindowBlock] {
        var perPercent = remembered
        // The real window currently open, when the limits report one.
        let openStart: Date? = (pct != nil && reset.map { $0 > now } == true) ? reset!.addingTimeInterval(-fiveHours) : nil
        if perPercent == nil, let pct, pct >= minCalibrationPercent, let os = openStart {
            let c = all.filter { $0.timestamp >= os && $0.timestamp <= readAt }.sum(cost)
            if c > 0 { perPercent = c / Double(pct) }
        }
        calibrated = perPercent != nil
        // A window can't exceed its limit, so an estimate above 100 only means the calibration is low.
        func estimate(_ sum: Double) -> Double? { perPercent.map { min(100, sum / $0) } }

        var blocks: [WindowBlock] = []
        var start: Date?
        var turns = 0
        var sum = 0.0
        let from = now.addingTimeInterval(-Double(lookbackDays) * 86_400)
        for r in all where r.timestamp >= from {
            if start == nil || r.timestamp >= start!.addingTimeInterval(fiveHours) {
                if let st = start { blocks.append(WindowBlock(start: st, turns: turns, costUsd: sum, estimatedPercent: estimate(sum))) }
                start = r.timestamp
                turns = 0
                sum = 0
            }
            turns += 1
            sum += cost(r)
        }
        // The open window shows its real percent, so it agrees with the limit readout.
        if let last = start {
            let real = calibrated && openStart.map { last >= $0 } == true ? pct.map(Double.init) : estimate(sum)
            blocks.append(WindowBlock(start: last, turns: turns, costUsd: sum, estimatedPercent: real))
        }
        return blocks
    }

    private static func buildProjects(_ recent: [UsageRecord], _ cost: (UsageRecord) -> Double) -> [ProjectProfile] {
        let total = max(1e-9, recent.sum(cost))
        return recent.orderedGroups { projectName($0).lowercased() }
            .map { g -> ProjectProfile in
                let items = g.items
                let c = items.sum(cost)
                return ProjectProfile(
                    name: projectName(items[0]),
                    sessions: Set(items.map(\.sessionId)).count,
                    turns: items.count,
                    costUsd: c,
                    share: c / total,
                    opusShare: c > 0 ? items.filter(isOpus).sum(cost) / c : 0,
                    avgContextTokens: items.map { Double(contextTokens($0)) }.average.isFinite ? Int(items.map { Double(contextTokens($0)) }.average) : 0,
                    peakContextTokens: items.map(contextTokens).max() ?? 0,
                    sonnetShare: c > 0 ? items.filter { $0.model.lowercased().contains("sonnet") }.sum(cost) / c : 0)
            }
            .stableSorted { $0.costUsd > $1.costUsd }
    }

    private static func buildContextBuckets(_ recent: [UsageRecord], _ cost: (UsageRecord) -> Double, _ total: Double) -> [ContextBucket] {
        buckets.map { b in
            let inBucket = recent.filter { contextTokens($0) >= b.min && contextTokens($0) < b.max }
            let c = inBucket.sum(cost)
            return ContextBucket(label: b.label, minTokens: b.min, maxTokens: b.max, turns: inBucket.count, costUsd: c, share: total > 0 ? c / total : 0)
        }
    }
}
