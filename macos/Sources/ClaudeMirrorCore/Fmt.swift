import Foundation

/// Number formats used in the tip and guidance texts, matching the .NET format strings of the
/// Windows app ("0", "0.#", "P0", "N0"…) so both platforms word things identically.
public enum Fmt {
    /// "{x:0}": nearest whole number, halves away from zero.
    public static func n0(_ x: Double) -> String {
        guard x.isFinite else { return "0" }
        let r = x.rounded(.toNearestOrAwayFromZero)
        return r == 0 ? "0" : String(Int(r))
    }

    /// "{x:0.#}": at most one decimal, trailing zero dropped.
    public static func n1(_ x: Double) -> String {
        guard x.isFinite else { return "0" }
        let tenths = Int((abs(x) * 10).rounded(.toNearestOrAwayFromZero))
        if tenths == 0 { return "0" }
        let sign = x < 0 ? "-" : ""
        return tenths % 10 == 0 ? "\(sign)\(tenths / 10)" : "\(sign)\(tenths / 10).\(tenths % 10)"
    }

    /// "{x:P0}": a fraction as a whole percent, e.g. 0.256 → "26%".
    public static func percent(_ fraction: Double) -> String { n0(fraction * 100) + "%" }

    /// "{n:N0}": whole number with thousands separators.
    public static func grouped(_ n: Int) -> String {
        let digits = String(abs(n))
        var out = ""
        for (i, c) in digits.enumerated() {
            if i > 0 && (digits.count - i) % 3 == 0 { out += "," }
            out.append(c)
        }
        return n < 0 ? "-" + out : out
    }

    public static func grouped(_ x: Double) -> String { grouped(Int(x.rounded(.toNearestOrAwayFromZero))) }

    /// "{x:N2}" and friends: fixed decimals with thousands separators.
    public static func fixed(_ x: Double, _ decimals: Int) -> String {
        guard x.isFinite else { return "0" }
        let scale = pow(10.0, Double(decimals))
        let scaled = Int((abs(x) * scale).rounded(.toNearestOrAwayFromZero))
        let whole = scaled / Int(scale)
        let frac = scaled % Int(scale)
        var s = grouped(whole)
        if decimals > 0 {
            let f = String(frac)
            s += "." + String(repeating: "0", count: decimals - f.count) + f
        }
        return (x < 0 && scaled != 0 ? "-" : "") + s
    }

    /// "{h:00}".
    public static func pad2(_ n: Int) -> String { n < 10 && n >= 0 ? "0\(n)" : String(n) }

    /// "HH:00" for an hour that may be outside 0–23.
    public static func hour(_ h: Int) -> String { pad2(((h % 24) + 24) % 24) + ":00" }

    /// "3d 4h", "2h 5m" or "12m".
    public static func span(_ t: TimeInterval) -> String {
        let days = t / 86_400, hours = t / 3_600
        if days >= 1 { return "\(Int(days))d \(Int(t.truncatingRemainder(dividingBy: 86_400) / 3_600))h" }
        if hours >= 1 { return "\(Int(hours))h \(Int(t.truncatingRemainder(dividingBy: 3_600) / 60))m" }
        return "\(max(0, Int(t / 60)))m"
    }
}

/// Fixed English date patterns in the user's time zone (the texts are English throughout).
public enum DateText {
    private static let lock = NSLock()
    private static var cache: [String: DateFormatter] = [:]

    public static func format(_ date: Date, _ pattern: String, timeZone: TimeZone = .current) -> String {
        lock.lock()
        defer { lock.unlock() }
        let key = pattern + "|" + timeZone.identifier
        let formatter: DateFormatter
        if let f = cache[key] {
            formatter = f
        } else {
            formatter = DateFormatter()
            formatter.locale = Locale(identifier: "en_US_POSIX")
            formatter.calendar = Calendar(identifier: .gregorian)
            formatter.timeZone = timeZone
            formatter.dateFormat = pattern
            cache[key] = formatter
        }
        return formatter.string(from: date)
    }

    /// "Mon 14:05".
    public static func when(_ date: Date) -> String { format(date, "EEE HH:mm") }

    /// "2026-09-18 14:05 (Fri)".
    public static func long(_ date: Date) -> String { format(date, "yyyy-MM-dd HH:mm (EEE)") }
}

/// Local calendar helpers (weekday, hour, start of day) in a given time zone.
public struct LocalClock {
    public let calendar: Calendar

    public init(timeZone: TimeZone = .current) {
        var c = Calendar(identifier: .gregorian)
        c.timeZone = timeZone
        calendar = c
    }

    public static var current: LocalClock { LocalClock() }

    public func day(_ date: Date) -> Date { calendar.startOfDay(for: date) }

    public func hour(_ date: Date) -> Int { calendar.component(.hour, from: date) }

    /// Monday = 0 … Sunday = 6.
    public func weekdayIndex(_ date: Date) -> Int { (calendar.component(.weekday, from: date) + 5) % 7 }

    public func addDays(_ n: Int, to date: Date) -> Date { calendar.date(byAdding: .day, value: n, to: date) ?? date.addingTimeInterval(Double(n) * 86_400) }
}

/// Weekday names, Monday first.
public enum Weekdays {
    public static let short = ["Mon", "Tue", "Wed", "Thu", "Fri", "Sat", "Sun"]
    public static let full = ["Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday", "Sunday"]
}

/// ISO-8601 timestamps as Claude Code and the usage API write them: any number of fraction digits,
/// "Z" or a ±hh:mm offset. Without an offset the time is read in `assume`.
enum ISODate {
    static func parse(_ s: String, assume: TimeZone = TimeZone(identifier: "UTC")!) -> Date? {
        let b = Array(s.trimmingCharacters(in: .whitespaces).utf8)
        var i = 0
        func digits(_ n: Int) -> Int? {
            guard i + n <= b.count else { return nil }
            var v = 0
            for k in 0..<n {
                let c = b[i + k]
                guard c >= 48 && c <= 57 else { return nil }
                v = v * 10 + Int(c - 48)
            }
            i += n
            return v
        }
        func expect(_ c: UInt8) -> Bool {
            guard i < b.count, b[i] == c else { return false }
            i += 1
            return true
        }
        guard let year = digits(4), expect(45), let month = digits(2), expect(45), let day = digits(2) else { return nil }
        var hour = 0, minute = 0, second = 0
        var fraction = 0.0
        if i < b.count && (b[i] == 84 || b[i] == 116 || b[i] == 32) {
            i += 1
            guard let h = digits(2), expect(58), let m = digits(2) else { return nil }
            hour = h; minute = m
            if expect(58) {
                guard let sec = digits(2) else { return nil }
                second = sec
                if i < b.count && (b[i] == 46 || b[i] == 44) {
                    i += 1
                    var scale = 0.1
                    var any = false
                    while i < b.count, b[i] >= 48, b[i] <= 57 {
                        fraction += Double(b[i] - 48) * scale
                        scale /= 10
                        i += 1
                        any = true
                    }
                    if !any { return nil }
                }
            }
        }
        var offset: Int? = nil
        if i < b.count {
            if b[i] == 90 || b[i] == 122 {
                offset = 0
                i += 1
            } else if b[i] == 43 || b[i] == 45 {
                let sign = b[i] == 45 ? -1 : 1
                i += 1
                guard let oh = digits(2) else { return nil }
                _ = expect(58)
                let om = digits(2) ?? 0
                offset = sign * (oh * 3600 + om * 60)
            } else {
                return nil
            }
        }
        guard i == b.count, (1...12).contains(month), (1...31).contains(day), hour < 24, minute < 60, second < 61 else { return nil }

        var cal = Calendar(identifier: .gregorian)
        cal.timeZone = offset.flatMap { TimeZone(secondsFromGMT: $0) } ?? assume
        var comps = DateComponents()
        comps.year = year; comps.month = month; comps.day = day
        comps.hour = hour; comps.minute = minute; comps.second = second
        guard let date = cal.date(from: comps) else { return nil }
        return date.addingTimeInterval(fraction)
    }
}

extension Sequence {
    /// Groups in first-occurrence order (like LINQ GroupBy), with keys compared after `normalize`.
    func orderedGroups<Key: Hashable>(by key: (Element) -> Key) -> [(key: Key, items: [Element])] {
        var index: [Key: Int] = [:]
        var groups: [(key: Key, items: [Element])] = []
        for e in self {
            let k = key(e)
            if let i = index[k] {
                groups[i].items.append(e)
            } else {
                index[k] = groups.count
                groups.append((k, [e]))
            }
        }
        return groups
    }

    /// Stable sort (LINQ OrderBy semantics: equal elements keep their order).
    func stableSorted(by areInIncreasingOrder: (Element, Element) -> Bool) -> [Element] {
        enumerated().sorted { a, b in
            if areInIncreasingOrder(a.element, b.element) { return true }
            if areInIncreasingOrder(b.element, a.element) { return false }
            return a.offset < b.offset
        }.map(\.element)
    }

    func sum(_ value: (Element) -> Double) -> Double { reduce(0) { $0 + value($1) } }

    func sumInt(_ value: (Element) -> Int) -> Int { reduce(0) { $0 + value($1) } }
}

extension Array where Element == Double {
    var sum: Double { reduce(0, +) }
    var average: Double { isEmpty ? 0 : sum / Double(count) }
}

extension NSLock {
    func locked<T>(_ body: () throws -> T) rethrows -> T {
        lock()
        defer { unlock() }
        return try body()
    }
}

public enum Paths {
    /// The user's home folder: $HOME when set (the app is not sandboxed), else the account's home.
    public static var home: String {
        if let h = ProcessInfo.processInfo.environment["HOME"], !h.isEmpty { return h }
        return NSHomeDirectory()
    }
}
