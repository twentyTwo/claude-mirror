using ClaudeLens.Core;

var engine = new AnalysisEngine();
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
