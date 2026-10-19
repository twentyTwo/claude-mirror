import Foundation

/// One real limit reading paired with the API-price cost spent in that window up to the reading.
public struct CalibrationSample: Codable, Hashable, Sendable {
    public var kind: String
    public var windowStart: Date
    public var percent: Int
    public var costUsd: Double
    public var observedAt: Date

    public var dollarsPerPercent: Double { costUsd / Double(percent) }

    enum CodingKeys: String, CodingKey {
        case kind = "Kind", windowStart = "WindowStart", percent = "Percent", costUsd = "CostUsd", observedAt = "ObservedAt"
    }
}

/// API-price dollars per percent of each limit; nil where no usable reading exists yet.
public struct Calibration: Hashable, Sendable {
    public var weeklyDollarsPerPercent: Double?
    public var fiveHourDollarsPerPercent: Double?

    public init(weeklyDollarsPerPercent: Double?, fiveHourDollarsPerPercent: Double?) {
        self.weeklyDollarsPerPercent = weeklyDollarsPerPercent
        self.fiveHourDollarsPerPercent = fiveHourDollarsPerPercent
    }
}

/// Remembers real limit readings so estimates don't swing with whatever the current window happens
/// to show (a window at 3% scales everything ±17%; right after a reset there is nothing to scale from).
/// Each window keeps its highest-percent reading. The calibration is the highest dollars-per-percent
/// among recent readings: claude.ai chats and Cowork count toward the same limits but aren't in the
/// transcripts, so they can only push a reading's dollars-per-percent down — the highest one is the
/// least contaminated.
public final class CalibrationStore: @unchecked Sendable {
    public static let weekly = "weekly"
    public static let fiveHour = "five_hour"
    /// Readings below this are too coarse (integer percents) to keep.
    public static let minPercent = 5
    private static let maxAge: TimeInterval = 30 * 86_400
    private static let sameWindow: TimeInterval = 2 * 60

    private let path: String?
    private let lock = NSLock()
    private var samples: [CalibrationSample]

    public var allSamples: [CalibrationSample] { lock.locked { samples } }

    /// - Parameter path: file to persist to; nil keeps the samples in memory only.
    public init(path: String? = nil) {
        self.path = path
        samples = Self.load(path)
    }

    public static var defaultPath: String { (AppSettings.defaultDirectory as NSString).appendingPathComponent("calibration.json") }

    /// Records the readings in `limits` against the cost spent up to when they were fetched.
    public func observe(_ limits: RateLimitInfo?, records: [UsageRecord], cost: (UsageRecord) -> Double) {
        guard let limits else { return }
        lock.locked {
            var changed = observe(Self.weekly, limits.effectiveSevenDayPercent, limits.effectiveSevenDayResetsAt, UsageProfile.week,
                                  limits.fetchedAt, records, cost)
            changed = observe(Self.fiveHour, limits.effectiveFiveHourPercent, limits.effectiveFiveHourResetsAt, UsageProfile.fiveHours,
                              limits.fetchedAt, records, cost) || changed
            let before = samples.count
            samples.removeAll { limits.fetchedAt.timeIntervalSince($0.observedAt) > Self.maxAge + 5 * 86_400 }
            if changed || samples.count != before { save() }
        }
    }

    private func observe(_ kind: String, _ percent: Int?, _ reset: Date?, _ length: TimeInterval, _ at: Date,
                         _ records: [UsageRecord], _ cost: (UsageRecord) -> Double) -> Bool {
        guard let pct = percent, pct >= Self.minPercent, let reset, at < reset else { return false }
        let start = reset.addingTimeInterval(-length)
        let spent = records.filter { $0.timestamp >= start && $0.timestamp <= at }.sum(cost)
        guard spent > 0 else { return false }

        if let i = samples.firstIndex(where: { $0.kind == kind && abs($0.windowStart.timeIntervalSince(start)) < Self.sameWindow }) {
            // Within a window keep the highest percent; at the same percent the lowest cost (closest to the tick).
            let old = samples[i]
            if pct < old.percent || (pct == old.percent && spent >= old.costUsd) { return false }
            samples.remove(at: i)
        }
        samples.append(CalibrationSample(kind: kind, windowStart: start, percent: pct, costUsd: spent, observedAt: at))
        return true
    }

    public func best(now: Date) -> Calibration {
        lock.locked { Calibration(weeklyDollarsPerPercent: best(Self.weekly, now), fiveHourDollarsPerPercent: best(Self.fiveHour, now)) }
    }

    private func best(_ kind: String, _ now: Date) -> Double? {
        samples.filter { $0.kind == kind && now.timeIntervalSince($0.observedAt) <= Self.maxAge }.map(\.dollarsPerPercent).max()
    }

    private static func load(_ path: String?) -> [CalibrationSample] {
        guard let path, let data = FileManager.default.contents(atPath: path) else { return [] }
        let decoder = JSONDecoder()
        decoder.dateDecodingStrategy = .secondsSince1970
        let loaded = (try? decoder.decode([CalibrationSample].self, from: data)) ?? []
        return loaded.filter { $0.percent >= minPercent && $0.costUsd > 0 }
    }

    private func save() {
        guard let path else { return }
        let encoder = JSONEncoder()
        encoder.dateEncodingStrategy = .secondsSince1970
        encoder.outputFormatting = [.prettyPrinted]
        guard let data = try? encoder.encode(samples) else { return }
        try? FileManager.default.createDirectory(atPath: (path as NSString).deletingLastPathComponent, withIntermediateDirectories: true)
        try? data.write(to: URL(fileURLWithPath: path), options: .atomic)
    }
}
