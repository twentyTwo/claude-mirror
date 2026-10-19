import Foundation

public enum HeadroomStatus: Sendable { case onTrack, room, overpacing, exhausted }

/// Where the current week stands: what's left, how fast it's going, and what a typical day of yours costs.
public struct WeeklyHeadroom: Sendable {
    public var usedPercent: Double
    public var elapsedFraction: Double
    public var resetsAt: Date
    public var left: TimeInterval
    public var projectedPercent: Double?
    public var typicalDayPercent: Double?
    public var perDayToFill: Double
    public var status: HeadroomStatus
    public var headline: String
    public var guidance: String
}

/// Average usage on one weekday; avgPercent is a share of the weekly limit when calibrated.
public struct WeekdayUsage: Hashable, Sendable {
    public var label: String
    public var avgCostUsd: Double
    public var avgPercent: Double?
    public var share: Double
}

/// Usage per weekday, Monday first, with the heaviest and lightest day.
public struct WeekdayPattern: Sendable {
    public var days: [WeekdayUsage]
    public var heaviest: Int
    public var lightest: Int
    public var headline: String
    public var guidance: String
}

/// The longest daily stretch of hours with (almost) no Claude Code activity.
public struct QuietHours: Sendable {
    public var startHour: Int
    public var hours: Int
    public var windowsPerActiveDay: Double
    public var headline: String
    public var guidance: String
}

/// Median and upper-quartile context size at a given turn number across sessions.
public struct ContextPoint: Hashable, Sendable {
    public var turn: Int
    public var median: Int
    public var upper: Int
}

/// When to start a fresh context, what staying too long costs, and how to hand off.
public struct ContextGuide: Sendable {
    public var freshAtTokens: Int
    public var medianTurnsToFresh: Int?
    public var costMultiplier: Double?
    public var sessionsPastFresh: Int
    public var turnsPastFresh: Int
    public var shareOfUsagePastFresh: Double
    public var growth: [ContextPoint]
    public var techniques: [String]
    public var headline: String
    public var guidance: String
}

public struct CoachReport: Sendable {
    public var headroom: WeeklyHeadroom?
    public var weekdays: WeekdayPattern?
    public var quiet: QuietHours?
    public var context: ContextGuide?
}

/// Companion view of the usage profile: turns numbers into "how much room is left, when to work,
/// when to schedule, when to start fresh". Percentages of the weekly limit come from the profile's
/// calibration; without live limit data the figures fall back to usage shares.
public enum CoachEngine {
    /// Context size at which a fresh session usually pays off (well before the 150K "heavy" line).
    public static let freshContextTokens = 100_000
    /// An hour with at most this share of turns counts as quiet.
    private static let quietHourShare = 0.01

    public static let freshContextTechniques = [
        "Hand off, then clear: ask \"Write the current state, decisions and next steps to HANDOFF.md\", run /clear, then start with \"Read HANDOFF.md and continue\".",
        "Mid-task and want to keep going? /compact with a focus, e.g. \"/compact keep the API decisions and the failing tests\" — Claude keeps what you name and drops the rest.",
        "Keep the plan in the repo (PLAN.md or a checklist) so a fresh session is up to speed after one read.",
        "Send searches to a subagent (\"use a subagent to find where X is handled\") — only its summary lands in your context.",
        "Rewind instead of piling on corrections: Esc Esc jumps back to an earlier message and drops everything after it.",
        "/context shows what fills the window: disable MCP servers you don't use and keep CLAUDE.md short.",
        "--continue / --resume reload the whole old context; start a new session for a new task.",
    ]

    public static func build(_ p: UsageProfile, cost estimator: CostEstimator) -> CoachReport {
        let cost = estimator.cost
        return CoachReport(headroom: headroom(p, cost: cost), weekdays: weekdayRhythm(p, cost: cost), quiet: quiet(p), context: context(p, cost: cost))
    }

    // MARK: Weekly headroom

    public static func headroom(_ p: UsageProfile, cost: (UsageRecord) -> Double) -> WeeklyHeadroom? {
        guard let pct = p.weeklyPercent, let reset = p.weeklyResetsAt, reset > p.asOf else { return nil }
        let left = reset.timeIntervalSince(p.asOf)
        let elapsed = min(max(1 - left / UsageProfile.week, 0), 1)
        let used = Double(pct)
        let projected: Double? = elapsed >= 0.1 ? used / elapsed : nil
        let daysLeft = max(left / 86_400, 1.0 / 24)
        let perDay = max(0, 100 - used) / max(daysLeft, 1)

        var typical: Double?
        if let k = p.weeklyCostPerPercent, k > 0 {
            let clock = LocalClock.current
            let dayCosts = p.recent.orderedGroups { clock.day($0.timestamp) }.map { $0.items.sum(cost) }
            if !dayCosts.isEmpty { typical = dayCosts.average / k } // mean: a few heavy days are what drains the week
        }

        func make(_ perDay: Double, _ status: HeadroomStatus, _ headline: String, _ guidance: String) -> WeeklyHeadroom {
            WeeklyHeadroom(usedPercent: used, elapsedFraction: elapsed, resetsAt: reset, left: left, projectedPercent: projected,
                           typicalDayPercent: typical, perDayToFill: perDay, status: status, headline: headline, guidance: guidance)
        }

        let resetText = "resets \(DateText.when(reset)) (in \(Fmt.span(left)))"
        if used >= 100 {
            return make(0, .exhausted, "This week's limit is used up",
                        "The week \(resetText). Use the time to write specs and task lists, so the next week starts with ready-to-run work.")
        }

        if let pr = projected, pr > 105 {
            let target = max(0, 100 - used) / max(daysLeft, 1)
            let typicalNote = typical.map { $0 > target * 1.15 ? " (a typical day of yours uses ~\(Fmt.n0($0))%)" : "" } ?? ""
            return make(perDay, .overpacing, "On pace for ~\(Fmt.n0(pr))% — you'll run out early",
                        "\(Fmt.n0(100 - used))% left, \(resetText). Keep to ~\(Fmt.n0(target))% a day\(typicalNote): Sonnet for routine edits, Opus for the hard parts.")
        }

        if projected == nil || projected! < 80 {
            let free = 100 - used
            let guidance: String
            if left < 86_400 {
                guidance = "It expires when the week \(resetText). Queue backlog work now — tests, refactors, docs, a code review — or run a second session in parallel."
            } else {
                let days: Double? = typical.flatMap { $0 > 0.5 ? free / $0 : nil }
                var room = ""
                if let d = days, d >= 3 {
                    room = " That's ~\(Fmt.n0(d)) typical days of your usage — enough to run a second session alongside your normal work."
                } else if let d = days, d >= 1 {
                    room = " That's ~\(Fmt.n1(d)) typical day\(d >= 1.5 ? "s" : "") of your usage."
                }
                guidance = "You can use ~\(Fmt.n0(perDay))% a day until the week \(resetText).\(room) Whatever is left at the reset is lost."
            }
            return make(perDay, .room, "\(Fmt.n0(free))% of this week is still free", guidance)
        }

        return make(perDay, .onTrack, "On track: \(Fmt.n0(used))% used, heading for ~\(Fmt.n0(projected!))%",
                    "You're using your plan well. ~\(Fmt.n0(perDay))% a day keeps you on course until the week \(resetText).")
    }

    // MARK: Weekday rhythm

    public static func weekdayRhythm(_ p: UsageProfile, cost: (UsageRecord) -> Double) -> WeekdayPattern? {
        let clock = LocalClock.current
        let from = p.asOf.addingTimeInterval(-Double(UsageProfile.lookbackDays) * 86_400)
        let records = p.recent.filter { $0.timestamp >= from }
        guard let firstRecord = records.first else { return nil }
        let firstDay = clock.day(firstRecord.timestamp)
        let today = clock.day(p.asOf)
        let spanDays = clock.calendar.dateComponents([.day], from: firstDay, to: today).day ?? 0
        if spanDays < 6 { return nil } // less than a week of history

        // How often each weekday occurred in the observed span, so averages aren't skewed by a partial first week.
        var occurrences = [Int](repeating: 0, count: 7)
        for n in 0...spanDays { occurrences[clock.weekdayIndex(clock.addDays(n, to: firstDay))] += 1 }

        var costs = [Double](repeating: 0, count: 7)
        for r in records { costs[clock.weekdayIndex(r.timestamp)] += cost(r) }
        guard costs.sum > 0 else { return nil }

        // Shares compare average days, so a weekday that occurred five times in the span doesn't outweigh one that occurred four.
        let averages = (0..<7).map { occurrences[$0] > 0 ? costs[$0] / Double(occurrences[$0]) : 0 }
        let k = p.weeklyCostPerPercent
        let days = (0..<7).map { i in
            WeekdayUsage(label: Weekdays.short[i], avgCostUsd: averages[i], avgPercent: k.flatMap { $0 > 0 ? averages[i] / $0 : nil },
                         share: averages[i] / averages.sum)
        }

        let heaviest = (0..<7).max { days[$0].avgCostUsd < days[$1].avgCostUsd }!
        let lightest = (0..<7).min { days[$0].avgCostUsd < days[$1].avgCostUsd }!
        func amount(_ d: WeekdayUsage) -> String { d.avgPercent.map { "~\(Fmt.n0($0))% of the weekly limit" } ?? "\(Fmt.percent(d.share)) of your usage" }
        let name = Weekdays.full

        let idle = (0..<7).filter { days[$0].share < 0.02 }.map { name[$0] }
        let headline = "\(name[heaviest]) is your busiest day; \(name[lightest]) the quietest"

        let tight = p.completedWeeks.contains { ($0.estimatedPercent ?? 0) >= 90 } || (projected(p) ?? 0) > 100
        var parts = ["An average \(name[heaviest]) uses \(amount(days[heaviest])), a \(name[lightest]) \(amount(days[lightest]))."]
        if tight {
            parts.append("Your week is tight, so spread the load: move backlog work off \(name[heaviest]) to \(name[lightest]) instead of adding more.")
        } else if !idle.isEmpty {
            parts.append("\(join(idle)) \(idle.count == 1 ? "is" : "are") nearly unused — capacity you've already paid for. Queue a long task before you sign off (tests, refactors, docs) so Claude works while you don't.")
        } else {
            parts.append("Use quieter days like \(name[lightest]) for bigger, well-specified tasks you can hand off and review later.")
        }
        if let reset = p.weeklyResetsAt {
            let before = name[clock.weekdayIndex(reset.addingTimeInterval(-86_400))]
            parts.append("Your week resets on \(DateText.format(reset, "EEEE HH:mm")) — check the meter on \(before); anything left then is use-it-or-lose-it.")
        }

        return WeekdayPattern(days: days, heaviest: heaviest, lightest: lightest, headline: headline, guidance: parts.joined(separator: " "))
    }

    // MARK: Quiet hours

    public static func quiet(_ p: UsageProfile) -> QuietHours? {
        let turns = p.turnsByHour
        let total = turns.reduce(0, +)
        guard total >= 50 else { return nil }

        // Longest circular run of quiet hours (wraps past midnight).
        let quiet = turns.map { Double($0) <= Double(total) * quietHourShare }
        guard !quiet.allSatisfy({ $0 }) else { return nil }
        var bestStart = 0, bestLen = 0
        for start in 0..<24 {
            if !quiet[start] || quiet[(start + 23) % 24] { continue } // only start at the beginning of a run
            var len = 0
            while len < 24 && quiet[(start + len) % 24] { len += 1 }
            if len > bestLen { (bestStart, bestLen) = (start, len) }
        }
        guard bestLen >= 5 else { return nil } // not even one full 5-hour window

        let clock = LocalClock.current
        let activeDays = Set(p.fiveHourBlocks.map { clock.day($0.start) }).count
        let perDay = activeDays > 0 ? Double(p.fiveHourBlocks.count) / Double(activeDays) : 0
        let end = (bestStart + bestLen) % 24
        let windows = bestLen / 5
        let headline = windows >= 2
            ? "\(Fmt.hour(bestStart))–\(Fmt.hour(end)) is idle: \(windows) free 5-hour windows a day"
            : "\(Fmt.hour(bestStart))–\(Fmt.hour(end)) is idle: a free 5-hour window every day"

        let tight = p.completedWeeks.contains { ($0.estimatedPercent ?? 0) >= 90 } || (projected(p) ?? 0) > 100
        let opened = perDay > 0 ? "On active days you open ~\(Fmt.n1(perDay)) of the ~4 five-hour windows a day can hold. " : ""
        let guidance = tight
            ? opened + "Your weekly limit is the bottleneck, so night work only shifts usage — use these hours for long jobs that would otherwise tie up your daytime windows."
            : opened + "The 5-hour limit resets on its own, so work started here doesn't eat into your daytime windows. Before you stop, kick off a long, well-specified task in its own git worktree, or schedule a headless run (claude -p \"…\") with launchd or cron around \(Fmt.hour(bestStart + 1))."

        return QuietHours(startHour: bestStart, hours: bestLen, windowsPerActiveDay: perDay, headline: headline, guidance: guidance)
    }

    // MARK: Fresh context

    public static func context(_ p: UsageProfile, cost: (UsageRecord) -> Double) -> ContextGuide? {
        let sessions = p.recent.orderedGroups(by: \.sessionId).map(\.items).filter { $0.count >= 2 }
        guard !sessions.isEmpty else { return nil }

        let crossings = sessions.compactMap { s in s.firstIndex { UsageProfile.contextTokens($0) >= freshContextTokens } }.map { Double($0 + 1) }
        let turnsToFresh: Int? = crossings.count >= 2 ? Int(median(crossings).rounded(.toNearestOrEven)) : nil

        let past = p.recent.filter { UsageProfile.contextTokens($0) >= freshContextTokens }
        let small = p.recent.filter { UsageProfile.contextTokens($0) < 50_000 }
        let smallAvg = small.map(cost).average
        let multiplier: Double? = past.count >= 5 && small.count >= 5 && smallAvg > 0 ? past.map(cost).average / smallAvg : nil
        let share = p.recentCostUsd > 0 ? past.sum(cost) / p.recentCostUsd : 0
        let sessionsPast = sessions.filter { $0.contains { UsageProfile.contextTokens($0) >= freshContextTokens } }.count

        let fresh = Formatting.compactTokens(freshContextTokens)
        let headline = turnsToFresh.map { "Start fresh around \(fresh) context — about every \($0) turns for you" }
            ?? "Start fresh around \(fresh) context"
        var parts: [String] = []
        if let m = multiplier, m >= 1.2 {
            parts.append("Every turn re-reads the whole conversation: a turn past \(fresh) costs ~\(Fmt.n1(m))× one under 50K.")
        } else {
            parts.append("Every turn re-reads the whole conversation, so each message in a long session costs more than the last.")
        }
        if sessionsPast > 0 {
            parts.append("\(sessionsPast) of \(sessions.count) sessions went past it, and those turns were \(Fmt.percent(share)) of your usage.")
        }
        parts.append("Run /context to see where you are; hand off and /clear once a task is done or the context passes the line.")

        return ContextGuide(freshAtTokens: freshContextTokens, medianTurnsToFresh: turnsToFresh, costMultiplier: multiplier,
                            sessionsPastFresh: sessionsPast, turnsPastFresh: past.count, shareOfUsagePastFresh: share,
                            growth: growth(sessions), techniques: freshContextTechniques, headline: headline,
                            guidance: parts.joined(separator: " "))
    }

    /// Median and 75th-percentile context per turn number, while at least 3 sessions are still running.
    private static func growth(_ sessions: [[UsageRecord]]) -> [ContextPoint] {
        let lengths = sessions.map(\.count).sorted(by: >)
        let longest = lengths.count > 2 ? lengths[2] : 0
        guard longest >= 2 else { return [] }
        let step = max(1, Int((Double(longest) / 24.0 / 5).rounded(.up)) * 5)
        var turns = [1]
        var t = step
        while t <= longest {
            if t > 1 { turns.append(t) }
            t += step
        }
        return turns.map { t in
            let values = sessions.filter { $0.count >= t }.map { Double(UsageProfile.contextTokens($0[t - 1])) }
            return ContextPoint(turn: t, median: Int(median(values)), upper: Int(percentile(values, 0.75)))
        }
    }

    // MARK: Helpers

    public static func projected(_ p: UsageProfile) -> Double? {
        guard let week = p.currentWeek, let cur = week.estimatedPercent else { return nil }
        let elapsed = p.asOf.timeIntervalSince(week.start) / UsageProfile.week
        return elapsed >= 0.1 ? cur / elapsed : nil
    }

    private static func join(_ items: [String]) -> String {
        items.count <= 1 ? items.joined() : items.dropLast().joined(separator: ", ") + " and " + items.last!
    }

    private static func median(_ values: [Double]) -> Double { percentile(values, 0.5) }

    private static func percentile(_ values: [Double], _ f: Double) -> Double {
        guard !values.isEmpty else { return 0 }
        let sorted = values.sorted()
        let pos = f * Double(sorted.count - 1)
        let lo = Int(pos.rounded(.down))
        let hi = min(lo + 1, sorted.count - 1)
        return sorted[lo] + (sorted[hi] - sorted[lo]) * (pos - Double(lo))
    }
}
