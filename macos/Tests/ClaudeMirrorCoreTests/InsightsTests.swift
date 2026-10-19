import XCTest
@testable import ClaudeMirrorCore

final class InsightsEngineTests: XCTestCase {
    let now = utc(2026, 9, 20, 12)

    func snapshot(_ records: [UsageRecord], _ limits: RateLimitInfo? = nil) -> UsageSnapshot {
        Aggregator.build(records, now: now, cost: defaultCost, timeZone: TimeZone(identifier: "UTC")!, rateLimits: limits)
    }

    func weekly(_ percent: Int, untilReset: TimeInterval) -> RateLimitInfo {
        limits(now, weekly: percent, weeklyReset: now.addingTimeInterval(untilReset))
    }

    func testNoRecentActivityYieldsSingleInfo() {
        let insights = InsightsEngine.analyze(snapshot([turn(now.adding(days: -60))]), cost: defaultCost, plan: .pro)
        XCTAssertEqual(insights.count, 1)
        XCTAssertEqual(insights[0].impact, .info)
    }

    func testOpusHeavyUsageSuggestsSonnetWithSavings() throws {
        let records = (0..<20).map { turn(now.adding(hours: Double(-$0)), model: "claude-opus-5", input: 100_000, output: 50_000) }
        let matches = InsightsEngine.analyze(snapshot(records), cost: defaultCost, plan: .max20x).filter { $0.title.hasPrefix("Opus") }
        XCTAssertEqual(matches.count, 1)
        let insight = matches[0]
        XCTAssertEqual(insight.impact, .high)
        XCTAssertEqual(insight.evidence.count, 3)
        XCTAssertTrue(insight.actions.contains { $0.contains("/model sonnet") })
        // Sonnet is 1/5 of Opus in the bundled table → 80% savings.
        let opusCost = records.sum(defaultCost.cost)
        XCTAssertEqual(try XCTUnwrap(insight.savingsUsd), opusCost * 0.8, accuracy: 1e-6)
    }

    func testWeeklyPaceAheadOfScheduleWarns() {
        // 80% used with half the week left → projected 160%.
        let insights = InsightsEngine.analyze(snapshot([turn(now.adding(hours: -1))], weekly(80, untilReset: 3.5 * 86_400)), cost: defaultCost, plan: .pro)
        let pace = insights.filter { $0.title.hasPrefix("On pace to hit the weekly limit") }
        XCTAssertEqual(pace.count, 1)
        XCTAssertEqual(pace.first?.impact, .high)
    }

    func testUnusedWeeklyCapacityNearResetIsAnOpportunity() throws {
        let insights = InsightsEngine.analyze(snapshot([turn(now.adding(hours: -1))], weekly(20, untilReset: 86_400)), cost: defaultCost, plan: .pro)
        let tip = try XCTUnwrap(insights.first { $0.title.contains("of this week's capacity expires") })
        XCTAssertEqual(tip.category, "Utilization")
        XCTAssertTrue(tip.title.hasPrefix("80%"))
        XCTAssertFalse(tip.actions.isEmpty)
        XCTAssertNotNil(tip.expected)
    }

    func testColdCacheRebuildsAfterLongPausesAreCounted() throws {
        var records: [UsageRecord] = []
        for i in 0..<4 {
            let start = now.adding(days: Double(-i - 1))
            records.append(turn(start, session: "s\(i)", cacheRead: 100_000))
            records.append(turn(start.adding(hours: 2), session: "s\(i)", cacheWrite: 500_000)) // after the cache expired
        }
        let tip = try XCTUnwrap(InsightsEngine.analyze(snapshot(records), cost: defaultCost, plan: .pro).first { $0.title.contains("cold cache rebuilds") })
        XCTAssertTrue(tip.title.hasPrefix("4 "))
        // Premium over a warm read: 2M tokens × (3.75 − 0.3) $/M on Sonnet.
        XCTAssertEqual(try XCTUnwrap(tip.savingsUsd), 2 * 3.45, accuracy: 1e-6)
    }

    func testLargeContextShareIsFlagged() {
        let records = (0..<10).map { turn(now.adding(hours: Double(-$0)), cacheRead: 300_000) }
        XCTAssertTrue(InsightsEngine.analyze(snapshot(records), cost: defaultCost, plan: .pro).contains { $0.title.contains("150K+ context") })
    }

    func testLowUsageOnMaxSuggestsSmallerPlan() throws {
        // ~$0.018/turn on Sonnet, tiny compared to $200/month.
        let records = (0..<30).map { turn(now.adding(days: Double(-$0))) }
        let tip = try XCTUnwrap(InsightsEngine.analyze(snapshot(records), cost: defaultCost, plan: .max20x).first { $0.title.contains("over-provisioned") })
        XCTAssertTrue(tip.actions.contains { $0.contains("Max 5x") })
        XCTAssertEqual(tip.expected, "Save $100/month.")
    }

    func testResultsAreOrderedByImpact() {
        let records = (0..<20).map { turn(now.adding(hours: Double(-$0)), model: "claude-opus-5", input: 100_000, output: 50_000, cacheRead: 300_000) }
        let impacts = InsightsEngine.analyze(snapshot(records), cost: defaultCost, plan: .unknown).map(\.impact.rawValue)
        XCTAssertEqual(impacts, impacts.sorted(by: >))
    }
}

final class UsageProfileTests: XCTestCase {
    let now = utc(2026, 9, 20, 12)

    func testPastWeeksAreCalibratedAgainstCurrentPercent() throws {
        // Current week (started 2 days ago): $6 = 20% → $0.30 per percent. Previous week: $15 → 50%.
        var records = [dollarTurn(now.adding(days: -1)), dollarTurn(now.adding(days: -1.5))]
        records += (0..<5).map { dollarTurn(now.adding(days: -3 - Double($0) * 0.5)) }
        let snapshot = Aggregator.build(records, now: now, cost: defaultCost, rateLimits: limits(now, weekly: 20, weeklyReset: now.adding(days: 5)))

        let p = UsageProfile.build(snapshot, cost: defaultCost)
        XCTAssertEqual(p.completedWeeks.count, 1)
        XCTAssertEqual(try XCTUnwrap(p.completedWeeks[0].estimatedPercent), 50, accuracy: 1e-6)
        XCTAssertEqual(p.currentWeek?.estimatedPercent, 20)
    }

    func testFiveHourBlocksStartAtFirstMessageAfterExpiry() throws {
        let records = [
            dollarTurn(now.adding(hours: -20)), dollarTurn(now.adding(hours: -17)), // block 1 (within 5h of -20)
            dollarTurn(now.adding(hours: -14)),                                       // block 2
            dollarTurn(now.adding(hours: -1)),                                        // block 3 = current
        ]
        // Current window: $3 = 30% → $0.10 per percent, so block 1 ($6) ≈ 60%.
        let snapshot = Aggregator.build(records, now: now, cost: defaultCost,
                                        rateLimits: limits(now, weekly: 10, weeklyReset: now.adding(days: 3), fiveHour: 30, fiveReset: now.adding(hours: 4)))
        let p = UsageProfile.build(snapshot, cost: defaultCost)
        XCTAssertTrue(p.fiveHourCalibrated)
        XCTAssertEqual(p.fiveHourBlocks.count, 3)
        XCTAssertEqual(p.fiveHourBlocks[0].turns, 2)
        XCTAssertEqual(try XCTUnwrap(p.fiveHourBlocks[0].estimatedPercent), 60, accuracy: 1e-6)
    }

    func testLowWeeklyHistoryProducesUtilizationCardWithActions() throws {
        var records = [dollarTurn(now.adding(days: -1)), dollarTurn(now.adding(days: -1.5))] // $6 = 20%
        records.append(dollarTurn(now.adding(days: -4)))                                       // $3 → 10%
        let snapshot = Aggregator.build(records, now: now, cost: defaultCost, rateLimits: limits(now, weekly: 20, weeklyReset: now.adding(days: 5)))

        let tip = try XCTUnwrap(InsightsEngine.analyze(snapshot, cost: defaultCost, plan: .max5x).first { $0.title.hasPrefix("You use about") })
        XCTAssertEqual(tip.impact, .high)
        XCTAssertTrue(tip.evidence.contains { $0.contains("10%") })
        XCTAssertGreaterThanOrEqual(tip.actions.count, 3)
        XCTAssertTrue(tip.expected?.contains("8×") == true)
    }

    func testHittingFiveHourLimitIsReported() throws {
        var records: [UsageRecord] = []
        for d in 1...3 {
            records += (0..<10).map { dollarTurn(now.adding(days: Double(-d), minutes: Double($0 * 10)), session: "s\(d)") } // $30 per window
        }
        records.append(dollarTurn(now.adding(hours: -1)))
        // Current window $3 = 10% → $0.30 per percent → each past window ≈ 100%.
        let snapshot = Aggregator.build(records, now: now, cost: defaultCost,
                                        rateLimits: limits(now, weekly: 30, weeklyReset: now.adding(days: 3), fiveHour: 10, fiveReset: now.adding(hours: 4)))
        let tip = try XCTUnwrap(InsightsEngine.analyze(snapshot, cost: defaultCost, plan: .pro).first { $0.title.hasPrefix("You hit the 5-hour limit") })
        XCTAssertEqual(tip.impact, .high)
        XCTAssertTrue(tip.evidence.contains { $0.contains("90%+") })
    }
}

final class ClaudeInsightsClientTests: XCTestCase {
    let now = utc(2026, 9, 20, 12)

    func testParsesStructuredOutput() throws {
        let stdout = """
            {"type":"result","is_error":false,"total_cost_usd":0.05,"result":"ignored",
             "structured_output":{"summary":"Mostly Opus.","tips":[
               {"title":"Use Sonnet","why":"Cheaper.","evidence":["96% Opus"],"actions":["/model sonnet","Opus for planning"],"expected":"Half the usage","category":"Cost","impact":"high"},
               {"title":"","detail":"skipped: no title","category":"Cost","impact":"low"},
               {"title":"Clear more","detail":"Smaller context.","category":"Habits","impact":"Medium"}]}}
            """
        let r = try ClaudeInsightsClient.parseCliOutput(stdout, model: "sonnet", now: now)
        XCTAssertEqual(r.summary, "Mostly Opus.")
        XCTAssertEqual(r.costUsd, 0.05)
        XCTAssertEqual(r.tips.count, 2)
        XCTAssertEqual(r.tips[0].impact, .high)
        XCTAssertEqual(r.tips[0].detail, "Cheaper.")
        XCTAssertEqual(r.tips[0].evidence, ["96% Opus"])
        XCTAssertEqual(r.tips[0].actions.count, 2)
        XCTAssertEqual(r.tips[0].expected, "Half the usage")
        XCTAssertEqual(r.tips[1].impact, .medium)
        XCTAssertTrue(r.tips[1].actions.isEmpty)
        XCTAssertEqual(r.tips[1].category, "Habits")
    }

    func testParsesTipChartsAndDropsMalformedOnes() throws {
        let stdout = """
            {"type":"result","is_error":false,"structured_output":{"summary":"S","tips":[
               {"title":"Fill the week","why":"W","evidence":[],"actions":[],"expected":"E","category":"Utilization","impact":"high",
                "chart":{"title":"Weekly use","unit":"%","labels":["Sep 11","Sep 18","Now"],"values":[99.3,47.9,44],"target":80}},
               {"title":"Mismatched","why":"W","evidence":[],"actions":[],"expected":"E","category":"Habits","impact":"low",
                "chart":{"title":"Bad","unit":"%","labels":["a","b"],"values":[1]}}]}}
            """
        let r = try ClaudeInsightsClient.parseCliOutput(stdout, model: "sonnet", now: now)
        let chart = try XCTUnwrap(r.tips[0].chart)
        XCTAssertEqual(chart.title, "Weekly use")
        XCTAssertEqual(chart.labels, ["Sep 11", "Sep 18", "Now"])
        XCTAssertEqual(chart.values, [99.3, 47.9, 44])
        XCTAssertEqual(chart.target, 80)
        XCTAssertNil(r.tips[1].chart)
    }

    func testInfersChartKindFromTheData() {
        let cases: [([String], [Double], String, TipChartKind)] = [
            (["Sep 4", "Sep 11", "Sep 18", "Oct 2"], [7, 119, 78, 71], "%", .line),
            (["06", "07", "08", "09"], [39, 60, 125, 292], "turns", .line),
            (["Mon", "Tue", "Wed", "Thu"], [9, 9, 1, 21], "%", .column),
            (["bounce-town", "bolo", "run-amok"], [222_000, 131_000, 396_000], "tok", .bars),
            (["Opus", "Sonnet", "Haiku"], [70, 25, 5], "%", .donut),
        ]
        for (labels, values, unit, expected) in cases {
            XCTAssertEqual(TipCharts.resolve(TipChart(title: "t", unit: unit, labels: labels, values: values)), expected, labels.joined(separator: ","))
        }
    }

    func testChartKindFromClaudeIsKeptOnlyWhenTheDataFits() {
        let shares = TipChart(title: "t", unit: "%", labels: ["a", "b"], values: [60, 40])
        var bars = shares; bars.kind = .bars
        var line = shares; line.kind = .line
        XCTAssertEqual(TipCharts.resolve(bars), .bars)
        // A line needs at least three points; a meter exactly one value.
        XCTAssertNotEqual(TipCharts.resolve(line), .line)
        XCTAssertEqual(TipCharts.resolve(TipChart(title: "t", unit: "%", labels: ["This week"], values: [71], target: 100)), .meter)
    }

    func testParsesMeterChartAndRejectsLoneValueWithoutTarget() throws {
        let stdout = """
            {"type":"result","is_error":false,"structured_output":{"summary":"S","tips":[
               {"title":"A","why":"W","evidence":[],"actions":[],"expected":"E","category":"Utilization","impact":"high",
                "chart":{"kind":"meter","title":"This week","unit":"%","labels":["Used"],"values":[71],"target":100}},
               {"title":"B","why":"W","evidence":[],"actions":[],"expected":"E","category":"Habits","impact":"low",
                "chart":{"kind":"meter","title":"Lone","unit":"%","labels":["Used"],"values":[71]}}]}}
            """
        let r = try ClaudeInsightsClient.parseCliOutput(stdout, model: "sonnet", now: now)
        XCTAssertEqual(r.tips[0].chart?.kind, .meter)
        XCTAssertNil(r.tips[1].chart)
    }

    func testFallsBackToJsonInsideResult() throws {
        let inner = #"{"summary":"S","tips":[{"title":"T","detail":"D","category":"Cost","impact":"low"}]}"#
        let stdout = String(data: try JSONSerialization.data(withJSONObject: ["type": "result", "is_error": false, "result": inner]), encoding: .utf8)!
        let r = try ClaudeInsightsClient.parseCliOutput(stdout, model: "haiku", now: now)
        XCTAssertEqual(r.summary, "S")
        XCTAssertEqual(r.tips.count, 1)
        XCTAssertEqual(r.tips.first?.impact, .low)
    }

    func testPlainTextResultBecomesSummary() throws {
        let r = try ClaudeInsightsClient.parseCliOutput(#"{"type":"result","is_error":false,"result":"Just text."}"#, model: "sonnet", now: now)
        XCTAssertEqual(r.summary, "Just text.")
        XCTAssertTrue(r.tips.isEmpty)
    }

    func testErrorsBecomeInsightsErrors() {
        for (stdout, expected) in [(#"{"type":"result","is_error":true,"result":"Not logged in"}"#, "Not logged in"), ("not json at all", "Unexpected output")] {
            XCTAssertThrowsError(try ClaudeInsightsClient.parseCliOutput(stdout, model: "sonnet", now: now)) { error in
                XCTAssertTrue((error as? InsightsError)?.message.contains(expected) == true)
            }
        }
    }

    func testSummaryContainsAggregatesButNoTranscriptContent() throws {
        let records = [
            UsageRecord(timestamp: now.adding(hours: -2), sessionId: "s1", uuid: "u1", sessionCwd: "/work/app", projectFolder: "-work-app",
                        model: "claude-opus-5", inputTokens: 10, outputTokens: 20, cacheCreationTokens: 30, cacheReadTokens: 40),
            UsageRecord(timestamp: now.adding(hours: -1), sessionId: "s1", uuid: "u2", sessionCwd: "/work/app", projectFolder: "-work-app",
                        model: "claude-sonnet-5", inputTokens: 1, outputTokens: 2, cacheCreationTokens: 3, cacheReadTokens: 4),
        ]
        let snapshot = Aggregator.build(records, now: now, cost: defaultCost)
        let json = ClaudeInsightsClient.buildUsageSummary(snapshot, cost: defaultCost, plan: .max5x, ruleFindings: [Insight("Cost", "Rule title", "d", .low)])

        let root = try XCTUnwrap(JSONSerialization.jsonObject(with: Data(json.utf8)) as? [String: Any])
        XCTAssertEqual(root["plan"] as? String, "Max 5x")
        XCTAssertEqual((root["last30Days"] as? [String: Any])?["turns"] as? Int, 2)
        XCTAssertEqual(((root["rhythm"] as? [String: Any])?["turnsByLocalHour"] as? [Any])?.count, 24)
        XCTAssertEqual((root["fiveHourWindowsLast30Days"] as? [Any])?.count, 1)
        XCTAssertEqual((root["models"] as? [Any])?.count, 2)
        XCTAssertEqual(((root["projects"] as? [[String: Any]])?.first)?["name"] as? String, "app")
        XCTAssertEqual((root["ruleFindings"] as? [String])?.first, "Rule title")
        XCTAssertTrue(json.hasPrefix(#"{"asOf":"#))
    }

    func testCachedResultRoundTrips() throws {
        let dir = TempDir()
        let path = dir.path + "/ai-insights.json"
        let result = AiInsightsResult(generatedAt: now, model: "sonnet", summary: "S",
                                      tips: [Insight("Cost", "T", "D", .high, actions: ["a1"], chart: TipChart(title: "c", unit: "%", labels: ["a", "b"], values: [1, 2], kind: .donut))],
                                      costUsd: 0.1)
        try ClaudeInsightsClient.saveCached(result, path: path)

        let loaded = try XCTUnwrap(ClaudeInsightsClient.loadCached(path: path))
        XCTAssertEqual(loaded.summary, "S")
        XCTAssertEqual(loaded.generatedAt, now)
        XCTAssertEqual(loaded.tips.count, 1)
        XCTAssertEqual(loaded.tips[0].impact, .high)
        XCTAssertEqual(loaded.tips[0].actions, ["a1"])
        XCTAssertEqual(loaded.tips[0].chart?.kind, .donut)
        XCTAssertNil(ClaudeInsightsClient.loadCached(path: path + ".missing"))
    }

    func testTipsGoStaleWhenTheWeekResets() {
        let cases: [(Double, Double?, Bool)] = [
            (-1, 5, false),    // generated yesterday, week started 2 days ago
            (-3, 5, true),     // generated before this week started
            (-3, nil, false),  // no limit data: under a week old
            (-8, nil, true),   // no limit data: over a week old
            (-3, -1, true),    // reset time already passed (old limit data): the week started then
            (0, -1, false),
            (-3, -9, true),    // reset passed 9 days ago: rolled forward, the week started 2 days ago
            (-1, -9, false),
        ]
        for (generatedDaysAgo, resetInDays, stale) in cases {
            let result = AiInsightsResult(generatedAt: now.adding(days: generatedDaysAgo), model: "sonnet", summary: "S", tips: [], costUsd: nil)
            XCTAssertEqual(result.isStale(now: now, weeklyResetsAt: resetInDays.map { now.adding(days: $0) }), stale, "\(generatedDaysAgo) \(String(describing: resetInDays))")
        }
    }
}
