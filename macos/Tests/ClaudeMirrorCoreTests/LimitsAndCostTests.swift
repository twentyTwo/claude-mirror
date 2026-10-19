import XCTest
@testable import ClaudeMirrorCore

final class RateLimitReaderTests: XCTestCase {
    static let sampleJSON = """
        {
          "cachedUsageUtilization": {
            "fetchedAtMs": 1788665484362,
            "accountUuid": "00000000-0000-4000-8000-0000000000aa",
            "utilization": {
              "five_hour": { "utilization": 24, "resets_at": "2026-09-06T07:29:59.722050+00:00", "limit_dollars": null, "used_dollars": null, "remaining_dollars": null, "locked_reason": null },
              "seven_day": { "utilization": 24, "resets_at": "2026-09-11T11:59:59.722070+00:00" },
              "limits": [
                { "kind": "session", "group": "session", "percent": 24, "severity": "normal", "resets_at": "2026-09-06T07:29:59.722050+00:00", "scope": null, "is_active": true },
                { "kind": "weekly_all", "group": "weekly", "percent": 24, "severity": "normal", "resets_at": "2026-09-11T11:59:59.722070+00:00", "scope": null, "is_active": false }
              ]
            }
          }
        }
        """

    func home(_ json: String) -> TempDir {
        let dir = TempDir()
        _ = dir.file(".claude.json", json)
        return dir
    }

    func testReadsCachedUtilization() throws {
        let dir = home(Self.sampleJSON)
        let info = try XCTUnwrap(RateLimitReader.read(homeDirectory: dir.path))
        XCTAssertEqual(info.fetchedAt, Date(timeIntervalSince1970: 1788665484.362))
        XCTAssertEqual(info.fiveHour?.utilizationPercent, 24)
        XCTAssertEqual(info.fiveHour!.resetsAt!.timeIntervalSince1970, utc(2026, 9, 6, 7, 29, 59).timeIntervalSince1970, accuracy: 1)
        XCTAssertEqual(info.sevenDay?.utilizationPercent, 24)
        XCTAssertEqual(info.limits.count, 2)
        XCTAssertEqual(info.drivingLimit?.kind, "session")
        XCTAssertEqual(info.drivingPercent, 24)
    }

    func testMissingCacheOrFileYieldsNil() {
        let other = home(#"{"other": true}"#)
        XCTAssertNil(RateLimitReader.read(homeDirectory: other.path))
        let empty = TempDir()
        XCTAssertNil(RateLimitReader.read(homeDirectory: empty.path))
    }

    func testReadsFloatUtilizationAndFallsBackToLimitsArray() throws {
        // Shape returned live by api.anthropic.com/api/oauth/usage: floats in the flat windows,
        // or windows nulled with percents only in limits[].
        let live = """
            {
              "five_hour": { "utilization": 12.0, "resets_at": "2026-09-06T12:40:00Z" },
              "seven_day": { "utilization": 31.0, "resets_at": "2026-09-11T12:00:00Z" },
              "limits": [
                { "kind": "session", "group": "session", "percent": 12, "severity": "normal", "resets_at": "2026-09-06T12:40:00Z", "is_active": false },
                { "kind": "weekly_all", "group": "weekly", "percent": 31, "severity": "normal", "resets_at": "2026-09-11T12:00:00Z", "is_active": true }
              ]
            }
            """
        let info = try XCTUnwrap(RateLimitReader.parseUtilization(json: live, fetchedAt: Date()))
        XCTAssertEqual(info.effectiveFiveHourPercent, 12)
        XCTAssertEqual(info.effectiveSevenDayPercent, 31)
        XCTAssertEqual(info.drivingPercent, 31) // weekly is the active limit

        let noWindows = """
            {
              "limits": [
                { "kind": "session", "group": "session", "percent": 44, "severity": "warning", "is_active": true },
                { "kind": "weekly_all", "group": "weekly", "percent": 8, "severity": "normal", "is_active": false }
              ]
            }
            """
        let info2 = try XCTUnwrap(RateLimitReader.parseUtilization(json: noWindows, fetchedAt: Date()))
        XCTAssertNil(info2.fiveHour)
        XCTAssertEqual(info2.effectiveFiveHourPercent, 44)
        XCTAssertEqual(info2.effectiveSevenDayPercent, 8)
        XCTAssertEqual(UsagePressure.fromRateLimits(info2).state, .warning) // severity from the active session limit
    }

    func testPressureUsesRealPercentAndSeverity() throws {
        let dir = home(Self.sampleJSON)
        let info = try XCTUnwrap(RateLimitReader.read(homeDirectory: dir.path))
        let p = UsagePressure.fromRateLimits(info)
        XCTAssertEqual(p.fiveHourFraction!, 0.24, accuracy: 1e-9)
        XCTAssertEqual(p.weeklyFraction!, 0.24, accuracy: 1e-9)
        XCTAssertEqual(p.state, .ok)
    }

    func testSeverityOverridesOrCombinesWithThresholds() throws {
        let cases: [(String, UsagePressureState)] = [("warning", .warning), ("critical", .high), ("locked", .high),
                                                     ("normal", .high)] // 95% but normal severity -> still High by threshold
        for (severity, expected) in cases {
            let json = Self.sampleJSON
                .replacingOccurrences(of: #""percent": 24, "severity": "normal""#, with: #""percent": 95, "severity": "\#(severity)""#)
                .replacingOccurrences(of: #""utilization": 24"#, with: #""utilization": 95"#)
            let dir = home(json)
            let info = try XCTUnwrap(RateLimitReader.read(homeDirectory: dir.path))
            XCTAssertEqual(UsagePressure.fromRateLimits(info).state, expected, severity)
        }
    }

    func testReadsTiers() {
        let dir = home(#"{"oauthAccount":{"userRateLimitTier":"default_claude_max_5x"},"organizationRateLimitTier":"org"}"#)
        let tiers = RateLimitReader.readTiers(homeDirectory: dir.path)
        XCTAssertEqual(tiers.user, "default_claude_max_5x")
        XCTAssertEqual(tiers.org, "org")
    }
}

final class LiveRateLimitClientTests: XCTestCase {
    func testParsesApiResponseShape() throws {
        let json = """
            {
              "five_hour": { "utilization": 61, "resets_at": "2026-09-06T15:30:00Z", "limit_dollars": null, "used_dollars": null, "remaining_dollars": null, "locked_reason": null },
              "seven_day": { "utilization": 43, "resets_at": "2026-09-11T11:59:59Z" },
              "limits": [
                { "kind": "session", "group": "session", "percent": 61, "severity": "warning", "resets_at": "2026-09-06T15:30:00Z", "scope": null, "is_active": true },
                { "kind": "weekly_all", "group": "weekly", "percent": 43, "severity": "normal", "resets_at": "2026-09-11T11:59:59Z", "scope": null, "is_active": false }
              ]
            }
            """
        let info = try XCTUnwrap(RateLimitReader.parseUtilization(json: json, fetchedAt: Date()))
        XCTAssertEqual(info.fiveHour?.utilizationPercent, 61)
        XCTAssertEqual(info.sevenDay?.utilizationPercent, 43)
        XCTAssertEqual(info.drivingLimit?.kind, "session")
        XCTAssertEqual(info.drivingLimit?.severity, "warning")
        XCTAssertEqual(info.drivingPercent, 61)

        let pressure = UsagePressure.fromRateLimits(info)
        XCTAssertEqual(pressure.state, .warning)
        XCTAssertEqual(pressure.fiveHourFraction!, 0.61, accuracy: 1e-9)
        XCTAssertEqual(pressure.weeklyFraction!, 0.43, accuracy: 1e-9)
    }

    func testNonObjectPayloadYieldsNil() {
        XCTAssertNil(RateLimitReader.parseUtilization(json: "[1,2]", fetchedAt: Date()))
    }

    func testMissingCredentialsYieldNilQuietly() async {
        let dir = TempDir()
        let client = LiveRateLimitClient(stores: [FileCredentialsStore(claudeDirectory: dir.path)])
        let result = await client.fetch()
        XCTAssertNil(result)
    }
}

final class CostEstimatorTests: XCTestCase {
    func record(_ model: String, _ input: Int, _ output: Int, _ cacheWrite: Int, _ cacheRead: Int) -> UsageRecord {
        UsageRecord(timestamp: utc(2026, 9, 1), sessionId: "s", uuid: "u", sessionCwd: nil, projectFolder: "f", model: model,
                    inputTokens: input, outputTokens: output, cacheCreationTokens: cacheWrite, cacheReadTokens: cacheRead)
    }

    func testEstimatesKnownModelAtPerMillionRates() {
        // 1M of each: 15 + 75 + 18.75 + 1.875 = 110.625 USD.
        XCTAssertEqual(defaultCost.estimateCost(record("claude-opus-5", 1_000_000, 1_000_000, 1_000_000, 1_000_000))!, 110.625, accuracy: 1e-9)
    }

    func testUnknownModelHasNoEstimate() {
        XCTAssertFalse(defaultCost.knowsModel("gpt-nope"))
        XCTAssertNil(defaultCost.estimateCost(record("gpt-nope", 1, 2, 3, 4)))
    }

    func testPrefixMatchingIsCaseInsensitive() {
        XCTAssertTrue(defaultCost.knowsModel("claude-opus-4-5-20260101"))
        XCTAssertTrue(defaultCost.knowsModel("Claude-Sonnet-5"))
    }

    func testOverrideFileReplacesBundledTable() {
        let dir = TempDir()
        let path = dir.file("pricing.json", #"{"models":[{"prefix":"claude-opus","input":1,"output":1,"cacheRead":1,"cacheWrite":1}]}"#)
        let cost = CostEstimator.load(overridePath: path)
        XCTAssertEqual(cost.estimateCost(record("claude-opus-5", 1_000_000, 0, 0, 0))!, 1.0, accuracy: 1e-9)
        XCTAssertFalse(cost.knowsModel("claude-sonnet-5"))
        XCTAssertTrue(CostEstimator.load(overridePath: dir.path + "/missing.json").knowsModel("claude-sonnet-5"))
    }
}

final class UsagePressureTests: XCTestCase {
    func window(_ total: Int) -> WindowUsage {
        WindowUsage(label: "w", windowStart: .distantPast, totals: UsageTotals(input: total, output: 0, cacheCreation: 0, cacheRead: 0),
                    estimatedCostUsd: 0, hasUnknownCost: false)
    }

    func testNoBudgetsMeansUnknown() {
        let p = UsagePressure.evaluate(fiveHour: window(1_000), sevenDay: window(1_000), fiveHourBudget: 0, weeklyBudget: 0)
        XCTAssertEqual(p.state, .unknown)
        XCTAssertNil(p.fiveHourFraction)
        XCTAssertNil(p.weeklyFraction)
    }

    func testWeeklyBudgetDrivesState() {
        for (used, expected) in [(10, UsagePressureState.ok), (70, .warning), (90, .high)] {
            let p = UsagePressure.evaluate(fiveHour: window(0), sevenDay: window(used * 100), fiveHourBudget: 0, weeklyBudget: 10_000)
            XCTAssertEqual(p.state, expected)
        }
    }

    func testWorstWindowWinsAndClampsAtOne() {
        let p = UsagePressure.evaluate(fiveHour: window(150_000), sevenDay: window(10), fiveHourBudget: 100_000, weeklyBudget: 1_000)
        XCTAssertEqual(p.state, .high)
        XCTAssertEqual(p.fiveHourFraction!, 1.0, accuracy: 1e-9)
        XCTAssertEqual(p.weeklyFraction!, 0.01, accuracy: 1e-9)
    }
}

final class FormattingTests: XCTestCase {
    func testCompactNumbers() {
        XCTAssertEqual(Formatting.compactTokens(999), "999")
        XCTAssertEqual(Formatting.compactTokens(1_250), "1.3K")
        XCTAssertEqual(Formatting.compactTokens(2_000_000), "2M")
        XCTAssertEqual(Formatting.compactTokens(1_540_000_000), "1.5B")
        XCTAssertEqual(Formatting.compactUsd(0.5870865), "$0.587")
        XCTAssertEqual(Formatting.compactUsd(12.34), "$12.3")
        XCTAssertEqual(Formatting.compactUsd(1234.5), "$1,235")
        XCTAssertEqual(Fmt.grouped(1_234_567), "1,234,567")
        XCTAssertEqual(Fmt.percent(0.255), "26%")
        XCTAssertEqual(Fmt.span(3 * 86_400 + 4 * 3600 + 120), "3d 4h")
        XCTAssertEqual(Fmt.span(2 * 3600 + 5 * 60), "2h 5m")
        XCTAssertEqual(Fmt.hour(-2), "22:00")
    }
}

final class AppSettingsTests: XCTestCase {
    func testColorThemeSurvivesSaveAndLoad() {
        let dir = TempDir()
        let path = dir.path + "/settings.json"
        var settings = AppSettings()
        settings.theme = .dark
        settings.colorTheme = .twilight
        settings.plan = .max5x
        settings.save(path: path)

        let loaded = AppSettings.load(path: path)
        XCTAssertEqual(loaded.theme, .dark)
        XCTAssertEqual(loaded.colorTheme, .twilight)
        XCTAssertEqual(loaded.plan, .max5x)
    }

    func testWindowsStyleSettingsLoadAndUnknownValuesFallBack() {
        let dir = TempDir()
        let path = dir.file("settings.json", #"{ "Theme": "Light", "InsightsModel": "haiku", "Plan": "Max20x", "ColorTheme": "Neon", "WeeklyTokenBudget": 5000 }"#)
        let s = AppSettings.load(path: path)
        XCTAssertEqual(s.theme, .light)
        XCTAssertEqual(s.insightsModel, "haiku")
        XCTAssertEqual(s.plan, .max20x)
        XCTAssertEqual(s.colorTheme, .default)
        XCTAssertEqual(s.weeklyTokenBudget, 5000)
    }
}
