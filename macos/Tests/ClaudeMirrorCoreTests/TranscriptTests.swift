import XCTest
@testable import ClaudeMirrorCore

final class TranscriptParserTests: XCTestCase {
    let assistantLine = #"{"type":"assistant","message":{"model":"claude-opus-5","usage":{"input_tokens":100,"cache_creation_input_tokens":200,"cache_read_input_tokens":300,"output_tokens":400}},"uuid":"u1","timestamp":"2026-09-01T09:05:00.000Z","sessionId":"s1","cwd":"/Users/me/demo-app"}"#

    func testParsesAssistantLineWithAllFields() throws {
        let r = try XCTUnwrap(TranscriptParser.parseLine(assistantLine, projectFolder: "-Users-me-demo-app"))
        XCTAssertEqual(r.timestamp, utc(2026, 9, 1, 9, 5))
        XCTAssertEqual(r.sessionId, "s1")
        XCTAssertEqual(r.uuid, "u1")
        XCTAssertEqual(r.sessionCwd, "/Users/me/demo-app")
        XCTAssertEqual(r.model, "claude-opus-5")
        XCTAssertEqual(r.inputTokens, 100)
        XCTAssertEqual(r.outputTokens, 400)
        XCTAssertEqual(r.cacheCreationTokens, 200)
        XCTAssertEqual(r.cacheReadTokens, 300)
        XCTAssertEqual(r.totalTokens, 1000)
    }

    func testSkipsNonUsageOrMalformedLines() {
        for line in [
            "",
            "not json at all",
            #"{"type":"user","message":{"role":"user"}}"#,
            #"{"type":"queue-operation","operation":"enqueue"}"#,
            #"{"type":"assistant"}"#,
            #"{"type":"assistant","message":{"model":"claude-opus-5"}}"#,
            #"{"type":"assistant","message":{"usage":{}},"timestamp":"not-a-date"}"#,
        ] {
            XCTAssertNil(TranscriptParser.parseLine(line, projectFolder: "x"), line)
        }
    }

    func testMissingOptionalFieldsDefaultInsteadOfFailing() throws {
        let line = #"{"type":"assistant","message":{"model":"claude-opus-5","usage":{"input_tokens":5}},"timestamp":"2026-09-01T10:00:00Z"}"#
        let r = try XCTUnwrap(TranscriptParser.parseLine(line, projectFolder: "x"))
        XCTAssertEqual(r.inputTokens, 5)
        XCTAssertEqual(r.outputTokens, 0)
        XCTAssertEqual(r.sessionId, "")
        XCTAssertNil(r.sessionCwd)
    }

    func testSidechainAssistantEntriesAreCounted() {
        let line = #"{"isSidechain":true,"type":"assistant","message":{"model":"claude-sonnet-5","usage":{"input_tokens":10,"output_tokens":20}},"uuid":"u2","timestamp":"2026-09-01T11:00:00Z","sessionId":"s1"}"#
        XCTAssertNotNil(TranscriptParser.parseLine(line, projectFolder: "x"))
    }

    func testReadsGitBranchAndCountsToolCalls() throws {
        let line = #"{"type":"assistant","gitBranch":"feature/x","message":{"model":"claude-opus-5","content":[{"type":"text","text":"hi"},{"type":"tool_use","id":"t1"},{"type":"tool_use","id":"t2"}],"usage":{"input_tokens":1,"output_tokens":1}},"uuid":"u1","timestamp":"2026-09-01T09:05:00.000Z","sessionId":"s1"}"#
        let r = try XCTUnwrap(TranscriptParser.parseLine(line, projectFolder: "x"))
        XCTAssertEqual(r.gitBranch, "feature/x")
        XCTAssertEqual(r.toolCalls, 2)
    }

    func testParsesSessionTitles() {
        XCTAssertEqual(TranscriptParser.parseTitle(#"{"type":"ai-title","aiTitle":" Fix login bug ","sessionId":"s1"}"#),
                       .init(sessionId: "s1", title: "Fix login bug", isCustom: false))
        XCTAssertEqual(TranscriptParser.parseTitle(#"{"type":"custom-title","customTitle":"My work","sessionId":"s1"}"#),
                       .init(sessionId: "s1", title: "My work", isCustom: true))
        XCTAssertNil(TranscriptParser.parseTitle(assistantLine))
        XCTAssertNil(TranscriptParser.parseTitle(#"{"type":"ai-title","sessionId":"s1"}"#))
    }

    func testParsesTimestampsWithMicrosecondsAndOffsets() {
        XCTAssertEqual(ISODate.parse("2026-09-06T07:29:59.5+00:00"), utc(2026, 9, 6, 7, 29, 59).addingTimeInterval(0.5))
        XCTAssertEqual(ISODate.parse("2026-09-06T09:29:59.722050+02:00")!.timeIntervalSince1970,
                       utc(2026, 9, 6, 7, 29, 59).timeIntervalSince1970 + 0.72205, accuracy: 0.0001)
        XCTAssertNil(ISODate.parse("2026-09-06 nonsense"))
    }
}

final class TranscriptLoaderTests: XCTestCase {
    func testLoadsFixturesAndSkipsNonUsageLines() {
        let loader = TranscriptLoader()
        let records = loader.loadAll(claudeDirectory: Fixtures.claudeRoot)
        // 6 assistant-with-usage lines across the three fixture files.
        XCTAssertEqual(records.count, 6)
        XCTAssertEqual(loader.duplicateRecords, 0)
        // 1 bridge-session + 2 queue-ops + 3 user lines + 1 malformed + 1 no-usage assistant.
        XCTAssertEqual(loader.skippedLines, 8)
    }

    func testDeduplicatesReplayedLines() {
        let temp = TempDir()
        let line = #"{"type":"assistant","message":{"model":"claude-opus-5","usage":{"input_tokens":7,"output_tokens":8}},"uuid":"dup-1","timestamp":"2026-09-01T09:00:00Z","sessionId":"s1"}"# + "\n"
        _ = temp.file("projects/-work-demo/a.jsonl", line + line)

        let loader = TranscriptLoader()
        XCTAssertEqual(loader.loadAll(claudeDirectory: temp.path).count, 1)
        XCTAssertEqual(loader.duplicateRecords, 1)
    }

    func testMergesLinesOfOneApiResponseAndReadsSubagents() throws {
        let temp = TempDir()
        // Claude Code writes one line per content block: new uuid, same message id + request id, usage repeated
        // (the final output count may only appear on the last line).
        func line(_ uuid: String, _ msgId: String, _ output: Int, _ block: String) -> String {
            #"{"type":"assistant","requestId":"req-\#(msgId)","message":{"id":"\#(msgId)","model":"claude-opus-5","content":[{"type":"\#(block)"}],"usage":{"input_tokens":5,"output_tokens":\#(output),"cache_read_input_tokens":100}},"uuid":"\#(uuid)","timestamp":"2026-09-01T09:00:00Z","sessionId":"s1"}"# + "\n"
        }
        _ = temp.file("projects/-work-demo/s1.jsonl", line("u1", "msg_1", 3, "thinking") + line("u2", "msg_1", 3, "tool_use") + line("u3", "msg_1", 40, "tool_use"))
        _ = temp.file("projects/-work-demo/s1/subagents/agent-a.jsonl", line("u4", "msg_2", 7, "text"))

        let loader = TranscriptLoader()
        let records = loader.loadAll(claudeDirectory: temp.path)
        XCTAssertEqual(records.count, 2)
        let main = try XCTUnwrap(records.first { $0.uuid == "u1" })
        XCTAssertEqual(main.totalTokens, 5 + 40 + 100)
        XCTAssertEqual(main.toolCalls, 2)
        XCTAssertEqual(loader.duplicateRecords, 2)
        XCTAssertTrue(records.contains { $0.uuid == "u4" })
    }

    func testCustomTitleBeatsGeneratedOne() {
        let temp = TempDir()
        _ = temp.file("projects/-work-demo/s1.jsonl", [
            #"{"type":"custom-title","customTitle":"Mine","sessionId":"S1"}"#,
            #"{"type":"ai-title","aiTitle":"Generated","sessionId":"s1"}"#,
        ].joined(separator: "\n"))
        let loader = TranscriptLoader()
        _ = loader.loadAll(claudeDirectory: temp.path)
        XCTAssertEqual(loader.title(forSession: "s1"), "Mine")
    }

    func testMissingProjectsDirectoryYieldsEmpty() {
        let dir = TempDir()
        XCTAssertTrue(TranscriptLoader().loadAll(claudeDirectory: dir.path).isEmpty)
    }

    func testDecodesProjectFolderNames() {
        XCTAssertEqual(TranscriptLoader.decodeProjectFolder("-Users-me-demo"), "/Users/me/demo")
        XCTAssertEqual(TranscriptLoader.decodeProjectFolder("d--Repositories-demo-app"), "D:\\Repositories\\demo\\app")
        XCTAssertEqual(TranscriptLoader.decodeProjectFolder("E--work-other"), "E:\\work\\other")
    }

    func testFriendlyNameUsesLastSegment() {
        XCTAssertEqual(TranscriptLoader.friendlyName(#"D:\Repositories\my-app"#), "my-app")
        XCTAssertEqual(TranscriptLoader.friendlyName(#"e:\work\other\"#), "other")
        XCTAssertEqual(TranscriptLoader.friendlyName("/Users/me/my-app/"), "my-app")
        XCTAssertEqual(TranscriptLoader.friendlyName("solo"), "solo")
    }
}

final class AggregatorTests: XCTestCase {
    let now = utc(2026, 9, 3, 12)

    func snapshot() -> UsageSnapshot {
        Aggregator.build(TranscriptLoader().loadAll(claudeDirectory: Fixtures.claudeRoot), now: now, cost: defaultCost,
                         timeZone: TimeZone(identifier: "UTC")!)
    }

    func testGrandTotalsMatchFixtures() {
        let s = snapshot()
        XCTAssertEqual(s.grandTotal.input, 26_210)
        XCTAssertEqual(s.grandTotal.output, 10_040)
        XCTAssertEqual(s.grandTotal.cacheCreation, 8_220)
        XCTAssertEqual(s.grandTotal.cacheRead, 55_330)
        XCTAssertEqual(s.grandTotal.total, 99_800)
    }

    func testCostIsEstimatedAndUnknownModelIsFlagged() {
        let s = snapshot()
        // 0.0358125 + 0.0714 + 0.000714 + 0.45 + 0.02916 (claude-future-9 excluded).
        XCTAssertEqual(s.totalEstimatedCostUsd, 0.5870865, accuracy: 1e-9)
        XCTAssertTrue(s.hasUnknownCost)
    }

    func testGroupsByLocalDay() throws {
        let s = snapshot()
        XCTAssertEqual(s.daily.count, 3)
        XCTAssertEqual(try XCTUnwrap(s.daily.first { $0.date == utc(2026, 9, 1) }).totals.total, 1000 + 10_000 + 100)
        XCTAssertEqual(try XCTUnwrap(s.daily.first { $0.date == utc(2026, 9, 2) }).totals.total, 200 + 62_500)
        XCTAssertEqual(try XCTUnwrap(s.daily.first { $0.date == utc(2026, 9, 3) }).totals.total, 26_000)
    }

    func testGroupsProjectsByCwdNotFolderName() throws {
        let s = snapshot()
        XCTAssertEqual(s.projects.count, 2)
        let demo = try XCTUnwrap(s.projects.first { $0.displayName == "demo-app" })
        XCTAssertEqual(demo.fullPath.lowercased(), #"d:\repositories\demo-app"#)
        XCTAssertEqual(demo.sessions, 2)
        XCTAssertEqual(demo.totals.total, 1000 + 10_000 + 100 + 200 + 62_500)
        XCTAssertEqual(try XCTUnwrap(s.projects.first { $0.displayName == "other" }).totals.total, 26_000)
    }

    func testGroupsByModelWithUnknownKeptSeparate() {
        let s = snapshot()
        XCTAssertEqual(s.models.count, 4)
        XCTAssertEqual(s.models[0].model, "claude-opus-5") // largest total
        XCTAssertTrue(s.models.contains { $0.model == "claude-future-9" && $0.hasUnknownCost })
    }

    func testSessionsCoverAllFixtureFiles() {
        let s = snapshot()
        XCTAssertEqual(s.sessions.count, 3)
        XCTAssertTrue(s.sessions.allSatisfy { $0.messages != 0 })
        XCTAssertEqual(s.sessions[0].sessionId, "a1000000-0000-4000-8000-000000000003")
        XCTAssertEqual(s.sessions[0].projectDisplayName, "other")
    }

    func testRollingWindowsUseNowAsReference() {
        let s = snapshot()
        // Now = Sep 3 12:00Z. 5h window starts Sep 3 07:00Z -> only the 08:15 haiku record.
        XCTAssertEqual(s.fiveHourWindow.totals.total, 26_000)
        // 7-day window includes everything.
        XCTAssertEqual(s.sevenDayWindow.totals.total, 99_800)
        XCTAssertEqual(s.sevenDayWindow.windowStart, now.adding(days: -7))
    }
}
