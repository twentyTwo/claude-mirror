import Foundation
@testable import ClaudeMirrorCore

enum Fixtures {
    /// Walks up from this source file to the repo root containing spec/fixtures.
    static var claudeRoot: String {
        var dir = URL(fileURLWithPath: #filePath).deletingLastPathComponent()
        while dir.path != "/" {
            let candidate = dir.appendingPathComponent("spec/fixtures")
            if FileManager.default.fileExists(atPath: candidate.path) { return candidate.path }
            dir = dir.deletingLastPathComponent()
        }
        fatalError("spec/fixtures not found above \(#filePath)")
    }
}

final class TempDir {
    let path: String

    init() {
        path = (NSTemporaryDirectory() as NSString).appendingPathComponent("claudemirror-tests-" + UUID().uuidString)
        try? FileManager.default.createDirectory(atPath: path, withIntermediateDirectories: true)
    }

    deinit { try? FileManager.default.removeItem(atPath: path) }

    func file(_ relative: String, _ contents: String) -> String {
        let full = (path as NSString).appendingPathComponent(relative)
        try? FileManager.default.createDirectory(atPath: (full as NSString).deletingLastPathComponent, withIntermediateDirectories: true)
        _ = FileManager.default.createFile(atPath: full, contents: Data(contents.utf8))
        return full
    }
}

func utc(_ y: Int, _ mo: Int, _ d: Int, _ h: Int = 0, _ mi: Int = 0, _ s: Int = 0) -> Date {
    var c = Calendar(identifier: .gregorian)
    c.timeZone = TimeZone(identifier: "UTC")!
    return c.date(from: DateComponents(year: y, month: mo, day: d, hour: h, minute: mi, second: s))!
}

func local(_ y: Int, _ mo: Int, _ d: Int, _ h: Int = 0) -> Date {
    Calendar.current.date(from: DateComponents(year: y, month: mo, day: d, hour: h))!
}

extension Date {
    func adding(days: Double = 0, hours: Double = 0, minutes: Double = 0) -> Date {
        addingTimeInterval(days * 86_400 + hours * 3600 + minutes * 60)
    }
}

let defaultCost = CostEstimator.loadDefault()

func turn(_ at: Date, model: String = "claude-sonnet-5", session: String = "s1",
          input: Int = 1_000, output: Int = 1_000, cacheWrite: Int = 0, cacheRead: Int = 0) -> UsageRecord {
    UsageRecord(timestamp: at, sessionId: session, uuid: UUID().uuidString, sessionCwd: "/work/app", projectFolder: "-work-app",
                model: model, inputTokens: input, outputTokens: output, cacheCreationTokens: cacheWrite, cacheReadTokens: cacheRead)
}

/// 1M input tokens on Sonnet = $3.
func dollarTurn(_ at: Date, session: String = "s1") -> UsageRecord {
    turn(at, session: session, input: 1_000_000, output: 0)
}

func limits(_ fetchedAt: Date, weekly: Int, weeklyReset: Date, fiveHour: Int? = nil, fiveReset: Date? = nil) -> RateLimitInfo {
    RateLimitInfo(fetchedAt: fetchedAt,
                  fiveHour: fiveHour.map { RateLimitWindow(utilizationPercent: $0, resetsAt: fiveReset) },
                  sevenDay: RateLimitWindow(utilizationPercent: weekly, resetsAt: weeklyReset),
                  limits: [])
}
