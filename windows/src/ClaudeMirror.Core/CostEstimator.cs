using System.Reflection;
using System.Text.Json;

namespace ClaudeMirror.Core;

public sealed record ModelPricing(string Prefix, double Input, double Output, double CacheRead, double CacheWrite);

/// <summary>
/// Estimates cost from a bundled pricing table (USD per 1M tokens). Costs are
/// estimates, not billing data; models missing from the table return null.
/// </summary>
public sealed class CostEstimator
{
    private readonly List<ModelPricing> _models;

    private CostEstimator(List<ModelPricing> models) => _models = models;

    public static CostEstimator LoadDefault()
    {
        var assembly = Assembly.GetExecutingAssembly();
        using var stream = assembly.GetManifestResourceStream("ClaudeMirror.Core.pricing.json")
            ?? throw new InvalidOperationException("Embedded pricing.json not found.");
        return FromStream(stream);
    }

    /// <summary>Loads a user-supplied pricing table; falls back to the bundled one when unavailable.</summary>
    public static CostEstimator LoadWithOverride(string? overridePath)
    {
        if (!string.IsNullOrWhiteSpace(overridePath) && File.Exists(overridePath))
        {
            using var stream = File.OpenRead(overridePath);
            return FromStream(stream);
        }
        return LoadDefault();
    }

    private static CostEstimator FromStream(Stream stream)
    {
        using var doc = JsonDocument.Parse(stream);
        var list = new List<ModelPricing>();
        foreach (var m in doc.RootElement.GetProperty("models").EnumerateArray())
        {
            list.Add(new ModelPricing(
                Prefix: m.GetProperty("prefix").GetString() ?? "",
                Input: m.GetProperty("input").GetDouble(),
                Output: m.GetProperty("output").GetDouble(),
                CacheRead: m.GetProperty("cacheRead").GetDouble(),
                CacheWrite: m.GetProperty("cacheWrite").GetDouble()));
        }
        // Longest prefix wins.
        list.Sort((a, b) => b.Prefix.Length.CompareTo(a.Prefix.Length));
        return new CostEstimator(list);
    }

    public bool KnowsModel(string model) => Find(model) is not null;

    /// <summary>Estimated cost in USD, or null when the model has no pricing entry.</summary>
    public double? EstimateCost(UsageRecord r)
    {
        var p = Find(r.Model);
        if (p is null) return null;
        return r.InputTokens / 1_000_000.0 * p.Input
             + r.OutputTokens / 1_000_000.0 * p.Output
             + r.CacheReadTokens / 1_000_000.0 * p.CacheRead
             + r.CacheCreationTokens / 1_000_000.0 * p.CacheWrite;
    }

    private ModelPricing? Find(string model) => _models.FirstOrDefault(m => model.StartsWith(m.Prefix, StringComparison.OrdinalIgnoreCase));
}
