import Foundation

/// Tolerant accessors over `JSONSerialization` output. Mirrors the value-kind checks the Windows
/// parser makes on `JsonElement`: a field of the wrong kind reads as missing instead of failing.
enum JSON {
    static func parse(_ data: Data) -> Any? {
        try? JSONSerialization.jsonObject(with: data, options: [.fragmentsAllowed])
    }

    static func parse(_ text: String) -> Any? {
        parse(Data(text.utf8))
    }

    static func object(_ value: Any?) -> [String: Any]? { value as? [String: Any] }

    static func array(_ value: Any?) -> [Any]? { value as? [Any] }

    static func string(_ value: Any?) -> String? { value as? String }

    /// JSON true/false; NSNumber booleans are told apart from numbers by their "c" type code.
    static func isBool(_ value: Any?) -> Bool {
        guard let n = value as? NSNumber else { return false }
        return String(cString: n.objCType) == "c"
    }

    static func isTrue(_ value: Any?) -> Bool {
        isBool(value) && (value as? NSNumber)?.boolValue == true
    }

    private static func number(_ value: Any?) -> NSNumber? {
        guard let n = value as? NSNumber, !isBool(n) else { return nil }
        return n
    }

    static func double(_ value: Any?) -> Double? {
        guard let d = number(value)?.doubleValue, d.isFinite else { return nil }
        return d
    }

    /// Whole numbers only, like `JsonElement.TryGetInt64`.
    static func int(_ value: Any?) -> Int? {
        guard let n = number(value) else { return nil }
        let type = String(cString: n.objCType)
        if type == "d" || type == "f" {
            let d = n.doubleValue
            guard d.isFinite, d == d.rounded(), abs(d) < 9.2e18 else { return nil }
            return Int(d)
        }
        return n.intValue
    }

    /// Accepts integers and floats (rounded), as the live usage API writes 12.0 where the cache has 12.
    static func roundedInt(_ value: Any?) -> Int? {
        guard let d = double(value), abs(d) < 9.2e18 else { return nil }
        return Int(d.rounded())
    }
}

/// A JSON value with ordered object keys, so summaries serialize in a stable, readable order.
indirect enum OrderedJSON {
    case null
    case bool(Bool)
    case int(Int)
    case double(Double)
    case string(String)
    case array([OrderedJSON])
    case object([(String, OrderedJSON)])

    static func optional(_ value: Int?) -> OrderedJSON { value.map(OrderedJSON.int) ?? .null }
    static func optional(_ value: Double?) -> OrderedJSON { value.map(OrderedJSON.double) ?? .null }
    static func optional(_ value: String?) -> OrderedJSON { value.map(OrderedJSON.string) ?? .null }

    func serialized() -> String {
        var out = ""
        write(to: &out)
        return out
    }

    private func write(to out: inout String) {
        switch self {
        case .null: out += "null"
        case .bool(let b): out += b ? "true" : "false"
        case .int(let i): out += String(i)
        case .double(let d):
            if !d.isFinite { out += "null" }
            else if d == d.rounded(), abs(d) < 1e15 { out += String(Int(d)) }
            else { out += String(d) }
        case .string(let s): OrderedJSON.writeString(s, to: &out)
        case .array(let items):
            out += "["
            for (i, item) in items.enumerated() {
                if i > 0 { out += "," }
                item.write(to: &out)
            }
            out += "]"
        case .object(let fields):
            out += "{"
            for (i, (key, value)) in fields.enumerated() {
                if i > 0 { out += "," }
                OrderedJSON.writeString(key, to: &out)
                out += ":"
                value.write(to: &out)
            }
            out += "}"
        }
    }

    private static func writeString(_ s: String, to out: inout String) {
        out += "\""
        for scalar in s.unicodeScalars {
            switch scalar {
            case "\"": out += "\\\""
            case "\\": out += "\\\\"
            case "\n": out += "\\n"
            case "\r": out += "\\r"
            case "\t": out += "\\t"
            default:
                if scalar.value < 0x20 {
                    out += String(format: "\\u%04x", scalar.value)
                } else {
                    out.unicodeScalars.append(scalar)
                }
            }
        }
        out += "\""
    }
}
