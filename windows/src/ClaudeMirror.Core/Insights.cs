using System.Globalization;
using System.Text.Json.Serialization;

namespace ClaudeMirror.Core;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum InsightImpact { Info = 0, Low = 1, Medium = 2, High = 3 }

/// <summary>
/// One finding. Detail says why it matters; Evidence lists the user's own numbers
/// behind it; Actions are the concrete steps; Expected is the payoff.
/// Category groups the UI: "Utilization", "Cost" or "Habits".
/// </summary>
public sealed record Insight(string Category, string Title, string Detail, InsightImpact Impact, double? SavingsUsd = null)
{
    public IReadOnlyList<string> Evidence { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> Actions { get; init; } = Array.Empty<string>();
    public string? Expected { get; init; }
    /// <summary>Optional small bar chart that makes the point at a glance (Claude's tips only).</summary>
    public TipChart? Chart { get; init; }
}

/// <summary>A few labeled bars, e.g. weeks, weekdays or projects; Target draws a reference line.</summary>
public sealed record TipChart(string Title, string Unit, IReadOnlyList<string> Labels, IReadOnlyList<double> Values, double? Target = null)
{
    /// <summary>Claude's requested form; null lets <see cref="TipCharts.Resolve"/> infer it from the data.</summary>
    public TipChartKind? Kind { get; init; }
}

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
/// Rule-based, personalized tips computed locally from the usage profile. Costs are
/// API list-price estimates; on a subscription they stand in for how fast the
/// limits are consumed.
/// </summary>
public static class InsightsEngine
{
    public const int LookbackDays = UsageProfile.LookbackDays;
    public const long LargeContextTokens = UsageProfile.LargeContextTokens;
    /// <summary>Claude Code writes 1-hour prompt-cache entries; a longer pause means the next turn rebuilds the cache.</summary>
    public static readonly TimeSpan CacheTtl = TimeSpan.FromHours(1);
    private const long ColdRebuildMinTokens = 20_000;

    public static IReadOnlyList<Insight> Analyze(UsageSnapshot s, CostEstimator cost, SubscriptionPlan plan) =>
        Analyze(UsageProfile.Build(s, cost), cost, plan);

    public static IReadOnlyList<Insight> Analyze(UsageProfile p, CostEstimator cost, SubscriptionPlan plan)
    {
        var list = new List<Insight>();
        WeeklyPaceNow(p, list);
        FiveHourNow(p, list);

        if (p.Recent.Count == 0)
        {
            list.Add(new Insight("Utilization", "No Claude Code activity in the last 30 days",
                "Nothing to analyze yet. Tips appear here once there are transcripts in ~/.claude/projects.", InsightImpact.Info));
            return list;
        }

        WeeklyCapacity(p, plan, list);
        FiveHourWindows(p, list);
        Projects(p, list);
        PlanValue(p, plan, list);
        ModelMix(p, cost, list);
        CacheRebuilds(p, cost, list);
        ContextSize(p, cost, list);
        HeavySession(p, cost, list);
        Coach(CoachEngine.Build(p, cost), list);

        return list
            .OrderByDescending(i => i.Impact)
            .ThenByDescending(i => i.SavingsUsd ?? 0)
            .ToList();
    }

    // ── Utilization ──────────────────────────────────────────────────────────

    /// <summary>Time-critical: running out before the reset, or capacity about to expire unused.</summary>
    private static void WeeklyPaceNow(UsageProfile p, List<Insight> list)
    {
        if (p.WeeklyPercent is not int pct || p.WeeklyResetsAt is not { } reset || reset <= p.AsOf) return;
        var left = reset - p.AsOf;
        var elapsed = Math.Clamp(1 - left / UsageProfile.Week, 0, 1);
        var used = pct / 100.0;

        if (used >= 1)
        {
            list.Add(new Insight("Utilization", "Weekly limit reached",
                "You've used all of this week's capacity.", InsightImpact.High)
            {
                Evidence = [$"Weekly limit: {pct}%", $"Resets {When(reset)} ({Span(left)})"],
                Actions = ["Use the time to plan: write specs and task lists so the next week starts with well-defined work.",
                           "Apply the Opus and context tips below so next week lasts longer."],
            });
            return;
        }
        if (elapsed < 0.1) return; // too early in the window to project a pace

        var projected = used / elapsed;
        if (projected > 1.05)
        {
            var hoursToFull = (1 - used) / (used / (elapsed * UsageProfile.Week.TotalHours));
            var runOut = p.AsOf.AddHours(hoursToFull);
            var early = reset - runOut;
            list.Add(new Insight("Utilization", $"On pace to hit the weekly limit {Span(early)} before the reset",
                "At your current pace you'll be locked out before the window resets.",
                early > TimeSpan.FromDays(1) ? InsightImpact.High : InsightImpact.Medium)
            {
                Evidence = [$"{pct}% used with {elapsed:P0} of the week gone",
                            $"At your average pace: 100% around {When(runOut)}",
                            $"Weekly reset: {When(reset)}"],
                Actions = ["Switch routine work to Sonnet now: /model sonnet.",
                           "Keep Opus for planning and hard bugs only (or /model opusplan).",
                           "/clear between unrelated tasks so each turn re-reads less context."],
                Expected = $"Keep working until the reset instead of losing ~{Span(early)}.",
            });
        }
        else if (projected < 0.6 && left <= TimeSpan.FromDays(3))
        {
            var top = p.Projects.FirstOrDefault()?.Name;
            list.Add(new Insight("Utilization", $"{100 - pct}% of this week's capacity expires {When(reset)}",
                "Unused weekly capacity doesn't roll over — this is the cheapest Claude time you'll get.", InsightImpact.Medium)
            {
                Evidence = [$"{pct}% used, {Span(left)} until the reset",
                            $"On pace for only ~{Math.Round(projected * 100)}% by the reset"],
                Actions = [top is null ? "Queue backlog work now: tests, refactors, docs, dependency upgrades."
                                       : $"Queue backlog work in {top} now: tests, refactors, docs, dependency upgrades.",
                           "Run two sessions in parallel so one works while you review the other.",
                           "Have Claude review recent changes or explore an idea you've been putting off."],
                Expected = $"Up to {100 - pct}% more of this week's plan put to work.",
            });
        }
    }

    private static void FiveHourNow(UsageProfile p, List<Insight> list)
    {
        if (p.FiveHourPercent is not int pct || pct < 80) return;
        var reset = p.FiveHourResetsAt is { } r && r > p.AsOf ? r : (DateTimeOffset?)null;
        list.Add(new Insight("Utilization", $"5-hour window at {pct}% right now",
            "You're close to the session limit.", pct >= 95 ? InsightImpact.High : InsightImpact.Medium)
        {
            Evidence = reset is { } rr ? [$"5-hour window: {pct}%", $"Resets {When(rr)} ({Span(rr - p.AsOf)})"] : [$"5-hour window: {pct}%"],
            Actions = ["Finish small, well-scoped tasks now; leave big ones for the fresh window.",
                       "Switch to Sonnet or Haiku for the rest of this window (/model).",
                       "Use the wait to review diffs and write the next prompts."],
        });
    }

    /// <summary>How much of the plan's weekly capacity gets used, from calibrated weekly history.</summary>
    private static void WeeklyCapacity(UsageProfile p, SubscriptionPlan plan, List<Insight> list)
    {
        var current = p.CurrentWeek;
        var completed = p.CompletedWeeks;
        if (current is null) return;

        var evidence = new List<string>();
        if (completed.Count > 0)
            evidence.Add($"Estimated weekly usage, oldest → newest: {string.Join(" · ", completed.Select(w => $"{w.EstimatedPercent:0}%"))}");
        var elapsed = Math.Clamp((p.AsOf - current.Start) / UsageProfile.Week, 0, 1);
        double? projected = elapsed >= 0.1 && current.EstimatedPercent is { } cp ? cp / elapsed : null;
        evidence.Add(projected is { } pr
            ? $"This week: {current.EstimatedPercent:0}% so far, {elapsed:P0} of the week gone → on pace for ~{pr:0}%"
            : $"This week: {current.EstimatedPercent:0}% so far");
        evidence.Add($"{p.ActiveDays} active and {p.IdleDays} idle days in the last 30");
        if (p.WeeklyResetsAt is { } reset) evidence.Add($"Your week resets {When(reset)}");

        var samples = completed.Select(w => w.EstimatedPercent!.Value).ToList();
        if (samples.Count == 0 && projected is { } only) samples.Add(Math.Min(only, 100));
        if (samples.Count == 0) return;
        var avg = samples.Average();
        var busiestDay = WeekdayName(Array.IndexOf(p.TurnsByWeekday, p.TurnsByWeekday.Max()));
        var resetDay = p.WeeklyResetsAt is { } rd ? rd.ToLocalTime().ToString("dddd", CultureInfo.InvariantCulture) : "the reset";
        const string why = "Estimated by calibrating your Claude Code usage against the real limit percentages Claude reports; chats on claude.ai count toward the same limit but aren't included.";

        if (samples.Max() >= 95)
        {
            var next = plan switch { SubscriptionPlan.Pro => "Max 5x", SubscriptionPlan.Max5x => "Max 20x", _ => null };
            list.Add(new Insight("Utilization", "You regularly run into your weekly limit", why,
                samples.Count(x => x >= 95) >= 2 ? InsightImpact.High : InsightImpact.Medium)
            {
                Evidence = evidence,
                Actions = new[]
                {
                    "Apply the Opus and context tips below first — they cut usage per task without cutting the work.",
                    $"Spread heavy work across the week; {busiestDay} is your busiest day.",
                    next is null ? null : $"If you still hit the limit most weeks, {next} may be worth it.",
                }.OfType<string>().ToList(),
                Expected = "Fewer lockouts before the weekly reset.",
            });
            return;
        }

        var impact = avg < 50 ? InsightImpact.High : avg < 75 ? InsightImpact.Medium : InsightImpact.Info;
        var actions = new List<string>();
        if (avg < 75)
        {
            actions.Add($"Check in on {DayBefore(resetDay)}: if the week is below ~70%, spend the rest on backlog — tests, refactors, docs, dependency upgrades, code review.");
            actions.Add(p.Projects.Count >= 2
                ? $"Run two sessions in parallel, e.g. {p.Projects[0].Name} and {p.Projects[1].Name}, so one works while you review the other."
                : "Run a second session in parallel (another project or git worktree) while you review the first.");
            actions.Add("Hand Claude larger, well-specified tasks: plan in plan mode first, then let it implement end to end instead of steering small edits.");
            if (p.IdleDays >= 8)
                actions.Add($"You had {p.IdleDays} idle days in the last 30; even a short session on those days (reviews, tests) uses capacity that otherwise expires.");
        }
        else
        {
            actions.Add("You're using your plan well. Keep an eye on the pace card above so you don't run out early.");
        }

        list.Add(new Insight("Utilization", $"You use about {avg:0}% of your weekly capacity", why, impact)
        {
            Evidence = evidence,
            Actions = actions,
            Expected = avg < 75 ? $"Reaching ~80% would be about {80 / Math.Max(avg, 1):0.#}× the Claude work you get today for the same price." : null,
        });
    }

    /// <summary>5-hour windows: hitting the limit during work stretches vs leaving them mostly unused.</summary>
    private static void FiveHourWindows(UsageProfile p, List<Insight> list)
    {
        var blocks = p.FiveHourBlocks;
        if (blocks.Count < 2) return;

        var evidence = new List<string> { $"{blocks.Count} five-hour windows opened in the last 30 days ({blocks.Sum(b => b.Turns):N0} turns)" };
        var estimates = blocks.Where(b => b.EstimatedPercent is not null).Select(b => b.EstimatedPercent!.Value).OrderBy(x => x).ToList();
        double? median = estimates.Count > 0 ? estimates[estimates.Count / 2] : null;
        var hits = blocks.Where(b => b.EstimatedPercent >= 90).ToList();
        if (median is { } m)
        {
            var max = blocks.MaxBy(b => b.EstimatedPercent!.Value)!;
            evidence.Add($"Estimated use per window: median {m:0}%, highest {max.EstimatedPercent:0}% ({When(max.Start)})");
        }
        if (hits.Count > 0)
            evidence.Add($"{hits.Count} window(s) reached 90%+: {string.Join(", ", hits.TakeLast(3).Select(b => When(b.Start)))}");
        if (p.CommonStartHour is int h)
            evidence.Add($"Your work stretches usually start around {h:00}:00 and last {p.AvgStretchHours:0.#}h on average");

        var align = p.CommonStartHour is int sh && p.AvgStretchHours >= 3
            ? $"The 5-hour window starts with your first message. Send a short message (any project, Haiku is fine) around {Hour(sh - 2)} — the window then resets around {Hour(sh + 3)}, in the middle of your usual stretch, so the second half gets a fresh window."
            : null;
        var weeklyTight = p.CompletedWeeks.Any(w => w.EstimatedPercent >= 90);

        if (hits.Count > 0)
        {
            list.Add(new Insight("Utilization", $"You hit the 5-hour limit in {hits.Count} of {blocks.Count} windows in the last 30 days",
                "Hitting the session limit mid-work means waiting for a reset during your productive hours.",
                hits.Count >= 3 ? InsightImpact.High : InsightImpact.Medium)
            {
                Evidence = evidence,
                Actions = new[]
                {
                    align,
                    "When a window passes ~70%, switch to Sonnet for the rest of it (/model sonnet).",
                    "Batch small questions into one message: every turn re-reads the whole context.",
                }.OfType<string>().ToList(),
                Expected = "Fewer waits for a reset during your working hours.",
            });
        }
        else if (median is { } med && med < 40 && !weeklyTight)
        {
            var second = p.Projects.Count >= 2 ? $" (e.g. {p.Projects[1].Name} alongside {p.Projects[0].Name})" : "";
            list.Add(new Insight("Utilization", $"Your 5-hour windows are mostly underused (median ~{med:0}%)",
                "Each window you open is capacity you can fill; you're far from the session limit.", InsightImpact.Low)
            {
                Evidence = evidence,
                Actions = [$"Run a second session in parallel during your work stretches{second}.",
                           "Give Claude bigger chunks of work per prompt instead of many small steps.",
                           "Use spare windows for background work: test coverage, docs, refactors."],
                Expected = "More done per working session without touching the limit.",
            });
        }
        else
        {
            var actions = new List<string>();
            if (align is not null && p.AvgStretchHours >= 4) actions.Add(align);
            if (!weeklyTight)
                actions.Add("You have room in most windows: run a second session in parallel during busy stretches.");
            actions.Add("If a window gets close to the limit, switch to Sonnet for the rest of it (/model sonnet).");
            list.Add(new Insight("Utilization", median is { } md
                    ? $"{blocks.Count} five-hour windows in the last 30 days, typically ~{md:0}% used"
                    : $"{blocks.Count} five-hour windows in the last 30 days",
                "How you use the 5-hour session windows across your work stretches.",
                align is not null && p.AvgStretchHours >= 5 ? InsightImpact.Low : InsightImpact.Info)
            {
                Evidence = evidence,
                Actions = actions,
            });
        }
    }

    private static void Projects(UsageProfile p, List<Insight> list)
    {
        if (p.Projects.Count == 0 || p.RecentCostUsd <= 0) return;
        var top = p.Projects.Take(5).ToList();
        var actions = new List<string>();
        foreach (var pr in top.Where(x => x.Share >= 0.1))
        {
            if (pr.OpusShare > 0.8 && actions.Count < 3)
                actions.Add($"{pr.Name}: {pr.OpusShare:P0} Opus — try Sonnet for its routine edits (/model sonnet).");
            if (pr.AvgContextTokens >= LargeContextTokens && actions.Count < 3)
                actions.Add($"{pr.Name}: average context {Formatting.CompactTokens(pr.AvgContextTokens)} per turn — /clear between tasks and keep its CLAUDE.md short.");
        }
        if (actions.Count == 0) actions.Add("No project stands out as wasteful — model mix and context size look reasonable everywhere.");

        list.Add(new Insight("Habits", $"Where your usage goes: {top[0].Name} is {top[0].Share:P0}",
            "Usage per project over the last 30 days, with the model mix and context size that drive it.",
            actions.Count > 0 && !actions[0].StartsWith("No project") ? InsightImpact.Low : InsightImpact.Info)
        {
            Evidence = top.Select(x =>
                $"{x.Name}: {x.Share:P0} · {x.Turns:N0} turns in {x.Sessions} session{(x.Sessions == 1 ? "" : "s")} · {x.OpusShare:P0} Opus · avg context {Formatting.CompactTokens(x.AvgContextTokens)}").ToList(),
            Actions = actions,
        });
    }

    // ── Cost ─────────────────────────────────────────────────────────────────

    private static void PlanValue(UsageProfile p, SubscriptionPlan plan, List<Insight> list)
    {
        if (Plans.MonthlyUsd(plan) is not double price)
        {
            list.Add(new Insight("Cost", "Set your plan to compare value",
                "Pick your subscription plan above to see how your usage compares to what you pay.", InsightImpact.Info));
            return;
        }

        var spanDays = Math.Clamp((p.AsOf - p.Recent[0].Timestamp).TotalDays, 1, LookbackDays);
        var monthly = p.RecentCostUsd / spanDays * 30;
        var ratio = monthly / price;
        var name = Plans.Label(plan);
        var evidence = new[]
        {
            $"Your usage ≈ {Formatting.CompactUsd(monthly)}/month at API list prices",
            $"{name} costs ${price:0}/month → {Times(ratio)} value",
        };

        if (ratio >= 1)
        {
            list.Add(new Insight("Cost", $"Your {name} plan is paying off: {Times(ratio)} its price",
                "Paying per token would cost you more than the subscription.", InsightImpact.Info) { Evidence = evidence });
        }
        else if (plan is SubscriptionPlan.Max5x or SubscriptionPlan.Max20x && ratio < 0.5)
        {
            var smaller = plan == SubscriptionPlan.Max20x ? SubscriptionPlan.Max5x : SubscriptionPlan.Pro;
            var diff = price - Plans.MonthlyUsd(smaller)!.Value;
            list.Add(new Insight("Cost", $"You may be over-provisioned on {name}",
                "Your usage is a small fraction of what the plan costs.", InsightImpact.Medium, diff)
            {
                Evidence = evidence,
                Actions = ["First try the utilization tips above — the plan pays off if you use it more.",
                           $"If you rarely get near your limits, {Plans.Label(smaller)} would likely cover you."],
                Expected = $"Save ${diff:0}/month.",
            });
        }
        else
        {
            list.Add(new Insight("Utilization", $"Light use for {name}: {ratio:P0} of the plan price",
                "There's room to hand Claude more of your work.", InsightImpact.Low)
            {
                Evidence = evidence,
                Actions = ["See the weekly capacity tip for concrete ways to use more of the plan."],
            });
        }
    }

    private static void ModelMix(UsageProfile p, CostEstimator cost, List<Insight> list)
    {
        var total = p.RecentCostUsd;
        if (total <= 0 || !cost.KnowsModel("claude-sonnet")) return;
        var opus = p.Recent.Where(UsageProfile.IsOpus).ToList();
        if (opus.Count == 0) return;

        var opusCost = opus.Sum(r => cost.EstimateCost(r) ?? 0);
        var asSonnet = opus.Sum(r => cost.EstimateCost(r with { Model = "claude-sonnet" }) ?? 0);
        var savings = opusCost - asSonnet;
        var share = opusCost / total;
        if (share < 0.5 || savings < Math.Max(5, total * 0.1)) return;

        var byProject = opus.GroupBy(UsageProfile.ProjectName)
            .Select(g => (Name: g.Key, Cost: g.Sum(r => cost.EstimateCost(r) ?? 0)))
            .OrderByDescending(x => x.Cost).Take(3).ToList();

        list.Add(new Insight("Cost", $"Opus drives {share:P0} of your usage",
            "Opus uses up subscription limits several times faster than Sonnet for the same work.",
            share > 0.85 ? InsightImpact.High : InsightImpact.Medium, savings)
        {
            Evidence = [$"{opus.Count:N0} of {p.Recent.Count:N0} turns ran on Opus ({(double)opus.Count / p.Recent.Count:P0})",
                        $"≈ {Formatting.CompactUsd(opusCost)} of {Formatting.CompactUsd(total)} at API prices ({share:P0})",
                        $"Most Opus usage: {string.Join(", ", byProject.Select(x => $"{x.Name} ({Formatting.CompactUsd(x.Cost)})"))}"],
            Actions = ["Make Sonnet your default: /model sonnet, or \"model\": \"sonnet\" in ~/.claude/settings.json.",
                       "Switch to Opus (/model opus) only for planning, architecture and tricky bugs — or use /model opusplan (Opus in plan mode, Sonnet for execution).",
                       $"Start with {byProject[0].Name}, your biggest Opus project."],
            Expected = $"≈ {Formatting.CompactUsd(savings)} less at API prices ({savings / opusCost:P0} of Opus usage) — the same limits stretch much further.",
        });
    }

    // ── Habits ───────────────────────────────────────────────────────────────

    private static void CacheRebuilds(UsageProfile p, CostEstimator cost, List<Insight> list)
    {
        var total = p.RecentCostUsd;
        var events = new List<(UsageRecord Record, TimeSpan Gap, double Extra)>();
        foreach (var session in p.Recent.GroupBy(r => r.SessionId))
        {
            UsageRecord? prev = null;
            foreach (var r in session) // already in time order
            {
                if (prev is not null && r.Timestamp - prev.Timestamp >= CacheTtl && r.CacheCreationTokens >= ColdRebuildMinTokens)
                    events.Add((r, r.Timestamp - prev.Timestamp, CacheWritePremium(r, cost)));
                prev = r;
            }
        }

        var extra = events.Sum(e => e.Extra);
        if (events.Count >= 3 && extra >= 1)
        {
            var worst = events.GroupBy(e => UsageProfile.ProjectName(e.Record)).OrderByDescending(g => g.Count()).First();
            var medianGap = events.Select(e => e.Gap).OrderBy(g => g).ElementAt(events.Count / 2);
            list.Add(new Insight("Habits", $"{events.Count} cold cache rebuilds after breaks",
                "After an hour away, the next turn re-sends the whole conversation as a fresh cache write instead of a cheap cache read.",
                extra > total * 0.1 ? InsightImpact.Medium : InsightImpact.Low, extra)
            {
                Evidence = [$"{events.Count} returns to a session after 1h+ breaks (typical break {Span(medianGap)})",
                            $"{Formatting.CompactTokens(events.Sum(e => e.Record.CacheCreationTokens))} tokens re-written, ≈ {Formatting.CompactUsd(extra)} more than a warm cache",
                            $"Most affected: {worst.Key} ({worst.Count()} times)"],
                Actions = ["Before a break, run /compact so there's less to rebuild.",
                           "After a long break on a big session, start fresh (/clear) with a short summary of where you left off.",
                           "Try to finish a task in one sitting rather than leaving a huge session open overnight."],
                Expected = $"≈ {Formatting.CompactUsd(extra)} less at API prices over 30 days.",
            });
        }

        var writeCost = p.Recent.Sum(r => cost.EstimateCost(r with { InputTokens = 0, OutputTokens = 0, CacheReadTokens = 0 }) ?? 0);
        if (total > 0 && writeCost / total > 0.3)
        {
            list.Add(new Insight("Habits", $"Cache writes are {writeCost / total:P0} of your usage",
                "A healthy session mostly reads its context from cache; writes cost about 12× more per token.", InsightImpact.Low)
            {
                Evidence = [$"≈ {Formatting.CompactUsd(writeCost)} of {Formatting.CompactUsd(total)} went to cache writes"],
                Actions = ["Keep related work in one session instead of many short ones.",
                           "Avoid switching models mid-session — the cache is per model.",
                           "Don't edit CLAUDE.md or MCP servers in the middle of a session; it invalidates the cache."],
            });
        }
    }

    private static void ContextSize(UsageProfile p, CostEstimator cost, List<Insight> list)
    {
        var total = p.RecentCostUsd;
        if (total <= 0) return;
        var large = p.Recent.Where(r => UsageProfile.ContextTokens(r) >= LargeContextTokens).ToList();
        if (large.Count == 0) return;
        var largeCost = large.Sum(r => cost.EstimateCost(r) ?? 0);
        var share = largeCost / total;
        if (share < 0.25) return;

        // What those turns would cost if their context had been held at the threshold.
        var capped = large.Sum(r =>
        {
            var f = (double)LargeContextTokens / UsageProfile.ContextTokens(r);
            return cost.EstimateCost(r with
            {
                InputTokens = (long)(r.InputTokens * f),
                CacheReadTokens = (long)(r.CacheReadTokens * f),
                CacheCreationTokens = (long)(r.CacheCreationTokens * f),
            }) ?? 0;
        });
        var savings = largeCost - capped;

        var biggest = p.Recent.GroupBy(r => r.SessionId)
            .Select(g => (First: g.First(), Peak: g.Max(UsageProfile.ContextTokens), Turns: g.Count()))
            .OrderByDescending(x => x.Peak).Take(3)
            .Select(x => $"{UsageProfile.ProjectName(x.First)} ({x.First.Timestamp.ToLocalTime().ToString("MMM d", CultureInfo.InvariantCulture)}): peak {Formatting.CompactTokens(x.Peak)}, {x.Turns} turns");

        list.Add(new Insight("Habits", $"{share:P0} of usage came from turns with 150K+ context",
            "Every turn re-reads the whole conversation, so a long session gets more expensive with each message.",
            share > 0.5 ? InsightImpact.High : InsightImpact.Medium, savings)
        {
            Evidence = [$"{large.Count:N0} of {p.Recent.Count:N0} turns carried more than {Formatting.CompactTokens(LargeContextTokens)} tokens",
                        $"Average context per turn: {Formatting.CompactTokens((long)p.Recent.Average(UsageProfile.ContextTokens))}",
                        $"Largest sessions: {string.Join("; ", biggest)}"],
            Actions = ["/clear when you switch to an unrelated task.",
                       "/compact once a task runs long — well before it reaches 150K.",
                       "/context to see what fills it: MCP tool lists, large files, long logs.",
                       "Use subagents for broad codebase searches so only their summary lands in the main session."],
            Expected = $"Keeping those turns at 150K would save ≈ {Formatting.CompactUsd(savings)} at API prices.",
        });
    }

    private static void HeavySession(UsageProfile p, CostEstimator cost, List<Insight> list)
    {
        var total = p.RecentCostUsd;
        if (total < 5) return;
        var top = p.Recent
            .GroupBy(r => r.SessionId)
            .Select(g => (Records: g.ToList(), Cost: g.Sum(r => cost.EstimateCost(r) ?? 0)))
            .OrderByDescending(x => x.Cost)
            .FirstOrDefault();
        if (top.Records is null || top.Cost / total < 0.2) return;

        var first = top.Records[0];
        var duration = top.Records[^1].Timestamp - first.Timestamp;
        list.Add(new Insight("Habits", $"One session used {top.Cost / total:P0} of the last 30 days",
            "Long-running sessions get more expensive with every turn.", InsightImpact.Low)
        {
            Evidence = [$"{UsageProfile.ProjectName(first)}, started {When(first.Timestamp)}, ran {Span(duration)}",
                        $"{top.Records.Count:N0} turns, ≈ {Formatting.CompactUsd(top.Cost)} at API prices",
                        $"Context peaked at {Formatting.CompactTokens(top.Records.Max(UsageProfile.ContextTokens))} tokens"],
            Actions = ["Split work into focused sessions: one feature or bug per session.",
                       "When a session passes ~100 turns, /compact or start a new one with a short summary."],
        });
    }

    // ── Companion: weekday rhythm, idle hours, fresh context ────────────────

    private static void Coach(CoachReport c, List<Insight> list)
    {
        if (c.Weekdays is { } w)
        {
            list.Add(new Insight("Utilization", w.Headline, w.Guidance, InsightImpact.Info)
            {
                Evidence = [$"Average per weekday: {string.Join(" · ", w.Days.Select(d => d.AvgPercent is { } pc ? $"{d.Label} {pc:0}%" : $"{d.Label} {d.Share:P0}"))}"],
                Actions = [$"Keep hands-on, interactive work for {WeekdayName(w.Heaviest)}s and queue hand-off tasks for {WeekdayName(w.Lightest)}s.",
                           "Keep a short backlog of well-specified tasks (tests, refactors, docs) ready for quiet days.",
                           "Check the weekly meter the day before your reset and spend what's left."],
            });
        }

        if (c.Quiet is { } q)
        {
            list.Add(new Insight("Utilization", q.Headline, q.Guidance, InsightImpact.Low)
            {
                Evidence = [$"Under 1% of your turns fall between {q.StartHour:00}:00 and {(q.StartHour + q.Hours) % 24:00}:00 ({q.Hours}h)",
                            $"Five-hour windows opened per active day: {q.WindowsPerActiveDay:0.#}"],
                Actions = ["Before you stop for the day, start a long, self-checking task in its own git worktree (\"implement X, run the tests, fix failures\").",
                           "Or schedule a headless run: Task Scheduler → claude -p \"<task>\" --permission-mode acceptEdits in the project folder.",
                           "Review the result first thing next morning with a fresh 5-hour window."],
                Expected = "Work gets done in hours that are otherwise unused, without touching your daytime 5-hour windows.",
            });
        }

        if (c.Context is { } x && x.SessionsPastFresh > 0)
        {
            var evidence = new List<string>
            {
                $"{x.SessionsPastFresh} sessions passed {Formatting.CompactTokens(x.FreshAtTokens)} context; {x.TurnsPastFresh:N0} turns ran beyond it ({x.ShareOfUsagePastFresh:P0} of usage)",
            };
            if (x.MedianTurnsToFresh is { } n) evidence.Add($"Your sessions typically reach {Formatting.CompactTokens(x.FreshAtTokens)} after {n} turns");
            if (x.CostMultiplier is { } m) evidence.Add($"A turn past {Formatting.CompactTokens(x.FreshAtTokens)} costs ~{m:0.#}× a turn under 50K");
            list.Add(new Insight("Habits", x.Headline, x.Guidance,
                x.ShareOfUsagePastFresh > 0.5 ? InsightImpact.Medium : InsightImpact.Low)
            {
                Evidence = evidence,
                Actions = x.Techniques.Take(3).ToList(),
                Expected = "Each turn re-reads less, so the same limits cover more work.",
            });
        }
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    public static long ContextTokens(UsageRecord r) => UsageProfile.ContextTokens(r);

    /// <summary>What a cache write cost beyond reading the same tokens from a warm cache.</summary>
    private static double CacheWritePremium(UsageRecord r, CostEstimator cost)
    {
        var write = cost.EstimateCost(r with { InputTokens = 0, OutputTokens = 0, CacheReadTokens = 0 }) ?? 0;
        var read = cost.EstimateCost(r with { InputTokens = 0, OutputTokens = 0, CacheReadTokens = r.CacheCreationTokens, CacheCreationTokens = 0 }) ?? 0;
        return write - read;
    }

    private static string WeekdayName(int mondayIndex) =>
        ((DayOfWeek)((mondayIndex + 1) % 7)).ToString();

    private static string DayBefore(string dayName) =>
        Enum.TryParse<DayOfWeek>(dayName, out var d) ? ((DayOfWeek)(((int)d + 6) % 7)).ToString() : "the day before the reset";

    private static string Times(double x) => x >= 10 ? $"{x:0}×" : $"{x:0.#}×";

    private static string Hour(int h) => $"{((h % 24) + 24) % 24:00}:00";

    private static string When(DateTimeOffset t) => t.ToLocalTime().ToString("ddd HH:mm", CultureInfo.InvariantCulture);

    private static string Span(TimeSpan t) =>
        t.TotalDays >= 1 ? $"{(int)t.TotalDays}d {t.Hours}h"
        : t.TotalHours >= 1 ? $"{(int)t.TotalHours}h {t.Minutes}m"
        : $"{Math.Max(0, (int)t.TotalMinutes)}m";
}
