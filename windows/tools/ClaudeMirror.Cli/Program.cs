using ClaudeMirror.Core;

var engine = new AnalysisEngine();
// Personalized tips are Pro; the CLI goes by the license the app last confirmed, without a network check.
if (args.Contains("--insights-ai") && !engine.Licensing.IsPro())
{
    Console.Error.WriteLine("--insights-ai is a Pro feature. Activate a license key in the app (Settings → License).");
    return 2;
}
Console.WriteLine($"Claude directory : {engine.ClaudeDirectory}");
var sw = System.Diagnostics.Stopwatch.StartNew();
var snapshot = engine.Analyze();
sw.Stop();

Console.WriteLine($"Analyzed in      : {sw.ElapsedMilliseconds} ms");
Console.WriteLine($"Records          : {snapshot.Records.Count:N0}");
Console.WriteLine($"Grand total      : {Formatting.CompactTokens(snapshot.GrandTotal.Total)} tokens " +
                  $"(in {Formatting.CompactTokens(snapshot.GrandTotal.Input)}, out {Formatting.CompactTokens(snapshot.GrandTotal.Output)}, " +
                  $"cache write {Formatting.CompactTokens(snapshot.GrandTotal.CacheCreation)}, cache read {Formatting.CompactTokens(snapshot.GrandTotal.CacheRead)})");
Console.WriteLine($"Estimated cost   : {Formatting.CompactUsd(snapshot.TotalEstimatedCostUsd)}{(snapshot.HasUnknownCost ? " (some models unpriced)" : "")}");
Console.WriteLine($"5h window        : {Formatting.CompactTokens(snapshot.FiveHourWindow.Totals.Total)} tokens");
Console.WriteLine($"7d window        : {Formatting.CompactTokens(snapshot.SevenDayWindow.Totals.Total)} tokens");
Console.WriteLine($"Tiers            : user={snapshot.UserRateLimitTier ?? "-"}, org={snapshot.OrganizationRateLimitTier ?? "-"}");
Console.WriteLine();
Console.WriteLine("Top projects:");
foreach (var p in snapshot.Projects.Take(10))
    Console.WriteLine($"  {p.DisplayName,-40} {Formatting.CompactTokens(p.Totals.Total),8} tokens  {Formatting.CompactUsd(p.EstimatedCostUsd),9}  {p.Sessions,3} sessions");
Console.WriteLine();
Console.WriteLine("Models:");
foreach (var m in snapshot.Models)
    Console.WriteLine($"  {m.Model,-30} {Formatting.CompactTokens(m.Totals.Total),8} tokens  {(m.HasUnknownCost ? "unpriced" : Formatting.CompactUsd(m.EstimatedCostUsd))}");
Console.WriteLine();
Console.WriteLine("Last 7 days:");
foreach (var d in snapshot.Daily.TakeLast(7))
    Console.WriteLine($"  {d.Date:yyyy-MM-dd}  {Formatting.CompactTokens(d.Totals.Total),8} tokens  {Formatting.CompactUsd(d.EstimatedCostUsd)}");

if (args.Contains("--insights") || args.Contains("--insights-ai"))
{
    var insights = InsightsEngine.Analyze(engine.Profile(snapshot), engine.Cost, engine.Settings.Plan);
    Console.WriteLine();
    Console.WriteLine($"Insights (plan: {Plans.Label(engine.Settings.Plan)}):");
    foreach (var i in insights) PrintInsight(i);

    if (args.Contains("--insights-ai"))
    {
        var summary = ClaudeInsightsClient.BuildUsageSummary(engine.Profile(snapshot), engine.Cost, engine.Settings.Plan, insights);
        Console.WriteLine();
        Console.WriteLine($"Asking Claude ({engine.Settings.InsightsModel}) with a {summary.Length:N0}-char summary…");
        var ai = await new ClaudeInsightsClient(engine.Settings.ClaudeCliPath)
            .RunAsync(ClaudeInsightsClient.BuildPrompt(summary), engine.Settings.InsightsModel);
        Console.WriteLine(ai.Summary);
        foreach (var t in ai.Tips) PrintInsight(t);
        Console.WriteLine($"  (API-equivalent cost of this call: {(ai.CostUsd is { } c ? Formatting.CompactUsd(c) : "n/a")})");
    }
}

if (args.Contains("--coach"))
{
    var coach = CoachEngine.Build(engine.Profile(snapshot), engine.Cost);
    Console.WriteLine();
    Console.WriteLine("Coach:");
    foreach (var (headline, guidance) in new (string?, string?)[]
             {
                 (coach.Headroom?.Headline, coach.Headroom?.Guidance),
                 (coach.Weekdays?.Headline, coach.Weekdays?.Guidance),
                 (coach.Quiet?.Headline, coach.Quiet?.Guidance),
                 (coach.Context?.Headline, coach.Context?.Guidance),
             })
    {
        if (headline is null) continue;
        Console.WriteLine($"  {headline}");
        Console.WriteLine($"      {guidance}");
    }
    if (coach.Weekdays is { } w)
        Console.WriteLine($"  Weekdays: {string.Join("  ", w.Days.Select(d => $"{d.Label} {(d.AvgPercent is { } pc ? $"{pc:0}%" : $"{d.Share:P0}")}"))}");
    if (coach.Context is { } c)
        Console.WriteLine($"  Context growth (turn: median/p75): {string.Join("  ", c.Growth.Select(g => $"{g.Turn}: {Formatting.CompactTokens(g.Median)}/{Formatting.CompactTokens(g.Upper)}"))}");
}

return 0;

static void PrintInsight(Insight i)
{
    Console.WriteLine($"  [{i.Impact,-6}] {i.Category,-11} {i.Title}");
    if (i.Detail.Length > 0) Console.WriteLine($"           {i.Detail}");
    foreach (var e in i.Evidence) Console.WriteLine($"           • {e}");
    for (int n = 0; n < i.Actions.Count; n++) Console.WriteLine($"           {n + 1}. {i.Actions[n]}");
    if (i.Expected is { } x) Console.WriteLine($"           → {x}");
}
