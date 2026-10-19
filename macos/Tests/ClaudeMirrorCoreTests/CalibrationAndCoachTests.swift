import XCTest
@testable import ClaudeMirrorCore

final class CalibrationTests: XCTestCase {
    let now = utc(2026, 9, 20, 12)
    let usd: (UsageRecord) -> Double = defaultCost.cost

    func testReadingsBelowTheMinimumAreIgnored() {
        let store = CalibrationStore()
        store.observe(limits(now, weekly: 2, weeklyReset: now.adding(days: 6)), records: [dollarTurn(now.adding(hours: -1))], cost: usd)
        XCTAssertTrue(store.allSamples.isEmpty)
        XCTAssertNil(store.best(now: now).weeklyDollarsPerPercent)
    }

    func testCostIsCountedOnlyUpToWhenTheReadingWasFetched() {
        let store = CalibrationStore()
        let records = [dollarTurn(now.adding(hours: -3)), dollarTurn(now.adding(hours: -1))]
        store.observe(limits(now.adding(hours: -2), weekly: 10, weeklyReset: now.adding(days: 6)), records: records, cost: usd)
        XCTAssertEqual(store.best(now: now).weeklyDollarsPerPercent!, 0.30, accuracy: 1e-6) // $3 = 10%
    }

    func testAWindowKeepsItsHighestPercentReading() {
        let store = CalibrationStore()
        let reset = now.adding(days: 6)
        let records = [dollarTurn(now.adding(hours: -3)), dollarTurn(now.adding(hours: -1))]
        store.observe(limits(now.adding(hours: -2), weekly: 10, weeklyReset: reset), records: records, cost: usd)
        store.observe(limits(now, weekly: 30, weeklyReset: reset), records: records, cost: usd)
        store.observe(limits(now, weekly: 20, weeklyReset: reset), records: records, cost: usd) // stale lower reading

        XCTAssertEqual(store.allSamples.count, 1)
        XCTAssertEqual(store.allSamples[0].percent, 30)
        XCTAssertEqual(store.allSamples[0].costUsd, 6, accuracy: 1e-6)
    }

    func testBestIsTheLeastContaminatedRecentReading() {
        let store = CalibrationStore()
        // Last week: $9 = 30% → $0.30. This week: $3 = 50% (mostly claude.ai chats) → $0.06.
        let records = [dollarTurn(now.adding(days: -8)), dollarTurn(now.adding(days: -7.5)), dollarTurn(now.adding(days: -7.2)), dollarTurn(now.adding(hours: -1))]
        store.observe(limits(now.adding(days: -7.1), weekly: 30, weeklyReset: now.adding(days: -7)), records: records, cost: usd)
        store.observe(limits(now, weekly: 50, weeklyReset: now.adding(days: 7)), records: records, cost: usd)

        XCTAssertEqual(store.best(now: now).weeklyDollarsPerPercent!, 0.30, accuracy: 1e-6)
        XCTAssertNil(store.best(now: now.adding(days: 60)).weeklyDollarsPerPercent) // both too old by then
    }

    func testSamplesSurviveAReload() {
        let dir = TempDir()
        let path = dir.path + "/calibration.json"
        CalibrationStore(path: path).observe(limits(now, weekly: 10, weeklyReset: now.adding(days: 6), fiveHour: 20, fiveReset: now.adding(hours: 4)),
                                             records: [dollarTurn(now.adding(hours: -1))], cost: usd)
        let best = CalibrationStore(path: path).best(now: now)
        XCTAssertEqual(best.weeklyDollarsPerPercent!, 0.30, accuracy: 1e-6)
        XCTAssertEqual(best.fiveHourDollarsPerPercent!, 0.15, accuracy: 1e-6)
    }

    func testRememberedCalibrationEstimatesWeeksRightAfterAReset() throws {
        // The week reset an hour ago and reads 1%: nothing to scale from without the remembered $0.30 per percent.
        let records = [dollarTurn(now.adding(days: -3)), dollarTurn(now.adding(days: -2)), dollarTurn(now.adding(minutes: -30))]
        let snapshot = Aggregator.build(records, now: now, cost: defaultCost, rateLimits: limits(now, weekly: 1, weeklyReset: now.adding(days: 7, hours: -1)))

        XCTAssertTrue(UsageProfile.build(snapshot, cost: defaultCost).completedWeeks.isEmpty)

        let p = UsageProfile.build(snapshot, cost: defaultCost, calibration: Calibration(weeklyDollarsPerPercent: 0.30, fiveHourDollarsPerPercent: nil))
        XCTAssertEqual(p.completedWeeks.count, 1)
        XCTAssertEqual(try XCTUnwrap(p.completedWeeks[0].estimatedPercent), 20, accuracy: 1e-6)
        XCTAssertEqual(p.currentWeek?.estimatedPercent, 1)
    }

    func testWindowEstimatesAreCappedAndTheOpenWindowShowsItsRealPercent() {
        let records = [
            dollarTurn(now.adding(hours: -20)), dollarTurn(now.adding(hours: -19)), // $6 at $0.05 per percent would be 120%
            dollarTurn(now.adding(hours: -1)),                                         // open window
        ]
        let snapshot = Aggregator.build(records, now: now, cost: defaultCost,
                                        rateLimits: limits(now, weekly: 10, weeklyReset: now.adding(days: 3), fiveHour: 4, fiveReset: now.adding(hours: 4)))
        let p = UsageProfile.build(snapshot, cost: defaultCost, calibration: Calibration(weeklyDollarsPerPercent: nil, fiveHourDollarsPerPercent: 0.05))
        XCTAssertEqual(p.fiveHourBlocks[0].estimatedPercent, 100)
        XCTAssertEqual(p.fiveHourBlocks[1].estimatedPercent, 4)
    }
}

final class CoachEngineTests: XCTestCase {
    // Local time so weekday/hour bucketing (which uses local time) is machine-independent. A Sunday.
    let now = local(2026, 9, 20, 12)

    func coachTurn(_ at: Date, session: String = "s1", context: Int = 1_000, output: Int = 1_000) -> UsageRecord {
        turn(at, session: session, input: 0, output: output, cacheRead: context)
    }

    func weekly(_ percent: Int, untilReset: TimeInterval) -> RateLimitInfo {
        limits(now, weekly: percent, weeklyReset: now.addingTimeInterval(untilReset))
    }

    func coach(_ records: [UsageRecord], _ limits: RateLimitInfo? = nil) -> CoachReport {
        CoachEngine.build(UsageProfile.build(Aggregator.build(records, now: now, cost: defaultCost, rateLimits: limits), cost: defaultCost), cost: defaultCost)
    }

    func testNoLimitDataMeansNoHeadroom() {
        XCTAssertNil(coach([coachTurn(now.adding(hours: -1))]).headroom)
    }

    func testLightWeekShowsRoomWithDailyAllowance() throws {
        // 20% used, 3.5 days left → ~23% a day available.
        let h = try XCTUnwrap(coach([coachTurn(now.adding(hours: -1))], weekly(20, untilReset: 3.5 * 86_400)).headroom)
        XCTAssertEqual(h.status, .room)
        XCTAssertEqual(h.headline, "80% of this week is still free")
        XCTAssertEqual(h.perDayToFill, 80 / 3.5, accuracy: 1e-6)
    }

    func testFastWeekIsFlaggedAsOverpacing() throws {
        let h = try XCTUnwrap(coach([coachTurn(now.adding(hours: -1))], weekly(80, untilReset: 3.5 * 86_400)).headroom)
        XCTAssertEqual(h.status, .overpacing)
        XCTAssertEqual(h.projectedPercent!, 160, accuracy: 1e-6)
    }

    func testLastDayWithCapacityLeftSaysToQueueWorkNow() throws {
        let h = try XCTUnwrap(coach([coachTurn(now.adding(hours: -1))], weekly(30, untilReset: 6 * 3600)).headroom)
        XCTAssertEqual(h.status, .room)
        XCTAssertTrue(h.guidance.contains("Queue backlog work now"))
        XCTAssertEqual(h.perDayToFill, 70, accuracy: 1e-6) // never more than what's left
    }

    func testQuietHoursFindTheLongestIdleStretchAcrossMidnight() throws {
        // Work only 09:00–17:59 every day for two weeks.
        var records: [UsageRecord] = []
        for d in 1...14 {
            for h in 9..<18 { records.append(coachTurn(local(2026, 9, 20 - d, h))) }
        }
        let q = try XCTUnwrap(coach(records).quiet)
        XCTAssertEqual(q.startHour, 18)
        XCTAssertEqual(q.hours, 15)
        XCTAssertTrue(q.headline.contains("3 free 5-hour windows"))
    }

    func testWeekdayRhythmFindsBusiestDay() throws {
        // Three weeks: one light turn every day, plus heavy work on Tuesdays.
        var records: [UsageRecord] = []
        for d in 1...21 {
            let day = Calendar.current.date(byAdding: .day, value: -d, to: local(2026, 9, 20, 10))!
            records.append(coachTurn(day))
            if Calendar.current.component(.weekday, from: day) == 3 { // Tuesday
                records.append(coachTurn(day.adding(hours: 1), output: 200_000))
            }
        }
        let w = try XCTUnwrap(coach(records).weekdays)
        XCTAssertEqual(w.heaviest, 1) // Monday-first index
        XCTAssertTrue(w.headline.hasPrefix("Tuesday is your busiest day"))
        XCTAssertEqual(w.days.map(\.share).reduce(0, +), 1.0, accuracy: 1e-6)
    }

    func testContextGuideCountsTurnsUntilTheFreshLine() throws {
        // Sessions whose context grows by 25K per turn cross 100K on turn 4.
        var records: [UsageRecord] = []
        for s in 0..<4 {
            for t in 1...8 {
                records.append(coachTurn(now.adding(days: Double(-s - 1), minutes: Double(t)), session: "s\(s)", context: 25_000 * t))
            }
        }
        let c = try XCTUnwrap(coach(records).context)
        XCTAssertEqual(c.medianTurnsToFresh, 4)
        XCTAssertEqual(c.sessionsPastFresh, 4)
        XCTAssertEqual(c.turnsPastFresh, 20)
        XCTAssertTrue(c.headline.contains("every 4 turns"))
        XCTAssertEqual(c.growth[0].median, 25_000)
        XCTAssertFalse(c.techniques.isEmpty)
    }
}
