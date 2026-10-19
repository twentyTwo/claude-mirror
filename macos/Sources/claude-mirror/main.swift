import ClaudeMirrorCore
import Foundation

// Console summary of your usage, from the same engine as the app.
// Flags: --insights (local tips), --coach (companion summary), --insights-ai (also ask Claude).

let args = CommandLine.arguments
let engine = AnalysisEngine()
print("Claude directory : \(engine.claudeDirectory)")
let started = Date()
let snapshot = engine.analyze()
let elapsed = Int(Date().timeIntervalSince(started) * 1000)

func pad(_ s: String, _ width: Int, right: Bool = false) -> String {
    s.count >= width ? s : right ? String(repeating: " ", count: width - s.count) + s : s + String(repeating: " ", count: width - s.count)
}

let g = snapshot.grandTotal
print("Analyzed in      : \(elapsed) ms")
print("Records          : \(Fmt.grouped(snapshot.records.count))")
print("Grand total      : \(Formatting.compactTokens(g.total)) tokens (in \(Formatting.compactTokens(g.input)), out \(Formatting.compactTokens(g.output)), cache write \(Formatting.compactTokens(g.cacheCreation)), cache read \(Formatting.compactTokens(g.cacheRead)))")
print("Estimated cost   : \(Formatting.compactUsd(snapshot.totalEstimatedCostUsd))\(snapshot.hasUnknownCost ? " (some models unpriced)" : "")")
print("5h window        : \(Formatting.compactTokens(snapshot.fiveHourWindow.totals.total)) tokens")
print("7d window        : \(Formatting.compactTokens(snapshot.sevenDayWindow.totals.total)) tokens")
print("Tiers            : user=\(snapshot.userRateLimitTier ?? "-"), org=\(snapshot.organizationRateLimitTier ?? "-")")
if let rl = snapshot.rateLimits {
    print("Limits (cache)   : 5h \(rl.effectiveFiveHourPercent.map { "\($0)%" } ?? "-") · 7d \(rl.effectiveSevenDayPercent.map { "\($0)%" } ?? "-")")
}
print()
print("Top projects:")
for p in snapshot.projects.prefix(10) {
    print("  \(pad(p.displayName, 40)) \(pad(Formatting.compactTokens(p.totals.total), 8, right: true)) tokens  \(pad(Formatting.compactUsd(p.estimatedCostUsd), 9, right: true))  \(pad(String(p.sessions), 3, right: true)) sessions")
}
print()
print("Models:")
for m in snapshot.models {
    print("  \(pad(m.model, 30)) \(pad(Formatting.compactTokens(m.totals.total), 8, right: true)) tokens  \(m.hasUnknownCost ? "unpriced" : Formatting.compactUsd(m.estimatedCostUsd))")
}
print()
print("Last 7 days:")
for d in snapshot.daily.suffix(7) {
    print("  \(DateText.format(d.date, "yyyy-MM-dd"))  \(pad(Formatting.compactTokens(d.totals.total), 8, right: true)) tokens  \(Formatting.compactUsd(d.estimatedCostUsd))")
}

func printInsight(_ i: Insight) {
    print("  [\(pad(i.impact.name, 6))] \(pad(i.category, 11)) \(i.title)")
    if !i.detail.isEmpty { print("           \(i.detail)") }
    for e in i.evidence { print("           • \(e)") }
    for (n, a) in i.actions.enumerated() { print("           \(n + 1). \(a)") }
    if let x = i.expected { print("           → \(x)") }
}

if args.contains("--insights") || args.contains("--insights-ai") {
    let insights = InsightsEngine.analyze(engine.profile(snapshot), cost: engine.cost, plan: engine.settings.plan)
    print()
    print("Insights (plan: \(Plans.label(engine.settings.plan))):")
    insights.forEach(printInsight)

    if args.contains("--insights-ai") {
        let summary = ClaudeInsightsClient.buildUsageSummary(engine.profile(snapshot), cost: engine.cost, plan: engine.settings.plan, ruleFindings: insights)
        print()
        print("Asking Claude (\(engine.settings.insightsModel)) with a \(Fmt.grouped(summary.count))-char summary…")
        do {
            let ai = try await ClaudeInsightsClient(cliPathOverride: engine.settings.claudeCliPath)
                .run(prompt: ClaudeInsightsClient.buildPrompt(summaryJson: summary), model: engine.settings.insightsModel)
            print(ai.summary)
            ai.tips.forEach(printInsight)
            print("  (API-equivalent cost of this call: \(ai.costUsd.map(Formatting.compactUsd) ?? "n/a"))")
        } catch {
            print("  \(error.localizedDescription)")
            exit(1)
        }
    }
}

if args.contains("--coach") {
    let coach = CoachEngine.build(engine.profile(snapshot), cost: engine.cost)
    print()
    print("Coach:")
    let pairs: [(String?, String?)] = [
        (coach.headroom?.headline, coach.headroom?.guidance),
        (coach.weekdays?.headline, coach.weekdays?.guidance),
        (coach.quiet?.headline, coach.quiet?.guidance),
        (coach.context?.headline, coach.context?.guidance),
    ]
    for case let (headline?, guidance) in pairs {
        print("  \(headline)")
        print("      \(guidance ?? "")")
    }
    if let w = coach.weekdays {
        print("  Weekdays: \(w.days.map { d in "\(d.label) \(d.avgPercent.map { Fmt.n0($0) + "%" } ?? Fmt.percent(d.share))" }.joined(separator: "  "))")
    }
    if let c = coach.context {
        print("  Context growth (turn: median/p75): \(c.growth.map { "\($0.turn): \(Formatting.compactTokens($0.median))/\(Formatting.compactTokens($0.upper))" }.joined(separator: "  "))")
    }
}
