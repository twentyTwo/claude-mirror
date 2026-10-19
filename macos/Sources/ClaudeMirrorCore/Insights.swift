import Foundation

/// Rule-based, personalized tips computed locally from the usage profile. Costs are API list-price
/// estimates; on a subscription they stand in for how fast the limits are consumed.
public enum InsightsEngine {
    public static let lookbackDays = UsageProfile.lookbackDays
    public static let largeContextTokens = UsageProfile.largeContextTokens
    /// Claude Code writes 1-hour prompt-cache entries; a longer pause means the next turn rebuilds the cache.
    public static let cacheTtl: TimeInterval = 3600
    private static let coldRebuildMinTokens = 20_000

    public static func analyze(_ s: UsageSnapshot, cost: CostEstimator, plan: SubscriptionPlan) -> [Insight] {
        analyze(UsageProfile.build(s, cost: cost), cost: cost, plan: plan)
    }

    public static func analyze(_ p: UsageProfile, cost: CostEstimator, plan: SubscriptionPlan) -> [Insight] {
        var list: [Insight] = []
        weeklyPaceNow(p, &list)
        fiveHourNow(p, &list)

        if p.recent.isEmpty {
            list.append(Insight("Utilization", "No Claude Code activity in the last 30 days",
                                "Nothing to analyze yet. Tips appear here once there are transcripts in ~/.claude/projects.", .info))
            return list
        }

        weeklyCapacity(p, plan, &list)
        fiveHourWindows(p, &list)
        projects(p, &list)
        planValue(p, plan, &list)
        modelMix(p, cost, &list)
        cacheRebuilds(p, cost, &list)
        contextSize(p, cost, &list)
        heavySession(p, cost, &list)
        coach(CoachEngine.build(p, cost: cost), &list)

        return list.stableSorted { a, b in
            a.impact != b.impact ? a.impact > b.impact : (a.savingsUsd ?? 0) > (b.savingsUsd ?? 0)
        }
    }

    // MARK: Utilization

    /// Time-critical: running out before the reset, or capacity about to expire unused.
    private static func weeklyPaceNow(_ p: UsageProfile, _ list: inout [Insight]) {
        guard let pct = p.weeklyPercent, let reset = p.weeklyResetsAt, reset > p.asOf else { return }
        let left = reset.timeIntervalSince(p.asOf)
        let elapsed = min(max(1 - left / UsageProfile.week, 0), 1)
        let used = Double(pct) / 100

        if used >= 1 {
            list.append(Insight("Utilization", "Weekly limit reached", "You've used all of this week's capacity.", .high,
                                evidence: ["Weekly limit: \(pct)%", "Resets \(when(reset)) (\(Fmt.span(left)))"],
                                actions: ["Use the time to plan: write specs and task lists so the next week starts with well-defined work.",
                                          "Apply the Opus and context tips below so next week lasts longer."]))
            return
        }
        if elapsed < 0.1 { return } // too early in the window to project a pace

        let projected = used / elapsed
        if projected > 1.05 {
            let hoursToFull = (1 - used) / (used / (elapsed * UsageProfile.week / 3600))
            let runOut = p.asOf.addingTimeInterval(hoursToFull * 3600)
            let early = reset.timeIntervalSince(runOut)
            list.append(Insight("Utilization", "On pace to hit the weekly limit \(Fmt.span(early)) before the reset",
                                "At your current pace you'll be locked out before the window resets.",
                                early > 86_400 ? .high : .medium,
                                evidence: ["\(pct)% used with \(Fmt.percent(elapsed)) of the week gone",
                                           "At your average pace: 100% around \(when(runOut))",
                                           "Weekly reset: \(when(reset))"],
                                actions: ["Switch routine work to Sonnet now: /model sonnet.",
                                          "Keep Opus for planning and hard bugs only (or /model opusplan).",
                                          "/clear between unrelated tasks so each turn re-reads less context."],
                                expected: "Keep working until the reset instead of losing ~\(Fmt.span(early))."))
        } else if projected < 0.6 && left <= 3 * 86_400 {
            let top = p.projects.first?.name
            list.append(Insight("Utilization", "\(100 - pct)% of this week's capacity expires \(when(reset))",
                                "Unused weekly capacity doesn't roll over — this is the cheapest Claude time you'll get.", .medium,
                                evidence: ["\(pct)% used, \(Fmt.span(left)) until the reset",
                                           "On pace for only ~\(Fmt.n0(projected * 100))% by the reset"],
                                actions: [top.map { "Queue backlog work in \($0) now: tests, refactors, docs, dependency upgrades." }
                                            ?? "Queue backlog work now: tests, refactors, docs, dependency upgrades.",
                                          "Run two sessions in parallel so one works while you review the other.",
                                          "Have Claude review recent changes or explore an idea you've been putting off."],
                                expected: "Up to \(100 - pct)% more of this week's plan put to work."))
        }
    }

    private static func fiveHourNow(_ p: UsageProfile, _ list: inout [Insight]) {
        guard let pct = p.fiveHourPercent, pct >= 80 else { return }
        let reset = p.fiveHourResetsAt.flatMap { $0 > p.asOf ? $0 : nil }
        list.append(Insight("Utilization", "5-hour window at \(pct)% right now", "You're close to the session limit.",
                            pct >= 95 ? .high : .medium,
                            evidence: reset.map { ["5-hour window: \(pct)%", "Resets \(when($0)) (\(Fmt.span($0.timeIntervalSince(p.asOf))))"] }
                                ?? ["5-hour window: \(pct)%"],
                            actions: ["Finish small, well-scoped tasks now; leave big ones for the fresh window.",
                                      "Switch to Sonnet or Haiku for the rest of this window (/model).",
                                      "Use the wait to review diffs and write the next prompts."]))
    }

    /// How much of the plan's weekly capacity gets used, from calibrated weekly history.
    private static func weeklyCapacity(_ p: UsageProfile, _ plan: SubscriptionPlan, _ list: inout [Insight]) {
        guard let current = p.currentWeek else { return }
        let completed = p.completedWeeks

        var evidence: [String] = []
        if !completed.isEmpty {
            evidence.append("Estimated weekly usage, oldest → newest: \(completed.map { Fmt.n0($0.estimatedPercent!) + "%" }.joined(separator: " · "))")
        }
        let elapsed = min(max(p.asOf.timeIntervalSince(current.start) / UsageProfile.week, 0), 1)
        let projected: Double? = elapsed >= 0.1 ? current.estimatedPercent.map { $0 / elapsed } : nil
        let currentText = current.estimatedPercent.map(Fmt.n0) ?? ""
        if let pr = projected {
            evidence.append("This week: \(currentText)% so far, \(Fmt.percent(elapsed)) of the week gone → on pace for ~\(Fmt.n0(pr))%")
        } else {
            evidence.append("This week: \(currentText)% so far")
        }
        evidence.append("\(p.activeDays) active and \(p.idleDays) idle days in the last 30")
        if let reset = p.weeklyResetsAt { evidence.append("Your week resets \(when(reset))") }

        var samples = completed.map { $0.estimatedPercent! }
        if samples.isEmpty, let only = projected { samples.append(min(only, 100)) }
        guard !samples.isEmpty else { return }
        let avg = samples.average
        let busiestDay = Weekdays.full[p.turnsByWeekday.firstIndex(of: p.turnsByWeekday.max() ?? 0) ?? 0]
        let resetDay = p.weeklyResetsAt.map { DateText.format($0, "EEEE") } ?? "the reset"
        let why = "Estimated by calibrating your Claude Code usage against the real limit percentages Claude reports; chats on claude.ai count toward the same limit but aren't included."

        if (samples.max() ?? 0) >= 95 {
            let next: String? = plan == .pro ? "Max 5x" : plan == .max5x ? "Max 20x" : nil
            list.append(Insight("Utilization", "You regularly run into your weekly limit", why,
                                samples.filter { $0 >= 95 }.count >= 2 ? .high : .medium,
                                evidence: evidence,
                                actions: ["Apply the Opus and context tips below first — they cut usage per task without cutting the work.",
                                          "Spread heavy work across the week; \(busiestDay) is your busiest day.",
                                          next.map { "If you still hit the limit most weeks, \($0) may be worth it." }].compactMap { $0 },
                                expected: "Fewer lockouts before the weekly reset."))
            return
        }

        let impact: InsightImpact = avg < 50 ? .high : avg < 75 ? .medium : .info
        var actions: [String] = []
        if avg < 75 {
            actions.append("Check in on \(dayBefore(resetDay)): if the week is below ~70%, spend the rest on backlog — tests, refactors, docs, dependency upgrades, code review.")
            actions.append(p.projects.count >= 2
                ? "Run two sessions in parallel, e.g. \(p.projects[0].name) and \(p.projects[1].name), so one works while you review the other."
                : "Run a second session in parallel (another project or git worktree) while you review the first.")
            actions.append("Hand Claude larger, well-specified tasks: plan in plan mode first, then let it implement end to end instead of steering small edits.")
            if p.idleDays >= 8 {
                actions.append("You had \(p.idleDays) idle days in the last 30; even a short session on those days (reviews, tests) uses capacity that otherwise expires.")
            }
        } else {
            actions.append("You're using your plan well. Keep an eye on the pace card above so you don't run out early.")
        }

        list.append(Insight("Utilization", "You use about \(Fmt.n0(avg))% of your weekly capacity", why, impact,
                            evidence: evidence, actions: actions,
                            expected: avg < 75 ? "Reaching ~80% would be about \(Fmt.n1(80 / max(avg, 1)))× the Claude work you get today for the same price." : nil))
    }

    /// 5-hour windows: hitting the limit during work stretches vs leaving them mostly unused.
    private static func fiveHourWindows(_ p: UsageProfile, _ list: inout [Insight]) {
        let blocks = p.fiveHourBlocks
        guard blocks.count >= 2 else { return }

        var evidence = ["\(blocks.count) five-hour windows opened in the last 30 days (\(Fmt.grouped(blocks.sumInt(\.turns))) turns)"]
        let estimates = blocks.compactMap(\.estimatedPercent).sorted()
        let median: Double? = estimates.isEmpty ? nil : estimates[estimates.count / 2]
        let hits = blocks.filter { ($0.estimatedPercent ?? -1) >= 90 }
        if let m = median {
            let max = blocks.filter { $0.estimatedPercent != nil }.max { $0.estimatedPercent! < $1.estimatedPercent! }!
            evidence.append("Estimated use per window: median \(Fmt.n0(m))%, highest \(Fmt.n0(max.estimatedPercent!))% (\(when(max.start)))")
        }
        if !hits.isEmpty {
            evidence.append("\(hits.count) window(s) reached 90%+: \(hits.suffix(3).map { when($0.start) }.joined(separator: ", "))")
        }
        if let h = p.commonStartHour {
            evidence.append("Your work stretches usually start around \(Fmt.pad2(h)):00 and last \(Fmt.n1(p.avgStretchHours))h on average")
        }

        var align: String? = nil
        if let sh = p.commonStartHour, p.avgStretchHours >= 3 {
            align = "The 5-hour window starts with your first message. Send a short message (any project, Haiku is fine) around \(Fmt.hour(sh - 2)) — the window then resets around \(Fmt.hour(sh + 3)), in the middle of your usual stretch, so the second half gets a fresh window."
        }
        let weeklyTight = p.completedWeeks.contains { ($0.estimatedPercent ?? 0) >= 90 }

        if !hits.isEmpty {
            list.append(Insight("Utilization", "You hit the 5-hour limit in \(hits.count) of \(blocks.count) windows in the last 30 days",
                                "Hitting the session limit mid-work means waiting for a reset during your productive hours.",
                                hits.count >= 3 ? .high : .medium,
                                evidence: evidence,
                                actions: [align,
                                          "When a window passes ~70%, switch to Sonnet for the rest of it (/model sonnet).",
                                          "Batch small questions into one message: every turn re-reads the whole context."].compactMap { $0 },
                                expected: "Fewer waits for a reset during your working hours."))
        } else if let med = median, med < 40, !weeklyTight {
            let second = p.projects.count >= 2 ? " (e.g. \(p.projects[1].name) alongside \(p.projects[0].name))" : ""
            list.append(Insight("Utilization", "Your 5-hour windows are mostly underused (median ~\(Fmt.n0(med))%)",
                                "Each window you open is capacity you can fill; you're far from the session limit.", .low,
                                evidence: evidence,
                                actions: ["Run a second session in parallel during your work stretches\(second).",
                                          "Give Claude bigger chunks of work per prompt instead of many small steps.",
                                          "Use spare windows for background work: test coverage, docs, refactors."],
                                expected: "More done per working session without touching the limit."))
        } else {
            var actions: [String] = []
            if let align, p.avgStretchHours >= 4 { actions.append(align) }
            if !weeklyTight { actions.append("You have room in most windows: run a second session in parallel during busy stretches.") }
            actions.append("If a window gets close to the limit, switch to Sonnet for the rest of it (/model sonnet).")
            list.append(Insight("Utilization",
                                median.map { "\(blocks.count) five-hour windows in the last 30 days, typically ~\(Fmt.n0($0))% used" }
                                    ?? "\(blocks.count) five-hour windows in the last 30 days",
                                "How you use the 5-hour session windows across your work stretches.",
                                align != nil && p.avgStretchHours >= 5 ? .low : .info,
                                evidence: evidence, actions: actions))
        }
    }

    private static func projects(_ p: UsageProfile, _ list: inout [Insight]) {
        guard !p.projects.isEmpty, p.recentCostUsd > 0 else { return }
        let top = Array(p.projects.prefix(5))
        var actions: [String] = []
        for pr in top where pr.share >= 0.1 {
            if pr.opusShare > 0.8 && actions.count < 3 {
                actions.append("\(pr.name): \(Fmt.percent(pr.opusShare)) Opus — try Sonnet for its routine edits (/model sonnet).")
            }
            if pr.avgContextTokens >= largeContextTokens && actions.count < 3 {
                actions.append("\(pr.name): average context \(Formatting.compactTokens(pr.avgContextTokens)) per turn — /clear between tasks and keep its CLAUDE.md short.")
            }
        }
        if actions.isEmpty { actions.append("No project stands out as wasteful — model mix and context size look reasonable everywhere.") }

        list.append(Insight("Habits", "Where your usage goes: \(top[0].name) is \(Fmt.percent(top[0].share))",
                            "Usage per project over the last 30 days, with the model mix and context size that drive it.",
                            !actions[0].hasPrefix("No project") ? .low : .info,
                            evidence: top.map { x in
                                "\(x.name): \(Fmt.percent(x.share)) · \(Fmt.grouped(x.turns)) turns in \(x.sessions) session\(x.sessions == 1 ? "" : "s") · \(Fmt.percent(x.opusShare)) Opus · avg context \(Formatting.compactTokens(x.avgContextTokens))"
                            },
                            actions: actions))
    }

    // MARK: Cost

    private static func planValue(_ p: UsageProfile, _ plan: SubscriptionPlan, _ list: inout [Insight]) {
        guard let price = Plans.monthlyUsd(plan) else {
            list.append(Insight("Cost", "Set your plan to compare value",
                                "Pick your subscription plan above to see how your usage compares to what you pay.", .info))
            return
        }

        let spanDays = min(max(p.asOf.timeIntervalSince(p.recent[0].timestamp) / 86_400, 1), Double(lookbackDays))
        let monthly = p.recentCostUsd / spanDays * 30
        let ratio = monthly / price
        let name = Plans.label(plan)
        let evidence = ["Your usage ≈ \(Formatting.compactUsd(monthly))/month at API list prices",
                        "\(name) costs $\(Fmt.n0(price))/month → \(times(ratio)) value"]

        if ratio >= 1 {
            list.append(Insight("Cost", "Your \(name) plan is paying off: \(times(ratio)) its price",
                                "Paying per token would cost you more than the subscription.", .info, evidence: evidence))
        } else if (plan == .max5x || plan == .max20x) && ratio < 0.5 {
            let smaller: SubscriptionPlan = plan == .max20x ? .max5x : .pro
            let diff = price - Plans.monthlyUsd(smaller)!
            list.append(Insight("Cost", "You may be over-provisioned on \(name)",
                                "Your usage is a small fraction of what the plan costs.", .medium, savingsUsd: diff,
                                evidence: evidence,
                                actions: ["First try the utilization tips above — the plan pays off if you use it more.",
                                          "If you rarely get near your limits, \(Plans.label(smaller)) would likely cover you."],
                                expected: "Save $\(Fmt.n0(diff))/month."))
        } else {
            list.append(Insight("Utilization", "Light use for \(name): \(Fmt.percent(ratio)) of the plan price",
                                "There's room to hand Claude more of your work.", .low,
                                evidence: evidence,
                                actions: ["See the weekly capacity tip for concrete ways to use more of the plan."]))
        }
    }

    private static func modelMix(_ p: UsageProfile, _ cost: CostEstimator, _ list: inout [Insight]) {
        let total = p.recentCostUsd
        guard total > 0, cost.knowsModel("claude-sonnet") else { return }
        let opus = p.recent.filter(UsageProfile.isOpus)
        guard !opus.isEmpty else { return }

        let opusCost = opus.sum(cost.cost)
        let asSonnet = opus.sum { r -> Double in
            var s = r
            s.model = "claude-sonnet"
            return cost.cost(s)
        }
        let savings = opusCost - asSonnet
        let share = opusCost / total
        guard share >= 0.5, savings >= max(5, total * 0.1) else { return }

        let byProject = opus.orderedGroups(by: UsageProfile.projectName)
            .map { (name: $0.key, cost: $0.items.sum(cost.cost)) }
            .stableSorted { $0.cost > $1.cost }
            .prefix(3)

        list.append(Insight("Cost", "Opus drives \(Fmt.percent(share)) of your usage",
                            "Opus uses up subscription limits several times faster than Sonnet for the same work.",
                            share > 0.85 ? .high : .medium, savingsUsd: savings,
                            evidence: ["\(Fmt.grouped(opus.count)) of \(Fmt.grouped(p.recent.count)) turns ran on Opus (\(Fmt.percent(Double(opus.count) / Double(p.recent.count))))",
                                       "≈ \(Formatting.compactUsd(opusCost)) of \(Formatting.compactUsd(total)) at API prices (\(Fmt.percent(share)))",
                                       "Most Opus usage: \(byProject.map { "\($0.name) (\(Formatting.compactUsd($0.cost)))" }.joined(separator: ", "))"],
                            actions: ["Make Sonnet your default: /model sonnet, or \"model\": \"sonnet\" in ~/.claude/settings.json.",
                                      "Switch to Opus (/model opus) only for planning, architecture and tricky bugs — or use /model opusplan (Opus in plan mode, Sonnet for execution).",
                                      "Start with \(byProject.first!.name), your biggest Opus project."],
                            expected: "≈ \(Formatting.compactUsd(savings)) less at API prices (\(Fmt.percent(savings / opusCost)) of Opus usage) — the same limits stretch much further."))
    }

    // MARK: Habits

    private static func cacheRebuilds(_ p: UsageProfile, _ cost: CostEstimator, _ list: inout [Insight]) {
        let total = p.recentCostUsd
        var events: [(record: UsageRecord, gap: TimeInterval, extra: Double)] = []
        for session in p.recent.orderedGroups(by: \.sessionId) {
            var prev: UsageRecord?
            for r in session.items { // already in time order
                if let prev, r.timestamp.timeIntervalSince(prev.timestamp) >= cacheTtl, r.cacheCreationTokens >= coldRebuildMinTokens {
                    events.append((r, r.timestamp.timeIntervalSince(prev.timestamp), cacheWritePremium(r, cost)))
                }
                prev = r
            }
        }

        let extra = events.sum(\.extra)
        if events.count >= 3 && extra >= 1 {
            let worst = events.orderedGroups { UsageProfile.projectName($0.record) }.stableSorted { $0.items.count > $1.items.count }[0]
            let medianGap = events.map(\.gap).sorted()[events.count / 2]
            list.append(Insight("Habits", "\(events.count) cold cache rebuilds after breaks",
                                "After an hour away, the next turn re-sends the whole conversation as a fresh cache write instead of a cheap cache read.",
                                extra > total * 0.1 ? .medium : .low, savingsUsd: extra,
                                evidence: ["\(events.count) returns to a session after 1h+ breaks (typical break \(Fmt.span(medianGap)))",
                                           "\(Formatting.compactTokens(events.sumInt(\.record.cacheCreationTokens))) tokens re-written, ≈ \(Formatting.compactUsd(extra)) more than a warm cache",
                                           "Most affected: \(worst.key) (\(worst.items.count) times)"],
                                actions: ["Before a break, run /compact so there's less to rebuild.",
                                          "After a long break on a big session, start fresh (/clear) with a short summary of where you left off.",
                                          "Try to finish a task in one sitting rather than leaving a huge session open overnight."],
                                expected: "≈ \(Formatting.compactUsd(extra)) less at API prices over 30 days."))
        }

        let writeCost = p.recent.sum { r -> Double in
            var w = r
            w.inputTokens = 0; w.outputTokens = 0; w.cacheReadTokens = 0
            return cost.cost(w)
        }
        if total > 0 && writeCost / total > 0.3 {
            list.append(Insight("Habits", "Cache writes are \(Fmt.percent(writeCost / total)) of your usage",
                                "A healthy session mostly reads its context from cache; writes cost about 12× more per token.", .low,
                                evidence: ["≈ \(Formatting.compactUsd(writeCost)) of \(Formatting.compactUsd(total)) went to cache writes"],
                                actions: ["Keep related work in one session instead of many short ones.",
                                          "Avoid switching models mid-session — the cache is per model.",
                                          "Don't edit CLAUDE.md or MCP servers in the middle of a session; it invalidates the cache."]))
        }
    }

    private static func contextSize(_ p: UsageProfile, _ cost: CostEstimator, _ list: inout [Insight]) {
        let total = p.recentCostUsd
        guard total > 0 else { return }
        let large = p.recent.filter { UsageProfile.contextTokens($0) >= largeContextTokens }
        guard !large.isEmpty else { return }
        let largeCost = large.sum(cost.cost)
        let share = largeCost / total
        guard share >= 0.25 else { return }

        // What those turns would cost if their context had been held at the threshold.
        let capped = large.sum { r -> Double in
            let f = Double(largeContextTokens) / Double(UsageProfile.contextTokens(r))
            var c = r
            c.inputTokens = Int(Double(r.inputTokens) * f)
            c.cacheReadTokens = Int(Double(r.cacheReadTokens) * f)
            c.cacheCreationTokens = Int(Double(r.cacheCreationTokens) * f)
            return cost.cost(c)
        }
        let savings = largeCost - capped

        let biggest = p.recent.orderedGroups(by: \.sessionId)
            .map { g in (first: g.items[0], peak: g.items.map(UsageProfile.contextTokens).max() ?? 0, turns: g.items.count) }
            .stableSorted { $0.peak > $1.peak }
            .prefix(3)
            .map { "\(UsageProfile.projectName($0.first)) (\(DateText.format($0.first.timestamp, "MMM d"))): peak \(Formatting.compactTokens($0.peak)), \($0.turns) turns" }

        let avgContext = p.recent.map { Double(UsageProfile.contextTokens($0)) }.average
        list.append(Insight("Habits", "\(Fmt.percent(share)) of usage came from turns with 150K+ context",
                            "Every turn re-reads the whole conversation, so a long session gets more expensive with each message.",
                            share > 0.5 ? .high : .medium, savingsUsd: savings,
                            evidence: ["\(Fmt.grouped(large.count)) of \(Fmt.grouped(p.recent.count)) turns carried more than \(Formatting.compactTokens(largeContextTokens)) tokens",
                                       "Average context per turn: \(Formatting.compactTokens(Int(avgContext)))",
                                       "Largest sessions: \(biggest.joined(separator: "; "))"],
                            actions: ["/clear when you switch to an unrelated task.",
                                      "/compact once a task runs long — well before it reaches 150K.",
                                      "/context to see what fills it: MCP tool lists, large files, long logs.",
                                      "Use subagents for broad codebase searches so only their summary lands in the main session."],
                            expected: "Keeping those turns at 150K would save ≈ \(Formatting.compactUsd(savings)) at API prices."))
    }

    private static func heavySession(_ p: UsageProfile, _ cost: CostEstimator, _ list: inout [Insight]) {
        let total = p.recentCostUsd
        guard total >= 5 else { return }
        guard let top = p.recent.orderedGroups(by: \.sessionId)
            .map({ (records: $0.items, cost: $0.items.sum(cost.cost)) })
            .stableSorted(by: { $0.cost > $1.cost })
            .first, top.cost / total >= 0.2 else { return }

        let first = top.records[0]
        let duration = top.records[top.records.count - 1].timestamp.timeIntervalSince(first.timestamp)
        list.append(Insight("Habits", "One session used \(Fmt.percent(top.cost / total)) of the last 30 days",
                            "Long-running sessions get more expensive with every turn.", .low,
                            evidence: ["\(UsageProfile.projectName(first)), started \(when(first.timestamp)), ran \(Fmt.span(duration))",
                                       "\(Fmt.grouped(top.records.count)) turns, ≈ \(Formatting.compactUsd(top.cost)) at API prices",
                                       "Context peaked at \(Formatting.compactTokens(top.records.map(UsageProfile.contextTokens).max() ?? 0)) tokens"],
                            actions: ["Split work into focused sessions: one feature or bug per session.",
                                      "When a session passes ~100 turns, /compact or start a new one with a short summary."]))
    }

    // MARK: Companion: weekday rhythm, idle hours, fresh context

    private static func coach(_ c: CoachReport, _ list: inout [Insight]) {
        if let w = c.weekdays {
            let days = w.days.map { d in d.avgPercent.map { "\(d.label) \(Fmt.n0($0))%" } ?? "\(d.label) \(Fmt.percent(d.share))" }
            list.append(Insight("Utilization", w.headline, w.guidance, .info,
                                evidence: ["Average per weekday: \(days.joined(separator: " · "))"],
                                actions: ["Keep hands-on, interactive work for \(Weekdays.full[w.heaviest])s and queue hand-off tasks for \(Weekdays.full[w.lightest])s.",
                                          "Keep a short backlog of well-specified tasks (tests, refactors, docs) ready for quiet days.",
                                          "Check the weekly meter the day before your reset and spend what's left."]))
        }

        if let q = c.quiet {
            list.append(Insight("Utilization", q.headline, q.guidance, .low,
                                evidence: ["Under 1% of your turns fall between \(Fmt.pad2(q.startHour)):00 and \(Fmt.pad2((q.startHour + q.hours) % 24)):00 (\(q.hours)h)",
                                           "Five-hour windows opened per active day: \(Fmt.n1(q.windowsPerActiveDay))"],
                                actions: ["Before you stop for the day, start a long, self-checking task in its own git worktree (\"implement X, run the tests, fix failures\").",
                                          "Or schedule a headless run: a launchd agent (or cron) running claude -p \"<task>\" --permission-mode acceptEdits in the project folder.",
                                          "Review the result first thing next morning with a fresh 5-hour window."],
                                expected: "Work gets done in hours that are otherwise unused, without touching your daytime 5-hour windows."))
        }

        if let x = c.context, x.sessionsPastFresh > 0 {
            var evidence = ["\(x.sessionsPastFresh) sessions passed \(Formatting.compactTokens(x.freshAtTokens)) context; \(Fmt.grouped(x.turnsPastFresh)) turns ran beyond it (\(Fmt.percent(x.shareOfUsagePastFresh)) of usage)"]
            if let n = x.medianTurnsToFresh { evidence.append("Your sessions typically reach \(Formatting.compactTokens(x.freshAtTokens)) after \(n) turns") }
            if let m = x.costMultiplier { evidence.append("A turn past \(Formatting.compactTokens(x.freshAtTokens)) costs ~\(Fmt.n1(m))× a turn under 50K") }
            list.append(Insight("Habits", x.headline, x.guidance, x.shareOfUsagePastFresh > 0.5 ? .medium : .low,
                                evidence: evidence, actions: Array(x.techniques.prefix(3)),
                                expected: "Each turn re-reads less, so the same limits cover more work."))
        }
    }

    // MARK: Helpers

    /// What a cache write cost beyond reading the same tokens from a warm cache.
    private static func cacheWritePremium(_ r: UsageRecord, _ cost: CostEstimator) -> Double {
        var write = r
        write.inputTokens = 0; write.outputTokens = 0; write.cacheReadTokens = 0
        var read = r
        read.inputTokens = 0; read.outputTokens = 0; read.cacheReadTokens = r.cacheCreationTokens; read.cacheCreationTokens = 0
        return cost.cost(write) - cost.cost(read)
    }

    private static func dayBefore(_ dayName: String) -> String {
        guard let i = Weekdays.full.firstIndex(of: dayName) else { return "the day before the reset" }
        return Weekdays.full[(i + 6) % 7]
    }

    private static func times(_ x: Double) -> String { x >= 10 ? "\(Fmt.n0(x))×" : "\(Fmt.n1(x))×" }

    private static func when(_ t: Date) -> String { DateText.when(t) }
}
