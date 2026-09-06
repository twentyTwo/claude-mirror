using System.Globalization;
using System.Text.Json;

namespace ClaudeLens.Core;

/// <summary>
/// Parses one JSONL transcript line into a <see cref="UsageRecord"/>.
/// Tolerant by design (see docs/data-format.md): lines that are not assistant
/// messages with a usage block, or that fail to parse, yield null.
/// </summary>
public static class TranscriptParser
{
    public static UsageRecord? ParseLine(string line, string projectFolder)
    {
        if (string.IsNullOrWhiteSpace(line)) return null;

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(line);
        }
        catch (JsonException)
        {
            return null;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (root.TryGetProperty("type", out var typeEl) is false || typeEl.GetString() != "assistant") return null;
            if (root.TryGetProperty("message", out var msg) is false || msg.ValueKind != JsonValueKind.Object) return null;
            if (msg.TryGetProperty("usage", out var usage) is false || usage.ValueKind != JsonValueKind.Object) return null;
            if (root.TryGetProperty("timestamp", out var tsEl) is false || tsEl.ValueKind != JsonValueKind.String) return null;
            if (DateTimeOffset.TryParse(tsEl.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var ts) is false) return null;

            var model = GetString(msg, "model") ?? "unknown";
            var sessionId = GetString(root, "sessionId") ?? string.Empty;
            var uuid = GetString(root, "uuid") ?? string.Empty;
            var cwd = GetString(root, "cwd");

            return new UsageRecord(
                Timestamp: ts,
                SessionId: sessionId,
                Uuid: uuid,
                SessionCwd: cwd,
                ProjectFolder: projectFolder,
                Model: model,
                InputTokens: GetInt64(usage, "input_tokens"),
                OutputTokens: GetInt64(usage, "output_tokens"),
                CacheCreationTokens: GetInt64(usage, "cache_creation_input_tokens"),
                CacheReadTokens: GetInt64(usage, "cache_read_input_tokens"));
        }
    }

    private static string? GetString(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

    private static long GetInt64(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out var v) ? v : 0;
}
