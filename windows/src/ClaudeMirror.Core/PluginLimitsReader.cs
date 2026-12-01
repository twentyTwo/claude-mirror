using System.Text.Json;

namespace ClaudeMirror.Core;

/// <summary>
/// Reads the limits the usage-band Claude Code plugin saves. Claude Code hands rate
/// limits to plugins with every API response, and the plugin keeps the latest in its
/// store, ~/.claude/plugins/store/usage-band_*.json:
/// <c>{ "limits": [ { "kind": "five_hour", "percentUsed": 23, "resetsAt": "…Z" }, … ] }</c>.
/// That stays current while Claude Code runs, even when Anthropic's usage endpoint
/// answers 429. The file has no timestamp, so its last-write time is the reading's time.
/// </summary>
public static class PluginLimitsReader
{
    private const string FilePattern = "usage-band_*.json";

    /// <summary>The newest saved reading, or null when the plugin is not installed or its file is unreadable.</summary>
    public static RateLimitInfo? Read(string claudeDirectory)
    {
        try
        {
            var store = Path.Combine(claudeDirectory, "plugins", "store");
            if (!Directory.Exists(store)) return null;
            // The file name carries an install id, which can change on reinstall.
            var file = new DirectoryInfo(store).GetFiles(FilePattern)
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .FirstOrDefault();
            if (file is null) return null;

            using var doc = JsonDocument.Parse(File.ReadAllText(file.FullName));
            return Parse(doc.RootElement, new DateTimeOffset(file.LastWriteTimeUtc, TimeSpan.Zero));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>Parses the plugin's saved value; null when it holds neither window.</summary>
    public static RateLimitInfo? Parse(JsonElement root, DateTimeOffset savedAt)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("limits", out var limits)
            || limits.ValueKind != JsonValueKind.Array)
            return null;

        RateLimitWindow? five = null, week = null;
        foreach (var l in limits.EnumerateArray())
        {
            if (l.ValueKind != JsonValueKind.Object) continue;
            var kind = l.TryGetProperty("kind", out var k) && k.ValueKind == JsonValueKind.String ? k.GetString() : null;
            if (!l.TryGetProperty("percentUsed", out var p) || !p.TryGetDouble(out var percent)) continue;
            DateTimeOffset? resetsAt = l.TryGetProperty("resetsAt", out var r) && r.ValueKind == JsonValueKind.String
                && DateTimeOffset.TryParse(r.GetString(), out var at) ? at : null;

            var window = new RateLimitWindow((int)Math.Round(percent), resetsAt, null, null, null, null);
            if (kind == "five_hour") five = window;
            else if (kind == "seven_day") week = window;
        }

        return five is null && week is null ? null : new RateLimitInfo(savedAt, five, week, Array.Empty<RateLimitEntry>());
    }
}
