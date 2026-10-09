using System.Globalization;
using System.Text.Json;

namespace ClaudeMirror.Core;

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
            var branch = GetString(root, "gitBranch");
            // One API response is written as several lines (one per content block), each with its
            // own uuid but the same message id + request id and a copy of the usage block.
            var messageId = GetString(msg, "id");
            var responseId = string.IsNullOrEmpty(messageId) ? null : messageId + ":" + GetString(root, "requestId");
            var toolCalls = 0;
            if (msg.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
                foreach (var block in content.EnumerateArray())
                    if (block.ValueKind == JsonValueKind.Object && GetString(block, "type") == "tool_use") toolCalls++;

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
                CacheReadTokens: GetInt64(usage, "cache_read_input_tokens"),
                GitBranch: string.IsNullOrEmpty(branch) || branch == "HEAD" ? null : branch,
                ToolCalls: toolCalls,
                ResponseId: responseId);
        }
    }

    /// <summary>
    /// Session title from an <c>ai-title</c> line (Claude Code's generated title) or a
    /// <c>custom-title</c> line (set by the user, which wins). Null for any other line.
    /// </summary>
    public static (string SessionId, string Title, bool IsCustom)? ParseTitle(string line)
    {
        var isCustom = line.Contains("\"custom-title\"", StringComparison.Ordinal);
        if (!isCustom && !line.Contains("\"ai-title\"", StringComparison.Ordinal)) return null;
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            var type = GetString(root, "type");
            var title = type switch
            {
                "custom-title" => GetString(root, "customTitle"),
                "ai-title" => GetString(root, "aiTitle"),
                _ => null,
            };
            var sessionId = GetString(root, "sessionId");
            if (string.IsNullOrWhiteSpace(title) || string.IsNullOrEmpty(sessionId)) return null;
            return (sessionId, title.Trim(), type == "custom-title");
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? GetString(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

    private static long GetInt64(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out var v) ? v : 0;
}
