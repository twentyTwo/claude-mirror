import Foundation

/// Turns raw records into all rollups the UI shows.
public enum Aggregator {
    public static func build(
        _ records: [UsageRecord],
        now: Date,
        cost: CostEstimator,
        userRateLimitTier: String? = nil,
        organizationRateLimitTier: String? = nil,
        timeZone: TimeZone = .current,
        rateLimits: RateLimitInfo? = nil,
        sessionTitles: [String: String]? = nil
    ) -> UsageSnapshot {
        let clock = LocalClock(timeZone: timeZone)
        var projectDisplay: [String: String] = [:]
        let projectKeys = records.map { projectKey($0, &projectDisplay) }

        let daily = records.orderedGroups { clock.day($0.timestamp) }
            .map { g -> DailyUsage in
                let t = totals(g.items, cost)
                return DailyUsage(date: g.key, totals: t.totals, estimatedCostUsd: t.cost, hasUnknownCost: t.unknown)
            }
            .sorted { $0.date < $1.date }

        let projects = zip(projectKeys, records).orderedGroups { $0.0 }
            .map { g -> ProjectUsage in
                let items = g.items.map(\.1)
                let t = totals(items, cost)
                let full = projectDisplay[g.key] ?? g.key
                return ProjectUsage(
                    displayName: TranscriptLoader.friendlyName(full), fullPath: full, totals: t.totals,
                    estimatedCostUsd: t.cost, hasUnknownCost: t.unknown,
                    sessions: Set(items.map(\.sessionId)).count,
                    lastUsed: items.map(\.timestamp).max() ?? now)
            }
            .stableSorted { $0.totals.total > $1.totals.total }

        let models = groupedCaseInsensitive(records, by: \.model)
            .map { g -> ModelUsage in
                let t = totals(g.items, cost)
                return ModelUsage(model: g.key, totals: t.totals, estimatedCostUsd: t.cost, hasUnknownCost: t.unknown)
            }
            .stableSorted { $0.totals.total > $1.totals.total }

        let sessions = groupedCaseInsensitive(records, by: \.sessionId)
            .map { g -> SessionSummary in
                let items = g.items
                let t = totals(items, cost)
                let full = projectPath(items)
                let primary = items.filter { !$0.model.hasPrefix("<") }
                    .orderedGroups(by: \.model)
                    .stableSorted { $0.items.count > $1.items.count }
                    .first?.key ?? ""
                var s = SessionSummary(
                    sessionId: g.key, projectDisplayName: TranscriptLoader.friendlyName(full),
                    startedAt: items.map(\.timestamp).min() ?? now, endedAt: items.map(\.timestamp).max() ?? now,
                    messages: items.count, totals: t.totals, estimatedCostUsd: t.cost, hasUnknownCost: t.unknown)
                s.title = sessionTitles?[g.key.lowercased()]
                s.projectFullPath = full
                s.gitBranch = items.last { $0.gitBranch != nil }?.gitBranch
                s.primaryModel = primary
                s.toolCalls = items.sumInt(\.toolCalls)
                s.peakContextTokens = items.map { $0.inputTokens + $0.cacheReadTokens + $0.cacheCreationTokens }.max() ?? 0
                return s
            }
            .stableSorted { $0.startedAt > $1.startedAt }

        let grand = totals(records, cost)
        return UsageSnapshot(
            asOf: now, records: records, daily: daily, projects: projects, models: models, sessions: sessions,
            fiveHourWindow: window(records, from: now.addingTimeInterval(-5 * 3600), label: "Last 5 hours", cost),
            sevenDayWindow: window(records, from: now.addingTimeInterval(-7 * 86_400), label: "Last 7 days", cost),
            grandTotal: grand.totals, totalEstimatedCostUsd: grand.cost, hasUnknownCost: grand.unknown,
            userRateLimitTier: userRateLimitTier, organizationRateLimitTier: organizationRateLimitTier, rateLimits: rateLimits)
    }

    private static func window(_ records: [UsageRecord], from: Date, label: String, _ cost: CostEstimator) -> WindowUsage {
        let t = totals(records.filter { $0.timestamp >= from }, cost)
        return WindowUsage(label: label, windowStart: from, totals: t.totals, estimatedCostUsd: t.cost, hasUnknownCost: t.unknown)
    }

    static func totals(_ records: [UsageRecord], _ cost: CostEstimator) -> (totals: UsageTotals, cost: Double, unknown: Bool) {
        var totals = UsageTotals.zero
        var sum = 0.0
        var unknown = false
        for r in records {
            totals = totals + UsageTotals(input: r.inputTokens, output: r.outputTokens, cacheCreation: r.cacheCreationTokens, cacheRead: r.cacheReadTokens)
            if let c = cost.estimateCost(r) { sum += c } else { unknown = true }
        }
        return (totals, sum, unknown)
    }

    /// Groups by a string compared case-insensitively; the key is the first spelling seen.
    private static func groupedCaseInsensitive(_ records: [UsageRecord], by key: (UsageRecord) -> String) -> [(key: String, items: [UsageRecord])] {
        records.orderedGroups { key($0).lowercased() }.map { (key($0.items[0]), $0.items) }
    }

    private static func projectKey(_ r: UsageRecord, _ display: inout [String: String]) -> String {
        // The record's cwd is authoritative; the encoded folder name is only a fallback.
        let path = (r.sessionCwd?.isEmpty == false) ? r.sessionCwd! : TranscriptLoader.decodeProjectFolder(r.projectFolder)
        let normalized = normalizePath(path)
        if display[normalized] == nil { display[normalized] = path }
        return normalized
    }

    private static func normalizePath(_ path: String) -> String {
        var p = path.replacingOccurrences(of: "\\", with: "/")
        while p.count > 1 && p.hasSuffix("/") { p.removeLast() }
        return p.uppercased()
    }

    private static func projectPath(_ records: [UsageRecord]) -> String {
        records.first { $0.sessionCwd?.isEmpty == false }?.sessionCwd ?? TranscriptLoader.decodeProjectFolder(records[0].projectFolder)
    }
}

/// Facade the UI calls: loads settings + transcripts and produces a snapshot with limit pressure.
public final class AnalysisEngine: @unchecked Sendable {
    private let loader = TranscriptLoader()
    private let loaderLock = NSLock()
    private let calibration: CalibrationStore
    private let liveClient: LiveRateLimitClient

    public let claudeDirectory: String
    public let settings: AppSettings
    public let cost: CostEstimator

    public init(settings: AppSettings = .load(), calibration: CalibrationStore? = nil) {
        self.settings = settings
        self.calibration = calibration ?? CalibrationStore(path: CalibrationStore.defaultPath)
        let override = settings.claudeDirectoryOverride?.trimmingCharacters(in: .whitespaces) ?? ""
        claudeDirectory = override.isEmpty ? TranscriptLoader.defaultClaudeDirectory : (override as NSString).expandingTildeInPath
        cost = CostEstimator.load(overridePath: settings.pricingOverridePath)
        liveClient = LiveRateLimitClient(claudeDirectory: claudeDirectory)
    }

    public var homeDirectory: String {
        var dir = claudeDirectory
        while dir.count > 1 && dir.hasSuffix("/") { dir.removeLast() }
        return (dir as NSString).deletingLastPathComponent
    }

    public func analyze(now: Date = Date()) -> UsageSnapshot {
        let (records, titles) = loaderLock.locked { (loader.loadAll(claudeDirectory: claudeDirectory), loader.sessionTitles) }
        let tiers = RateLimitReader.readTiers(homeDirectory: homeDirectory)
        let rateLimits = RateLimitReader.read(homeDirectory: homeDirectory)
        // Claude Code's cache is a real reading too, even when a live fetch replaces it for display.
        calibration.observe(rateLimits, records: records, cost: cost.cost)
        return Aggregator.build(records, now: now, cost: cost, userRateLimitTier: tiers.user, organizationRateLimitTier: tiers.org,
                                rateLimits: rateLimits, sessionTitles: titles)
    }

    /// Usage profile whose estimates are calibrated on every limit reading seen so far, including this snapshot's.
    public func profile(_ snapshot: UsageSnapshot) -> UsageProfile {
        calibration.observe(snapshot.rateLimits, records: snapshot.records, cost: cost.cost)
        return UsageProfile.build(snapshot, cost: cost, calibration: calibration.best(now: snapshot.asOf))
    }

    /// Real limits when available; otherwise the user's token budgets.
    public func pressure(_ snapshot: UsageSnapshot) -> UsagePressure {
        if let rl = snapshot.rateLimits { return UsagePressure.fromRateLimits(rl) }
        return UsagePressure.evaluate(fiveHour: snapshot.fiveHourWindow, sevenDay: snapshot.sevenDayWindow,
                                      fiveHourBudget: settings.fiveHourTokenBudget, weeklyBudget: settings.weeklyTokenBudget)
    }

    /// Fetches live limits from Anthropic's OAuth usage endpoint using Claude Code's credentials. Nil on any failure.
    public func fetchLiveRateLimits() async -> RateLimitInfo? {
        await liveClient.fetch()
    }
}
