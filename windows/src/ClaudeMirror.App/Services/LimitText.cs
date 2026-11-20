using ClaudeMirror.Core;

namespace ClaudeMirror.App.Services;

/// <summary>Shared wording for the 5-hour / weekly limits wherever they appear: title-bar pill, taskbar chip, tooltips.</summary>
internal static class LimitText
{
    /// <summary>Compact time left for a chip or pill; "–" when no 5-hour window is running (it starts with the next message).</summary>
    public static string Left(DateTimeOffset? resetsAt, DateTimeOffset now) => Formatting.TimeLeft(resetsAt, now) ?? "–";

    /// <summary>Pill segment: "5h 17% (2h 05m left)".</summary>
    public static string Pill(string label, double fraction, DateTimeOffset? resetsAt, DateTimeOffset now) =>
        $"{label} {fraction:P0}" + (Formatting.TimeLeft(resetsAt, now) is { } left ? $" ({left} left)" : "");

    /// <summary>Two-line hover text with the exact reset times, which the compact pill and chip leave out.</summary>
    public static string ToolTip(UsagePressure p, DateTimeOffset now)
    {
        var lines = new[]
        {
            Line("5-hour limit", p.FiveHourFraction, p.FiveHourResetsAt, now),
            Line("Weekly limit", p.WeeklyFraction, p.WeeklyResetsAt, now),
        };
        return string.Join("\n", lines.Where(l => l is not null));
    }

    private static string? Line(string name, double? fraction, DateTimeOffset? resetsAt, DateTimeOffset now) =>
        fraction is not { } f ? null
        : resetsAt is { } r ? $"{name}: {f:P0} used · resets {Formatting.ResetClock(r, now)} (in {Formatting.TimeLeft(r - now)})"
        : f == 0 ? $"{name}: 0% used · no window running"
        : $"{name}: {f:P0} used";
}
