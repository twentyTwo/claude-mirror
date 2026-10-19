import Foundation

/// One rate-limit window as reported by Claude Code's usage cache (percent + reset time).
public struct RateLimitWindow: Hashable, Sendable {
    public var utilizationPercent: Int?
    public var resetsAt: Date?
    public var limitDollars: Double?
    public var usedDollars: Double?
    public var remainingDollars: Double?
    public var lockedReason: String?

    public init(utilizationPercent: Int?, resetsAt: Date?, limitDollars: Double? = nil, usedDollars: Double? = nil,
                remainingDollars: Double? = nil, lockedReason: String? = nil) {
        self.utilizationPercent = utilizationPercent
        self.resetsAt = resetsAt
        self.limitDollars = limitDollars
        self.usedDollars = usedDollars
        self.remainingDollars = remainingDollars
        self.lockedReason = lockedReason
    }
}

/// Single entry of the "limits" array: kind (session / weekly_all / …), percent, severity.
public struct RateLimitEntry: Hashable, Sendable {
    public var kind: String
    public var group: String
    public var percent: Int
    public var severity: String
    public var resetsAt: Date?
    public var isActive: Bool

    public init(kind: String, group: String, percent: Int, severity: String, resetsAt: Date?, isActive: Bool) {
        self.kind = kind
        self.group = group
        self.percent = percent
        self.severity = severity
        self.resetsAt = resetsAt
        self.isActive = isActive
    }
}

/// Real rate-limit state: Claude Code's `cachedUsageUtilization` in ~/.claude.json, or the same
/// payload fetched live. The fetch timestamp tells how current it is.
public struct RateLimitInfo: Hashable, Sendable {
    public var fetchedAt: Date
    public var fiveHour: RateLimitWindow?
    public var sevenDay: RateLimitWindow?
    public var limits: [RateLimitEntry]

    public init(fetchedAt: Date, fiveHour: RateLimitWindow?, sevenDay: RateLimitWindow?, limits: [RateLimitEntry]) {
        self.fetchedAt = fetchedAt
        self.fiveHour = fiveHour
        self.sevenDay = sevenDay
        self.limits = limits
    }

    /// The limit currently driving Claude Code's own warnings: the active entry, else the higher percent.
    public var drivingLimit: RateLimitEntry? {
        limits.first(where: \.isActive) ?? limits.stableSorted { $0.percent > $1.percent }.first
    }

    public var drivingPercent: Int {
        drivingLimit?.percent ?? max(fiveHour?.utilizationPercent ?? 0, sevenDay?.utilizationPercent ?? 0)
    }

    private var sessionEntry: RateLimitEntry? { limits.first { $0.kind == "session" || $0.kind == "five_hour" } }
    private var weeklyEntry: RateLimitEntry? { limits.first { $0.group == "weekly" || $0.kind == "weekly_all" } }

    /// 5-hour percent: flat window when present, else the session entry of limits[].
    public var effectiveFiveHourPercent: Int? { fiveHour?.utilizationPercent ?? sessionEntry?.percent }
    /// Weekly percent: flat window when present, else the weekly entry of limits[].
    public var effectiveSevenDayPercent: Int? { sevenDay?.utilizationPercent ?? weeklyEntry?.percent }
    public var effectiveFiveHourResetsAt: Date? { fiveHour?.resetsAt ?? sessionEntry?.resetsAt }
    public var effectiveSevenDayResetsAt: Date? { sevenDay?.resetsAt ?? weeklyEntry?.resetsAt }
}

public enum RateLimitReader {
    /// Reads cachedUsageUtilization from ~/.claude.json. Nil when absent or unreadable.
    public static func read(homeDirectory: String) -> RateLimitInfo? {
        let path = (homeDirectory as NSString).appendingPathComponent(".claude.json")
        guard let data = FileManager.default.contents(atPath: path),
              let root = JSON.object(JSON.parse(data)),
              let cached = JSON.object(root["cachedUsageUtilization"]),
              let ms = JSON.int(cached["fetchedAtMs"]),
              let util = cached["utilization"] else { return nil }
        return parseUtilization(util, fetchedAt: Date(timeIntervalSince1970: Double(ms) / 1000))
    }

    /// Parses a utilization object — the payload of api.anthropic.com/api/oauth/usage, and the
    /// same shape nested under cachedUsageUtilization.utilization.
    public static func parseUtilization(_ value: Any?, fetchedAt: Date) -> RateLimitInfo? {
        guard let util = JSON.object(value) else { return nil }
        return RateLimitInfo(fetchedAt: fetchedAt, fiveHour: window(util, "five_hour"), sevenDay: window(util, "seven_day"),
                             limits: limits(util))
    }

    public static func parseUtilization(json: String, fetchedAt: Date) -> RateLimitInfo? {
        parseUtilization(JSON.parse(json), fetchedAt: fetchedAt)
    }

    private static func window(_ util: [String: Any], _ name: String) -> RateLimitWindow? {
        guard let w = JSON.object(util[name]) else { return nil }
        return RateLimitWindow(
            utilizationPercent: JSON.roundedInt(w["utilization"]),
            resetsAt: date(w["resets_at"]),
            limitDollars: JSON.double(w["limit_dollars"]),
            usedDollars: JSON.double(w["used_dollars"]),
            remainingDollars: JSON.double(w["remaining_dollars"]),
            lockedReason: JSON.string(w["locked_reason"]))
    }

    private static func limits(_ util: [String: Any]) -> [RateLimitEntry] {
        (JSON.array(util["limits"]) ?? []).compactMap(JSON.object).map { e in
            RateLimitEntry(
                kind: JSON.string(e["kind"]) ?? "",
                group: JSON.string(e["group"]) ?? "",
                percent: JSON.roundedInt(e["percent"]) ?? 0,
                severity: JSON.string(e["severity"]) ?? "normal",
                resetsAt: date(e["resets_at"]),
                isActive: JSON.isTrue(e["is_active"]))
        }
    }

    private static func date(_ value: Any?) -> Date? {
        JSON.string(value).flatMap { ISODate.parse($0, assume: .current) }
    }

    /// Reads the rate-limit tier names from ~/.claude.json; they live under "oauthAccount" (root as a fallback).
    public static func readTiers(homeDirectory: String) -> (user: String?, org: String?) {
        let path = (homeDirectory as NSString).appendingPathComponent(".claude.json")
        guard let data = FileManager.default.contents(atPath: path), let root = JSON.object(JSON.parse(data)) else { return (nil, nil) }
        let containers = [JSON.object(root["oauthAccount"]), root].compactMap { $0 }
        func read(_ name: String) -> String? { containers.lazy.compactMap { JSON.string($0[name]) }.first }
        return (read("userRateLimitTier"), read("organizationRateLimitTier"))
    }
}
