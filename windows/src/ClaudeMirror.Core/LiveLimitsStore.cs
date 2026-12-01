using System.Text.Json;

namespace ClaudeMirror.Core;

/// <summary>
/// The last limits Mirror fetched live, kept on disk so a restart shows them
/// (with their age) while the next live fetch is pending or rate-limited.
/// Without it a restart fell back to Claude Code's cache, which can be days old.
/// </summary>
public sealed class LiveLimitsStore(string path)
{
    public static string DefaultPath => Path.Combine(AppSettings.DefaultDirectory, "live-limits.json");

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    /// <summary>The saved reading, or null when there is none or it cannot be read.</summary>
    public RateLimitInfo? Load()
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<RateLimitInfo>(File.ReadAllText(path), Json) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>Saves a reading as fetched. Best effort: losing it only costs the fallback after a restart.</summary>
    public void Save(RateLimitInfo info)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(info, Json));
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }
}
