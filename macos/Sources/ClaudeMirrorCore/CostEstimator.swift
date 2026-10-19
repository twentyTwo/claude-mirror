import Foundation

public struct ModelPricing: Hashable, Sendable {
    public var prefix: String
    public var input: Double
    public var output: Double
    public var cacheRead: Double
    public var cacheWrite: Double
}

/// Estimates cost from a bundled pricing table (USD per 1M tokens). Costs are estimates,
/// not billing data; models missing from the table return nil.
public final class CostEstimator: @unchecked Sendable {
    /// Estimated list prices, USD per 1M tokens; 'prefix' is matched against the start of
    /// message.model (longest match wins). Same table as windows/src/ClaudeMirror.Core/pricing.json.
    /// Point `PricingOverridePath` in settings.json at an edited copy to override it.
    public static let bundledPricingJSON = """
        {
          "models": [
            { "prefix": "claude-opus", "input": 15.0, "output": 75.0, "cacheRead": 1.875, "cacheWrite": 18.75 },
            { "prefix": "claude-sonnet", "input": 3.0, "output": 15.0, "cacheRead": 0.3, "cacheWrite": 3.75 },
            { "prefix": "claude-haiku", "input": 0.8, "output": 4.0, "cacheRead": 0.08, "cacheWrite": 1.0 }
          ]
        }
        """

    private let models: [ModelPricing]

    private init(models: [ModelPricing]) {
        // Longest prefix wins.
        self.models = models.stableSorted { $0.prefix.count > $1.prefix.count }
    }

    public static func loadDefault() -> CostEstimator {
        (try? from(data: Data(bundledPricingJSON.utf8))) ?? CostEstimator(models: [])
    }

    /// Loads a user-supplied pricing table; falls back to the bundled one when unavailable.
    public static func load(overridePath: String?) -> CostEstimator {
        if let path = overridePath?.trimmingCharacters(in: .whitespaces), !path.isEmpty,
           let data = FileManager.default.contents(atPath: (path as NSString).expandingTildeInPath),
           let estimator = try? from(data: data) {
            return estimator
        }
        return loadDefault()
    }

    struct InvalidPricing: Error {}

    static func from(data: Data) throws -> CostEstimator {
        guard let root = JSON.object(JSON.parse(data)), let list = JSON.array(root["models"]) else { throw InvalidPricing() }
        var models: [ModelPricing] = []
        for item in list {
            guard let m = JSON.object(item),
                  let input = JSON.double(m["input"]), let output = JSON.double(m["output"]),
                  let cacheRead = JSON.double(m["cacheRead"]), let cacheWrite = JSON.double(m["cacheWrite"]) else { throw InvalidPricing() }
            models.append(ModelPricing(prefix: JSON.string(m["prefix"]) ?? "", input: input, output: output,
                                       cacheRead: cacheRead, cacheWrite: cacheWrite))
        }
        return CostEstimator(models: models)
    }

    public func knowsModel(_ model: String) -> Bool { find(model) != nil }

    /// Estimated cost in USD, or nil when the model has no pricing entry.
    public func estimateCost(_ r: UsageRecord) -> Double? {
        guard let p = find(r.model) else { return nil }
        return Double(r.inputTokens) / 1_000_000 * p.input
            + Double(r.outputTokens) / 1_000_000 * p.output
            + Double(r.cacheReadTokens) / 1_000_000 * p.cacheRead
            + Double(r.cacheCreationTokens) / 1_000_000 * p.cacheWrite
    }

    /// Cost with unpriced models counted as zero.
    public func cost(_ r: UsageRecord) -> Double { estimateCost(r) ?? 0 }

    private func find(_ model: String) -> ModelPricing? {
        let lower = model.lowercased()
        return models.first { lower.hasPrefix($0.prefix.lowercased()) }
    }
}
