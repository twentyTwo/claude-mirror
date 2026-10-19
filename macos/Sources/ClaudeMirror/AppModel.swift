import AppKit
import ClaudeMirrorCore
import Combine
import SwiftUI

/// Everything the windows show, refreshed every 60 seconds: the usage snapshot, the real limits
/// (live from Anthropic's API every 5 minutes, else Claude Code's cache), the calibrated profile,
/// rule-based insights and the saved personalized tips.
@MainActor
final class AppModel: ObservableObject {
    static let insightsModels = ["sonnet", "haiku", "opus"]

    @Published private(set) var settings: AppSettings
    @Published private(set) var engine: AnalysisEngine

    @Published private(set) var isLoading = false
    @Published private(set) var snapshot: UsageSnapshot?
    @Published private(set) var pressure: UsagePressure?
    @Published private(set) var profile: UsageProfile?
    @Published private(set) var coach: CoachReport?
    @Published private(set) var ruleInsights: [Insight] = []
    @Published private(set) var limitSourceText = ""

    @Published private(set) var aiResult: AiInsightsResult?
    @Published private(set) var isAiRunning = false
    @Published private(set) var aiError: String?

    private var liveLimits: RateLimitInfo?
    private var liveLimitsFetchedAt = Date.distantPast
    private var timer: Timer?
    private var aiTask: Task<Void, Never>?

    init() {
        let settings = AppSettings.load()
        self.settings = settings
        engine = AnalysisEngine(settings: settings)
        aiResult = ClaudeInsightsClient.loadCached()
        applyAppearance()
        DispatchQueue.main.async { [weak self] in self?.start() }
    }

    func start() {
        guard timer == nil else { return }
        timer = Timer.scheduledTimer(withTimeInterval: 60, repeats: true) { [weak self] _ in
            Task { @MainActor in
                guard let self, !self.isLoading else { return }
                await self.refresh()
            }
        }
        Task { await refresh() }
    }

    // MARK: Settings

    var palette: Palette { .forTheme(settings.colorTheme) }

    /// Changes settings, saves them and rebuilds the engine when a data-related value moved.
    func update(_ change: (inout AppSettings) -> Void) {
        var next = settings
        change(&next)
        guard next != settings else { return }
        let old = settings
        settings = next
        next.save()

        if old.theme != next.theme { applyAppearance() }
        if old.claudeDirectoryOverride != next.claudeDirectoryOverride || old.pricingOverridePath != next.pricingOverridePath
            || old.fiveHourTokenBudget != next.fiveHourTokenBudget || old.weeklyTokenBudget != next.weeklyTokenBudget
            || old.claudeCliPath != next.claudeCliPath {
            engine = AnalysisEngine(settings: next)
            Task { await refresh() }
        } else if old.plan != next.plan {
            engine = AnalysisEngine(settings: next)
            recomputeInsights()
        } else if old.insightsModel != next.insightsModel {
            engine = AnalysisEngine(settings: next)
        }
    }

    private func applyAppearance() {
        NSApp?.appearance = settings.theme.appearance
    }

    // MARK: Refresh

    func refresh() async {
        isLoading = true
        defer { isLoading = false }
        let engine = engine
        var snapshot = await Task.detached(priority: .userInitiated) { engine.analyze() }.value

        // Live limits from Anthropic's API (throttled to every 5 minutes); a fresh live result beats the local cache.
        if Date().timeIntervalSince(liveLimitsFetchedAt) > 5 * 60, let live = await engine.fetchLiveRateLimits() {
            liveLimits = live
            liveLimitsFetchedAt = Date()
        }
        if let live = liveLimits, Date().timeIntervalSince(liveLimitsFetchedAt) < 30 * 60 {
            snapshot.rateLimits = live
            limitSourceText = "Live from Anthropic API (fetched \(Self.age(liveLimitsFetchedAt, snapshot.asOf)) ago)"
        } else if let cached = snapshot.rateLimits {
            limitSourceText = "From Claude Code cache (\(Self.age(cached.fetchedAt, snapshot.asOf)) old) — live fetch unavailable"
        } else {
            limitSourceText = "No rate limits found — using token budgets"
        }

        pressure = engine.pressure(snapshot)
        self.snapshot = snapshot
        recomputeInsights()
        UsageIndicator.shared.update(pressure)
    }

    private func recomputeInsights() {
        guard let snapshot else { return }
        let engine = engine
        let plan = settings.plan
        let profile = engine.profile(snapshot)
        self.profile = profile
        coach = CoachEngine.build(profile, cost: engine.cost)
        ruleInsights = InsightsEngine.analyze(profile, cost: engine.cost, plan: plan)
    }

    // MARK: Personalized tips

    func analyzeWithClaude() {
        guard let snapshot, !isAiRunning else { return }
        isAiRunning = true
        aiError = nil
        let engine = engine
        let plan = settings.plan
        let model = settings.insightsModel
        let cliPath = settings.claudeCliPath
        aiTask = Task {
            defer {
                isAiRunning = false
                aiTask = nil
            }
            do {
                let prompt = await Task.detached {
                    let profile = engine.profile(snapshot)
                    let rules = InsightsEngine.analyze(profile, cost: engine.cost, plan: plan)
                    return ClaudeInsightsClient.buildPrompt(summaryJson: ClaudeInsightsClient.buildUsageSummary(profile, cost: engine.cost, plan: plan, ruleFindings: rules))
                }.value
                let result = try await ClaudeInsightsClient(cliPathOverride: cliPath).run(prompt: prompt, model: model)
                aiResult = result
                try? ClaudeInsightsClient.saveCached(result)
            } catch is CancellationError {
                // Cancelled by the user: keep the previous result.
            } catch {
                aiError = error.localizedDescription
            }
        }
    }

    func cancelAnalysis() {
        aiTask?.cancel()
    }

    /// The saved tips predate the current week (or are over a week old).
    var aiTipsStale: Bool {
        guard !isAiRunning, let r = aiResult else { return false }
        return r.isStale(now: Date(), weeklyResetsAt: snapshot?.rateLimits?.effectiveSevenDayResetsAt)
    }

    // MARK: Derived text

    /// "5h 24%  ·  7d 68%", or budget fractions when there are no limits.
    var pressureText: String {
        guard let p = pressure else { return "loading…" }
        let parts = [p.fiveHourFraction.map { "5h \(Fmt.percent($0))" }, p.weeklyFraction.map { "7d \(Fmt.percent($0))" }].compactMap { $0 }
        return parts.isEmpty ? "no limit data" : parts.joined(separator: "  ·  ")
    }

    /// Shown as the window subtitle: "5h 13% · 7d 32%" from real limits, or the budget share.
    var windowSubtitle: String {
        if let rl = snapshot?.rateLimits {
            let parts = [rl.effectiveFiveHourPercent.map { "5h \($0)%" }, rl.effectiveSevenDayPercent.map { "7d \($0)%" }].compactMap { $0 }
            return parts.joined(separator: " · ")
        }
        if let w = pressure?.weeklyFraction { return "\(Fmt.percent(w)) of weekly budget" }
        if let f = pressure?.fiveHourFraction { return "\(Fmt.percent(f)) of 5h budget" }
        return ""
    }

    var asOfText: String {
        guard let s = snapshot else { return "Loading…" }
        return "as of \(DateText.format(s.asOf, "HH:mm:ss"))"
    }

    nonisolated static func age(_ fetchedAt: Date, _ now: Date) -> String {
        let age = now.timeIntervalSince(fetchedAt)
        if age < 60 { return "just now" }
        if age < 3600 { return "\(Int(age / 60))m" }
        if age < 86_400 { return "\(Int(age / 3600))h \(Int(age.truncatingRemainder(dividingBy: 3600) / 60))m" }
        return "\(Int(age / 86_400))d"
    }

    nonisolated static func resetText(_ resetsAt: Date?, _ now: Date) -> String {
        guard let r = resetsAt else { return "—" }
        let left = r.timeIntervalSince(now)
        if left <= 0 { return DateText.format(r, "HH:mm") }
        if left >= 86_400 { return "in \(Int(left / 86_400))d \(Int(left.truncatingRemainder(dividingBy: 86_400) / 3600))h" }
        let minutes = Int(left.truncatingRemainder(dividingBy: 3600) / 60)
        return "in \(Int(left / 3600))h \(minutes < 10 ? "0" : "")\(minutes)m"
    }

    nonisolated static func tokenDetail(_ t: UsageTotals, _ cost: Double, _ unknown: Bool) -> String {
        "in \(Formatting.compactTokens(t.input)) · out \(Formatting.compactTokens(t.output)) · cache w \(Formatting.compactTokens(t.cacheCreation)) · cache r \(Formatting.compactTokens(t.cacheRead)) · ~\(unknown ? Fmt.fixed(cost, 2) + "+" : Formatting.compactUsd(cost))"
    }

    /// "claude-opus-4-1-20250805" → "opus-4-1".
    nonisolated static func shortModel(_ model: String) -> String {
        var m = model.lowercased().hasPrefix("claude-") ? String(model.dropFirst(7)) : model
        if let r = m.range(of: #"-\d{8}$"#, options: .regularExpression) { m.removeSubrange(r) }
        return m
    }

    nonisolated static func durationText(_ d: TimeInterval) -> String {
        if d < 60 { return "<1m" }
        if d < 3600 { return "\(Int(d / 60))m" }
        if d < 86_400 {
            let m = Int(d.truncatingRemainder(dividingBy: 3600) / 60)
            return "\(Int(d / 3600))h \(m < 10 ? "0" : "")\(m)m"
        }
        return "\(Int(d / 86_400))d \(Int(d.truncatingRemainder(dividingBy: 86_400) / 3600))h"
    }
}
