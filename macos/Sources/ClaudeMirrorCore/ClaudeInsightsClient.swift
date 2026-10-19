import Foundation

/// Personalized tips returned by Claude, persisted so reopening the app doesn't spend usage again.
public struct AiInsightsResult: Codable, Sendable {
    public var generatedAt: Date
    public var model: String
    public var summary: String
    public var tips: [Insight]
    public var costUsd: Double?

    public init(generatedAt: Date, model: String, summary: String, tips: [Insight], costUsd: Double?) {
        self.generatedAt = generatedAt
        self.model = model
        self.summary = summary
        self.tips = tips
        self.costUsd = costUsd
    }

    enum CodingKeys: String, CodingKey {
        case generatedAt = "GeneratedAt", model = "Model", summary = "Summary", tips = "Tips", costUsd = "CostUsd"
    }

    /// Tips quote "this week" figures, so they go stale when the week resets (or after 7 days without limit data).
    public func isStale(now: Date, weeklyResetsAt: Date?) -> Bool {
        if let reset = weeklyResetsAt { return generatedAt < UsageProfile.weekStart(now: now, reset: reset) }
        return now.timeIntervalSince(generatedAt) > UsageProfile.week
    }
}

/// A failure with a message meant for the user.
public struct InsightsError: Error, LocalizedError, Equatable {
    public var message: String
    public init(_ message: String) { self.message = message }
    public var errorDescription: String? { message }
}

/// Asks Claude for personalized tips through the locally installed Claude Code CLI (`claude -p`), so it
/// reuses the user's existing login and subscription. Only an aggregated summary (counts, model/project
/// names, timings) is sent — never transcript content. The call runs with every tool disabled, without
/// user settings/hooks/MCP servers, and without saving a session transcript (which would otherwise show
/// up in Claude Mirror's own statistics).
public final class ClaudeInsightsClient: @unchecked Sendable {
    public static let timeout: TimeInterval = 4 * 60

    public static var cachePath: String { (AppSettings.defaultDirectory as NSString).appendingPathComponent("ai-insights.json") }

    static let schema = """
        {"type":"object","properties":{\
        "summary":{"type":"string"},\
        "tips":{"type":"array","items":{"type":"object","properties":{\
        "title":{"type":"string"},\
        "why":{"type":"string"},\
        "evidence":{"type":"array","items":{"type":"string"}},\
        "actions":{"type":"array","items":{"type":"string"}},\
        "expected":{"type":"string"},\
        "category":{"type":"string","enum":["Utilization","Cost","Habits"]},\
        "impact":{"type":"string","enum":["high","medium","low"]},\
        "chart":{"type":"object","properties":{\
        "kind":{"type":"string","enum":["line","bars","column","donut","meter"]},\
        "title":{"type":"string"},\
        "unit":{"type":"string"},\
        "labels":{"type":"array","items":{"type":"string"}},\
        "values":{"type":"array","items":{"type":"number"}},\
        "target":{"type":"number"}},\
        "required":["title","unit","labels","values"]}},\
        "required":["title","why","evidence","actions","expected","category","impact"]}}},\
        "required":["summary","tips"]}
        """

    private let cliPathOverride: String?

    public init(cliPathOverride: String? = nil) {
        self.cliPathOverride = cliPathOverride
    }

    /// Folders the CLI is installed to by its installers and package managers. GUI apps on macOS start
    /// with a minimal PATH, so these are searched (and handed to the child) explicitly.
    static var knownInstallDirectories: [String] {
        let home = Paths.home as NSString
        return [home.appendingPathComponent(".claude/local"), home.appendingPathComponent(".local/bin"),
                "/opt/homebrew/bin", "/usr/local/bin", home.appendingPathComponent(".npm-global/bin"),
                home.appendingPathComponent(".bun/bin"), home.appendingPathComponent(".volta/bin")]
    }

    /// The claude executable: settings override, then PATH, then the default install locations.
    public func findClaudeExecutable() -> String? {
        let fm = FileManager.default
        if let override = cliPathOverride?.trimmingCharacters(in: .whitespaces), !override.isEmpty {
            let path = (override as NSString).expandingTildeInPath
            if fm.isExecutableFile(atPath: path) { return path }
        }
        let pathDirs = (ProcessInfo.processInfo.environment["PATH"] ?? "").split(separator: ":").map(String.init)
        for dir in pathDirs + Self.knownInstallDirectories {
            let candidate = (dir as NSString).appendingPathComponent("claude")
            if fm.isExecutableFile(atPath: candidate) { return candidate }
        }
        return nil
    }

    private final class Box: @unchecked Sendable {
        var stdout = Data()
        var stderr = Data()
        var timedOut = false
        var timer: DispatchWorkItem?
    }

    /// Runs the CLI with the prompt on stdin. Throws `InsightsError` with a user-facing message on failure,
    /// or `CancellationError` when the calling task is cancelled.
    public func run(prompt: String, model: String) async throws -> AiInsightsResult {
        guard let exe = findClaudeExecutable() else {
            throw InsightsError("Claude Code CLI not found. Install Claude Code, or set its path in Settings (claude must be executable).")
        }
        // A child that exits before reading stdin must not take the app down with SIGPIPE.
        signal(SIGPIPE, SIG_IGN)

        let process = Process()
        process.executableURL = URL(fileURLWithPath: exe)
        process.arguments = ["-p", "--model", model, "--tools", "", "--no-session-persistence", "--strict-mcp-config",
                             "--setting-sources", "", "--output-format", "json", "--json-schema", Self.schema]
        // A neutral directory so no project CLAUDE.md is picked up.
        process.currentDirectoryURL = FileManager.default.temporaryDirectory
        var env = ProcessInfo.processInfo.environment
        // Launched from inside a Claude Code terminal, the child would otherwise think it is nested.
        env.removeValue(forKey: "CLAUDECODE")
        let exeDir = ((exe as NSString).resolvingSymlinksInPath as NSString).deletingLastPathComponent
        let path = [(exe as NSString).deletingLastPathComponent, exeDir] + Self.knownInstallDirectories + [env["PATH"] ?? "/usr/bin:/bin:/usr/sbin:/sbin"]
        env["PATH"] = path.joined(separator: ":")
        process.environment = env

        let stdin = Pipe(), stdout = Pipe(), stderr = Pipe()
        process.standardInput = stdin
        process.standardOutput = stdout
        process.standardError = stderr

        do {
            try process.run()
        } catch {
            throw InsightsError("Could not start Claude Code (\(exe)): \(error.localizedDescription)")
        }

        let box = Box()
        let status: Int32 = await withTaskCancellationHandler {
            await withCheckedContinuation { continuation in
                let timer = DispatchWorkItem {
                    if process.isRunning {
                        box.timedOut = true
                        process.terminate()
                    }
                }
                box.timer = timer
                DispatchQueue.global().asyncAfter(deadline: .now() + Self.timeout, execute: timer)
                DispatchQueue.global().async {
                    let group = DispatchGroup()
                    group.enter()
                    DispatchQueue.global().async {
                        box.stdout = stdout.fileHandleForReading.readDataToEndOfFile()
                        group.leave()
                    }
                    group.enter()
                    DispatchQueue.global().async {
                        box.stderr = stderr.fileHandleForReading.readDataToEndOfFile()
                        group.leave()
                    }
                    let input = stdin.fileHandleForWriting
                    try? input.write(contentsOf: Data(prompt.utf8)) // exited before reading stdin; stderr explains why
                    try? input.close()
                    group.wait()
                    process.waitUntilExit()
                    box.timer?.cancel()
                    continuation.resume(returning: process.terminationStatus)
                }
            }
        } onCancel: {
            if process.isRunning { process.terminate() }
        }

        try Task.checkCancellation()
        if box.timedOut { throw InsightsError("Claude didn't answer within \(Int(Self.timeout / 60)) minutes.") }
        let output = String(decoding: box.stdout, as: UTF8.self)
        if output.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
            throw InsightsError("Claude Code exited with code \(status): \(Self.trim(String(decoding: box.stderr, as: UTF8.self)))")
        }
        return try Self.parseCliOutput(output, model: model, now: Date())
    }

    /// Parses `claude -p --output-format json` output; the schema-shaped answer is under "structured_output".
    public static func parseCliOutput(_ stdout: String, model: String, now: Date) throws -> AiInsightsResult {
        guard let root = JSON.object(JSON.parse(stdout)) else {
            throw InsightsError("Unexpected output from Claude Code: \(trim(stdout))")
        }
        let resultText = JSON.string(root["result"]) ?? ""
        if JSON.isTrue(root["is_error"]) {
            throw InsightsError("Claude Code reported an error: \(trim(resultText))")
        }
        let costUsd = JSON.double(root["total_cost_usd"])

        if let structured = JSON.object(root["structured_output"]) {
            return fromStructured(structured, model: model, now: now, costUsd: costUsd)
        }
        // Fallback: the model answered in plain text or as JSON inside "result".
        if let inner = JSON.object(JSON.parse(resultText)) {
            return fromStructured(inner, model: model, now: now, costUsd: costUsd)
        }
        return AiInsightsResult(generatedAt: now, model: model, summary: resultText.trimmingCharacters(in: .whitespacesAndNewlines),
                                tips: [], costUsd: costUsd)
    }

    private static func fromStructured(_ o: [String: Any], model: String, now: Date, costUsd: Double?) -> AiInsightsResult {
        var tips: [Insight] = []
        for item in JSON.array(o["tips"]) ?? [] {
            guard let t = JSON.object(item), let title = JSON.string(t["title"]),
                  !title.trimmingCharacters(in: .whitespaces).isEmpty else { continue }
            let impact: InsightImpact
            switch (JSON.string(t["impact"]) ?? "").lowercased() {
            case "high": impact = .high
            case "medium": impact = .medium
            case "low": impact = .low
            default: impact = .info
            }
            let expected = JSON.string(t["expected"])
            tips.append(Insight(JSON.string(t["category"]) ?? "Habits", title, JSON.string(t["why"]) ?? JSON.string(t["detail"]) ?? "", impact,
                                evidence: strings(t["evidence"]), actions: strings(t["actions"]),
                                expected: (expected?.isEmpty ?? true) ? nil : expected,
                                chart: parseChart(t["chart"])))
        }
        return AiInsightsResult(generatedAt: now, model: model, summary: JSON.string(o["summary"]) ?? "", tips: tips, costUsd: costUsd)
    }

    /// A usable chart: 1-12 values with matching labels (a single value needs a target); anything else is dropped.
    private static func parseChart(_ value: Any?) -> TipChart? {
        guard let c = JSON.object(value) else { return nil }
        let labels = strings(c["labels"])
        let raw = JSON.array(c["values"]) ?? []
        let values = raw.compactMap { JSON.double($0) }
        guard labels.count == values.count, (1...12).contains(labels.count) else { return nil }
        let target = JSON.double(c["target"])
        if labels.count == 1 && target == nil { return nil } // a lone number needs something to compare against
        return TipChart(title: JSON.string(c["title"]) ?? "", unit: JSON.string(c["unit"]) ?? "", labels: labels, values: values,
                        target: target, kind: TipCharts.parse(JSON.string(c["kind"])))
    }

    // MARK: Prompt

    /// The prompt: instructions plus the aggregated usage summary.
    public static func buildPrompt(summaryJson: String) -> String {
        """
        You are a usage coach for a Claude Code subscriber. Below is an aggregated summary of their
        Claude Code usage, computed locally by the Claude Mirror app (no conversation content).
        Costs are estimates at API list prices: the user pays a flat subscription, so treat cost as
        a measure of how fast they consume their 5-hour and weekly limits. "estPercent" values are
        estimates calibrated against the current window's real limit percentage.

        Their main goal: get the MAXIMUM value out of the subscription. That means using the capacity
        they pay for (weekly capacity that would otherwise expire, underused 5-hour windows, idle days)
        without getting locked out at bad times. Second goal: spend fewer tokens on the same work.

        Give 4 to 6 tips. Be brief: the user scans these on a dashboard card, so every word must earn
        its place. No filler, no restating the title. Plain text only (no markdown).
        For each tip:
        - "title": the advice itself in at most 8 words, e.g. "Use the 56% left before Fri 18:00".
        - "why": one sentence, at most 15 words.
        - "evidence": 1-2 facts, at most 10 words each, quoted from the data. Every number must come
          from the summary; never invent figures.
        - "actions": 1-2 steps, at most 15 words each, tailored to their schedule and projects
          ("Thu 19:00: run /usage; under 70%, start a test pass in bolo"). Exact commands where relevant.
        - "expected": the payoff in at most 10 words, quantified where possible.
        - "chart" (include it whenever numbers make the point faster than words). Values are copied
          from the summary, never computed. Pick "kind" by what the numbers show, and use different
          kinds across tips where the data allows — a page of identical bar charts is hard to scan:
            "meter": ONE value against a target or limit (labels: 1 item, "target" required), e.g. this
                     week's weeklyPercent vs 100, or a project's avg context vs the 100K fresh-context point.
            "line": change over time, 3-12 points in time order (weeks, days, hours).
            "donut": parts of one whole, 2-6 slices that add up (shares of usage by model or project).
            "bars": a ranking of named things (projects, models, sessions), largest first.
            "column": a few short categories side by side (weekdays).
          "unit" is a short suffix like "%", "turns", "tok" or "$". "target" is an optional reference line
          or the meter's goal. Short labels ("Mon", "Sep 18", "bolo").
        At least half the tips should be about utilization (category "Utilization").

        Rules:
        - Go beyond the "ruleFindings" (already shown to the user); don't just restate them.
        - Only mention Claude Code features that exist: /clear, /compact, /context, /model, /usage, plan mode,
          subagents, CLAUDE.md, @file references, MCP server configuration, git worktrees for parallel sessions.
          The "opusplan" model setting uses Opus in plan mode and Sonnet for execution.
        - The 5-hour window starts with the first message after the previous window expired.
        - The prompt cache expires after about an hour without activity, independent of the 5-hour window.
        - contextSizeTurns counts turns; "share of usage" figures are cost-weighted. Don't mix the two.
        - "summary": at most 2 short sentences (35 words): how much of the plan they use and the single biggest opportunity.
        - category: Utilization, Cost or Habits. impact: high, medium or low.

        Usage summary (JSON):
        \(summaryJson)
        """
    }

    /// Aggregated, content-free summary for the prompt.
    public static func buildUsageSummary(_ s: UsageSnapshot, cost: CostEstimator, plan: SubscriptionPlan, ruleFindings: [Insight]) -> String {
        buildUsageSummary(UsageProfile.build(s, cost: cost), cost: cost, plan: plan, ruleFindings: ruleFindings)
    }

    public static func buildUsageSummary(_ p: UsageProfile, cost: CostEstimator, plan: SubscriptionPlan, ruleFindings: [Insight]) -> String {
        let recent = p.recent
        func usd(_ rs: [UsageRecord]) -> Double { round(rs.sum(cost.cost), 2) }
        let total = max(0.01, p.recentCostUsd)
        func d(_ t: Date) -> OrderedJSON { .string(DateText.long(t)) }
        func r1(_ v: Double?) -> OrderedJSON { .optional(v.map { round($0, 1) }) }

        let models = recent.orderedGroups(by: \.model)
            .map { (model: $0.key, turns: $0.items.count, usd: usd($0.items)) }
            .stableSorted { $0.usd > $1.usd }
            .map { m -> OrderedJSON in
                .object([("model", .string(m.model)), ("turns", .int(m.turns)), ("usd", .double(m.usd)), ("share", .double(round(m.usd / total, 3)))])
            }

        let topSessions = recent.orderedGroups(by: \.sessionId)
            .map { g -> (usd: Double, json: OrderedJSON) in
                let items = g.items
                let value = usd(items)
                let contexts = items.map(UsageProfile.contextTokens)
                return (value, .object([
                    ("project", .string(UsageProfile.projectName(items[0]))),
                    ("started", d(items[0].timestamp)),
                    ("durationMinutes", .int(Int(items[items.count - 1].timestamp.timeIntervalSince(items[0].timestamp) / 60))),
                    ("turns", .int(items.count)),
                    ("models", .array(items.map(\.model).orderedGroups { $0 }.map { .string($0.key) })),
                    ("usd", .double(value)),
                    ("avgContextTokens", .int(Int(contexts.map(Double.init).average))),
                    ("maxContextTokens", .int(contexts.max() ?? 0)),
                ]))
            }
            .stableSorted { $0.usd > $1.usd }
            .prefix(10)
            .map(\.json)

        let summary = OrderedJSON.object([
            ("asOf", d(p.asOf)),
            ("plan", .string(Plans.label(plan))),
            ("planMonthlyUsd", .optional(Plans.monthlyUsd(plan))),
            ("limitsNow", .object([
                ("fiveHourPercent", .optional(p.fiveHourPercent)),
                ("fiveHourResetsAt", .optional(p.fiveHourResetsAt.map(DateText.long))),
                ("weeklyPercent", .optional(p.weeklyPercent)),
                ("weeklyResetsAt", .optional(p.weeklyResetsAt.map(DateText.long))),
            ])),
            ("weeklyHistory", .array(p.weeks.map { w in
                .object([("start", d(w.start)), ("end", d(w.end)), ("current", .bool(w.isCurrent)),
                         ("usd", .double(round(w.costUsd, 2))), ("estPercent", r1(w.estimatedPercent))])
            })),
            ("fiveHourWindowsLast30Days", .array(p.fiveHourBlocks.map { b in
                .object([("start", d(b.start)), ("turns", .int(b.turns)), ("usd", .double(round(b.costUsd, 2))), ("estPercent", r1(b.estimatedPercent))])
            })),
            ("rhythm", .object([
                ("turnsByLocalHour", .array(p.turnsByHour.map(OrderedJSON.int))),
                ("turnsByWeekdayMonFirst", .array(p.turnsByWeekday.map(OrderedJSON.int))),
                ("activeDaysLast30", .int(p.activeDays)),
                ("idleDaysLast30", .int(p.idleDays)),
                ("commonStretchStartHour", .optional(p.commonStartHour)),
                ("avgStretchHours", .double(round(p.avgStretchHours, 1))),
                ("stretches", .int(p.stretches)),
            ])),
            ("last30Days", .object([
                ("turns", .int(recent.count)),
                ("sessions", .int(Set(recent.map(\.sessionId)).count)),
                ("inputTokens", .int(recent.sumInt(\.inputTokens))),
                ("outputTokens", .int(recent.sumInt(\.outputTokens))),
                ("cacheWriteTokens", .int(recent.sumInt(\.cacheCreationTokens))),
                ("cacheReadTokens", .int(recent.sumInt(\.cacheReadTokens))),
                ("apiEquivalentUsd", .double(round(p.recentCostUsd, 2))),
            ])),
            ("models", .array(models)),
            ("projects", .array(p.projects.prefix(8).map { x in
                .object([("name", .string(x.name)), ("sessions", .int(x.sessions)), ("turns", .int(x.turns)),
                         ("usd", .double(round(x.costUsd, 2))), ("share", .double(round(x.share, 3))),
                         ("opusShare", .double(round(x.opusShare, 2))), ("avgContextTokens", .int(x.avgContextTokens)),
                         ("peakContextTokens", .int(x.peakContextTokens))])
            })),
            ("topSessions", .array(Array(topSessions))),
            ("contextSizeTurns", .object([
                ("under50k", .int(recent.filter { UsageProfile.contextTokens($0) < 50_000 }.count)),
                ("from50kTo150k", .int(recent.filter { (50_000..<InsightsEngine.largeContextTokens).contains(UsageProfile.contextTokens($0)) }.count)),
                ("over150k", .int(recent.filter { UsageProfile.contextTokens($0) >= InsightsEngine.largeContextTokens }.count)),
            ])),
            ("companion", companion(CoachEngine.build(p, cost: cost))),
            ("ruleFindings", .array(ruleFindings.map { .string($0.title) })),
        ])
        return summary.serialized()
    }

    private static func companion(_ c: CoachReport) -> OrderedJSON {
        .object([
            ("weekdayAvgMonFirst", c.weekdays.map { w in
                .array(w.days.map { d in
                    .object([("day", .string(d.label)), ("estPercentOfWeek", .optional(d.avgPercent.map { round($0, 1) })),
                             ("shareOfUsage", .double(round(d.share, 3)))])
                })
            } ?? .null),
            ("idleHours", c.quiet.map { q in
                .object([("fromHour", .int(q.startHour)), ("hours", .int(q.hours)),
                         ("fiveHourWindowsPerActiveDay", .double(round(q.windowsPerActiveDay, 1)))])
            } ?? .null),
            ("freshContext", c.context.map { x in
                .object([("freshAtTokens", .int(x.freshAtTokens)), ("medianTurnsToReach", .optional(x.medianTurnsToFresh)),
                         ("turnPastVsUnder50kCostRatio", .optional(x.costMultiplier.map { round($0, 1) })),
                         ("sessionsPast", .int(x.sessionsPastFresh)), ("shareOfUsagePast", .double(round(x.shareOfUsagePastFresh, 3)))])
            } ?? .null),
        ])
    }

    // MARK: Cache

    public static func loadCached(path: String? = nil) -> AiInsightsResult? {
        guard let data = FileManager.default.contents(atPath: path ?? cachePath) else { return nil }
        let decoder = JSONDecoder()
        decoder.dateDecodingStrategy = .iso8601
        return try? decoder.decode(AiInsightsResult.self, from: data)
    }

    public static func saveCached(_ result: AiInsightsResult, path: String? = nil) throws {
        let path = path ?? cachePath
        let encoder = JSONEncoder()
        encoder.dateEncodingStrategy = .iso8601
        encoder.outputFormatting = [.prettyPrinted]
        try FileManager.default.createDirectory(atPath: (path as NSString).deletingLastPathComponent, withIntermediateDirectories: true)
        try encoder.encode(result).write(to: URL(fileURLWithPath: path), options: .atomic)
    }

    // MARK: Helpers

    private static func strings(_ value: Any?) -> [String] {
        (JSON.array(value) ?? []).compactMap { JSON.string($0) }.filter { !$0.isEmpty }
    }

    private static func round(_ x: Double, _ digits: Int) -> Double {
        let scale = pow(10.0, Double(digits))
        return (x * scale).rounded(.toNearestOrEven) / scale
    }

    private static func trim(_ s: String) -> String {
        let t = s.trimmingCharacters(in: .whitespacesAndNewlines)
        if t.isEmpty { return "(no output)" }
        return t.count > 400 ? String(t.prefix(400)) + "…" : t
    }
}
