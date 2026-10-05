using System.Globalization;
using System.Text.Json.Serialization;

namespace ClaudeLens.Core;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum InsightImpact { Info = 0, Low = 1, Medium = 2, High = 3 }

/// <summary>One actionable finding. Category groups the UI: "Utilization", "Cost" or "Habits".</summary>
public sealed record Insight(string Category, string Title, string Detail, InsightImpact Impact, double? SavingsUsd = null);

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum SubscriptionPlan { Unknown = 0, Pro = 1, Max5x = 2, Max20x = 3 }

public static class Plans
{
    public static double? MonthlyUsd(SubscriptionPlan plan) => plan switch
    {
        SubscriptionPlan.Pro => 20,
        SubscriptionPlan.Max5x => 100,
        SubscriptionPlan.Max20x => 200,
        _ => null,
    };

    public static string Label(SubscriptionPlan plan) => plan switch
    {
        SubscriptionPlan.Pro => "Pro",
        SubscriptionPlan.Max5x => "Max 5x",
        SubscriptionPlan.Max20x => "Max 20x",
        _ => "unknown",
    };
}

/// <summary>
/// Rule-based tips computed locally from the usage snapshot: limit pacing,
/// plan value, model mix, prompt-cache rebuilds and context size. Costs are
/// API list-price estimates — on a subscription they stand in for how fast
/// the limits are consumed.
/// </summary>
public static class InsightsEngine
{
    public const int LookbackDays = 30;
    public const long LargeContextTokens = 150_000;
    /// <summary>Claude Code writes 1-hour prompt-cache entries; a longer pause means the next turn rebuilds the cache.</summary>
    public static readonly TimeSpan CacheTtl = TimeSpan.FromHours(1);
    private const long ColdRebuildMinTokens = 20_000;

    public static IReadOnlyList<Insight> Analyze(UsageSnapshot s, CostEstimator cost, SubscriptionPlan plan)
    {
        var now = s.AsOf;
        var recent = s.Records.Where(r => r.Timestamp >= now.AddDays(-LookbackDays)).OrderBy(r => r.Timestamp).ToList();
        var list = new List<Insight>();

        WeeklyPace(s, list);
        FiveHourWindow(s, list);

        if (recent.Count == 0)
        {
            list.Add(new Insight("Utilization", "No Claude Code activity in the last 30 days",
                "Nothing to analyze yet. Tips appear here once there are transcripts in ~/.claude/projects.", InsightImpact.Info));
            return list;
        }

        var totalCost = recent.Sum(r => cost.EstimateCost(r) ?? 0);
        PlanValue(recent, now, totalCost, plan, list);
        ModelMix(recent, cost, totalCost, list);
        CacheRebuilds(recent, cost, totalCost, list);
        ContextSize(recent, cost, totalCost, list);
        HeavySession(recent, cost, totalCost, list);

        return list
            .OrderByDescending(i => i.Impact)
            .ThenByDescending(i => i.SavingsUsd ?? 0)
            .ToList();
    }

    private static void WeeklyPace(UsageSnapshot s, List<Insight> list)
    {
        var rl = s.RateLimits;
        if (rl?.EffectiveSevenDayPercent is not int pct) return;
        var reset = rl.SevenDay?.ResetsAt ?? rl.Limits.FirstOrDefault(l => l.Group == "weekly" || l.Kind == "weekly_all")?.ResetsAt;
        if (reset is null || reset <= s.AsOf) return;

        var week = TimeSpan.FromDays(7);
        var left = reset.Value - s.AsOf;
        var elapsed = Math.Clamp(1 - left / week, 0, 1);
        var used = pct / 100.0;

        if (used >= 1)
        {
            list.Add(new Insight("Utilization", "Weekly limit reached",
                $"You've used all of this week's capacity. It resets {When(reset.Value)} ({Span(left)}).", InsightImpact.High));
            return;
        }
        if (elapsed < 0.1) return; // too early in the window to project a pace

        var projected = used / elapsed;
        if (projected > 1.05)
        {
            var hoursToFull = (1 - used) / (used / (elapsed * week.TotalHours));
            var runOut = s.AsOf.AddHours(hoursToFull);
            var early = reset.Value - runOut;
            list.Add(new Insight("Utilization", $"On pace to hit the weekly limit {Span(early)} early",
                $"{pct}% used with {elapsed:P0} of the week gone. At your average pace you'd reach 100% around {When(runOut)}, " +
                $"before the reset {When(reset.Value)}. Move routine edits to Sonnet or Haiku (/model) and keep Opus for planning " +
                "and hard debugging; /clear between unrelated tasks so each turn re-reads less context.",
                early > TimeSpan.FromDays(1) ? InsightImpact.High : InsightImpact.Medium));
        }
        else if (projected < 0.6 && left <= TimeSpan.FromDays(3))
        {
            list.Add(new Insight("Utilization", $"About {100 - pct}% of this week's capacity is still unused",
                $"The weekly window resets {When(reset.Value)} ({Span(left)}), and unused capacity doesn't roll over. " +
                "Good moment for backlog work: writing tests, refactors, documentation, code review or exploring a new idea.",
                InsightImpact.Medium));
        }
        else if (projected < 0.6)
        {
            list.Add(new Insight("Utilization", $"Plenty of weekly headroom (on pace for ~{Math.Round(projected * 100)}%)",
                $"{pct}% used with {elapsed:P0} of the week gone. You can afford Opus for hard problems or larger tasks this week.",
                InsightImpact.Low));
        }
        else
        {
            list.Add(new Insight("Utilization", $"Weekly usage on track (~{Math.Round(projected * 100)}% by reset)",
                $"{pct}% used with {elapsed:P0} of the week gone — close to fully using your plan without running out.",
                InsightImpact.Info));
        }
    }

    private static void FiveHourWindow(UsageSnapshot s, List<Insight> list)
    {
        var rl = s.RateLimits;
        if (rl?.EffectiveFiveHourPercent is not int pct || pct < 80) return;
        var reset = rl.FiveHour?.ResetsAt ?? rl.Limits.FirstOrDefault(l => l.Kind is "session" or "five_hour")?.ResetsAt;
        var when = reset is { } r && r > s.AsOf ? $" It resets {When(r)} ({Span(r - s.AsOf)})." : "";
        list.Add(new Insight("Utilization", $"5-hour window at {pct}%",
            $"Close to the session limit.{when} Finish small, well-scoped tasks now, switch to a lighter model, " +
            "or plan a break so the next window starts fresh for heavy work.",
            pct >= 95 ? InsightImpact.High : InsightImpact.Medium));
    }

    private static void PlanValue(List<UsageRecord> recent, DateTimeOffset now, double totalCost, SubscriptionPlan plan, List<Insight> list)
    {
        if (Plans.MonthlyUsd(plan) is not double price)
        {
            list.Add(new Insight("Cost", "Set your plan to compare value",
                "Pick your subscription plan above to see how your usage compares to what you pay.", InsightImpact.Info));
            return;
        }

        var spanDays = Math.Clamp((now - recent[0].Timestamp).TotalDays, 1, LookbackDays);
        var monthly = totalCost / spanDays * 30;
        var ratio = monthly / price;
        var name = Plans.Label(plan);

        if (ratio >= 1)
        {
            list.Add(new Insight("Cost", $"Your {name} plan is paying off: {ratio:0.#}× its price",
                $"Your usage would cost about {Formatting.CompactUsd(monthly)}/month at API list prices, against {Formatting.CompactUsd(price)}/month for {name}.",
                InsightImpact.Info));
        }
        else if (plan is SubscriptionPlan.Max5x or SubscriptionPlan.Max20x && ratio < 0.5)
        {
            var smaller = plan == SubscriptionPlan.Max20x ? "Max 5x" : "Pro";
            list.Add(new Insight("Cost", $"You may be over-provisioned on {name}",
                $"Your usage is worth about {Formatting.CompactUsd(monthly)}/month at API list prices, only {ratio:P0} of the {Formatting.CompactUsd(price)} plan price. " +
                $"If you rarely get near your limits, {smaller} could cover you for less.",
                InsightImpact.Medium, price - (Plans.MonthlyUsd(plan == SubscriptionPlan.Max20x ? SubscriptionPlan.Max5x : SubscriptionPlan.Pro) ?? price)));
        }
        else
        {
            list.Add(new Insight("Utilization", $"Light use for {name}: {ratio:P0} of the plan price",
                $"Your usage is worth about {Formatting.CompactUsd(monthly)}/month at API list prices. There's room to hand Claude more of your work.",
                InsightImpact.Low));
        }
    }

    private static void ModelMix(List<UsageRecord> recent, CostEstimator cost, double totalCost, List<Insight> list)
    {
        if (totalCost <= 0 || !cost.KnowsModel("claude-sonnet")) return;
        var opus = recent.Where(r => r.Model.Contains("opus", StringComparison.OrdinalIgnoreCase)).ToList();
        if (opus.Count == 0) return;

        var opusCost = opus.Sum(r => cost.EstimateCost(r) ?? 0);
        var asSonnet = opus.Sum(r => cost.EstimateCost(r with { Model = "claude-sonnet" }) ?? 0);
        var savings = opusCost - asSonnet;
        var share = opusCost / totalCost;
        if (share < 0.5 || savings < Math.Max(5, totalCost * 0.1)) return;

        list.Add(new Insight("Cost", $"Opus drives {share:P0} of your usage",
            $"The same {opus.Count:N0} Opus turns would cost about {Formatting.CompactUsd(savings)} less ({savings / opusCost:P0}) on Sonnet, " +
            "and Opus also uses up subscription limits faster. Default to Sonnet (/model sonnet) and switch to Opus for planning, " +
            "architecture and hard debugging, or use the opusplan model setting to plan with Opus and execute with Sonnet.",
            share > 0.85 ? InsightImpact.High : InsightImpact.Medium, savings));
    }

    private static void CacheRebuilds(List<UsageRecord> recent, CostEstimator cost, double totalCost, List<Insight> list)
    {
        int count = 0;
        long tokens = 0;
        double extra = 0;
        foreach (var session in recent.GroupBy(r => r.SessionId))
        {
            UsageRecord? prev = null;
            foreach (var r in session) // already in time order
            {
                if (prev is not null && r.Timestamp - prev.Timestamp >= CacheTtl && r.CacheCreationTokens >= ColdRebuildMinTokens)
                {
                    count++;
                    tokens += r.CacheCreationTokens;
                    extra += CacheWritePremium(r, cost);
                }
                prev = r;
            }
        }

        if (count >= 3 && extra >= 1)
        {
            list.Add(new Insight("Habits", $"{count} cold cache rebuilds after breaks",
                $"Coming back to a session after an hour or more re-sends its whole context as a fresh cache write: " +
                $"{Formatting.CompactTokens(tokens)} tokens, about {Formatting.CompactUsd(extra)} more than a warm cache. " +
                "Before stepping away, run /compact; after a long break, start a new session (/clear) with a short summary of where you were.",
                extra > totalCost * 0.1 ? InsightImpact.Medium : InsightImpact.Low, extra));
        }

        var writeCost = recent.Sum(r => cost.EstimateCost(r with { InputTokens = 0, OutputTokens = 0, CacheReadTokens = 0 }) ?? 0);
        if (totalCost > 0 && writeCost / totalCost > 0.3)
        {
            list.Add(new Insight("Habits", $"Cache writes are {writeCost / totalCost:P0} of your usage",
                "A healthy session mostly reads its context from cache. Frequent writes come from starting many short sessions, " +
                "switching models mid-session, editing CLAUDE.md or MCP servers while working, and long pauses. Keep related work in one session.",
                InsightImpact.Low));
        }
    }

    private static void ContextSize(List<UsageRecord> recent, CostEstimator cost, double totalCost, List<Insight> list)
    {
        if (totalCost <= 0) return;
        var large = recent.Where(r => ContextTokens(r) >= LargeContextTokens).ToList();
        if (large.Count == 0) return;
        var largeCost = large.Sum(r => cost.EstimateCost(r) ?? 0);
        var share = largeCost / totalCost;
        if (share < 0.25) return;

        list.Add(new Insight("Habits", $"{share:P0} of usage came from turns with 150K+ context",
            $"Every turn re-reads the whole conversation. {large.Count:N0} turns carried more than {Formatting.CompactTokens(LargeContextTokens)} tokens. " +
            "Use /clear between unrelated tasks, /compact when a task drags on, and /context to see what's filling it " +
            "(large MCP tool lists, big files, long logs). Let subagents do broad searches so only their summary lands in the main session.",
            share > 0.5 ? InsightImpact.High : InsightImpact.Medium));
    }

    private static void HeavySession(List<UsageRecord> recent, CostEstimator cost, double totalCost, List<Insight> list)
    {
        if (totalCost < 5) return;
        var top = recent
            .GroupBy(r => r.SessionId)
            .Select(g => (Records: g.ToList(), Cost: g.Sum(r => cost.EstimateCost(r) ?? 0)))
            .OrderByDescending(x => x.Cost)
            .FirstOrDefault();
        if (top.Records is null || top.Cost / totalCost < 0.2) return;

        var first = top.Records[0];
        var project = TranscriptLoader.FriendlyName(first.SessionCwd ?? TranscriptLoader.DecodeProjectFolder(first.ProjectFolder));
        var peak = top.Records.Max(ContextTokens);
        list.Add(new Insight("Habits", $"One session used {top.Cost / totalCost:P0} of the last 30 days",
            $"{project}, started {first.Timestamp.ToLocalTime().ToString("MMM d", CultureInfo.InvariantCulture)}: {top.Records.Count:N0} turns, " +
            $"~{Formatting.CompactUsd(top.Cost)}, context peaking at {Formatting.CompactTokens(peak)} tokens. " +
            "Long-running sessions get more expensive with every turn; split work into focused sessions and carry over a short summary.",
            InsightImpact.Low));
    }

    public static long ContextTokens(UsageRecord r) => r.InputTokens + r.CacheReadTokens + r.CacheCreationTokens;

    /// <summary>What a cache write cost beyond reading the same tokens from a warm cache.</summary>
    private static double CacheWritePremium(UsageRecord r, CostEstimator cost)
    {
        var write = cost.EstimateCost(r with { InputTokens = 0, OutputTokens = 0, CacheReadTokens = 0 }) ?? 0;
        var read = cost.EstimateCost(r with { InputTokens = 0, OutputTokens = 0, CacheReadTokens = r.CacheCreationTokens, CacheCreationTokens = 0 }) ?? 0;
        return write - read;
    }

    private static string When(DateTimeOffset t) => t.ToLocalTime().ToString("ddd HH:mm", CultureInfo.InvariantCulture);

    private static string Span(TimeSpan t) =>
        t.TotalDays >= 1 ? $"{(int)t.TotalDays}d {t.Hours}h"
        : t.TotalHours >= 1 ? $"{(int)t.TotalHours}h {t.Minutes}m"
        : $"{Math.Max(0, (int)t.TotalMinutes)}m";
}
