using System.Text.Json;

namespace ClaudeMirror.Core;

/// <summary>
/// Discovers and loads Claude Code transcript files from
/// <c>~/.claude/projects/&lt;encoded-cwd&gt;/**/*.jsonl</c>, de-duplicating on
/// (sessionId, uuid) and merging the per-content-block lines of one API response
/// (same message id + request id) into a single record.
/// </summary>
public sealed class TranscriptLoader
{
    public static string DefaultClaudeDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");

    /// <summary>Number of lines skipped for being malformed or unparseable on the last load.</summary>
    public int SkippedLines { get; private set; }

    /// <summary>Number of records dropped as duplicates on the last load.</summary>
    public int DuplicateRecords { get; private set; }

    /// <summary>Session titles (sessionId → title) found on the last load.</summary>
    public IReadOnlyDictionary<string, string> SessionTitles => _titles;

    private readonly Dictionary<string, string> _titles = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<UsageRecord> LoadAll(string claudeDirectory)
    {
        SkippedLines = 0;
        DuplicateRecords = 0;
        _titles.Clear();
        var customTitles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var projectsDir = Path.Combine(claudeDirectory, "projects");
        if (!Directory.Exists(projectsDir)) return Array.Empty<UsageRecord>();

        var records = new List<UsageRecord>();
        var seen = new HashSet<(string SessionId, string Uuid)>();
        var byResponse = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (var projectDir in Directory.EnumerateDirectories(projectsDir))
        {
            var folderName = Path.GetFileName(projectDir);
            // Subagent transcripts live in <session>/subagents/*.jsonl and are billed like any other turn.
            foreach (var file in Directory.EnumerateFiles(projectDir, "*.jsonl", SearchOption.AllDirectories))
            {
                foreach (var line in File.ReadLines(file))
                {
                    var record = TranscriptParser.ParseLine(line, folderName);
                    if (record is null)
                    {
                        // Titles are rewritten as a session evolves: keep the latest, a user-set one beats generated ones.
                        if (TranscriptParser.ParseTitle(line) is { } t)
                        {
                            if (t.IsCustom) customTitles.Add(t.SessionId);
                            if (t.IsCustom || !customTitles.Contains(t.SessionId)) _titles[t.SessionId] = t.Title;
                        }
                        else SkippedLines++;
                        continue;
                    }

                    if (!string.IsNullOrEmpty(record.Uuid) &&
                        seen.Add((record.SessionId, record.Uuid)) is false)
                    {
                        DuplicateRecords++;
                        continue;
                    }

                    // Further lines of an already-seen API response: fold them into the first one.
                    // Usage is repeated on each line, but the final output count may only appear on the last.
                    if (record.ResponseId is { } rid)
                    {
                        if (byResponse.TryGetValue(rid, out var idx))
                        {
                            var first = records[idx];
                            records[idx] = first with
                            {
                                InputTokens = Math.Max(first.InputTokens, record.InputTokens),
                                OutputTokens = Math.Max(first.OutputTokens, record.OutputTokens),
                                CacheCreationTokens = Math.Max(first.CacheCreationTokens, record.CacheCreationTokens),
                                CacheReadTokens = Math.Max(first.CacheReadTokens, record.CacheReadTokens),
                                ToolCalls = first.ToolCalls + record.ToolCalls,
                            };
                            DuplicateRecords++;
                            continue;
                        }
                        byResponse[rid] = records.Count;
                    }
                    records.Add(record);
                }
            }
        }

        return records;
    }

    /// <summary>
    /// Best-effort decoding of an encoded project folder name, e.g.
    /// <c>d--Repositories-my-app</c> → <c>D:\Repositories\my-app</c>. Ambiguous
    /// when a real segment contains '-', so records' <c>cwd</c> is preferred.
    /// </summary>
    public static string DecodeProjectFolder(string folderName)
    {
        if (folderName.Length > 3 && folderName[1] == '-' && folderName[2] == '-')
        {
            var drive = char.ToUpperInvariant(folderName[0]);
            var rest = folderName[3..].Replace('-', Path.DirectorySeparatorChar);
            return drive + ":\\" + rest;
        }
        return folderName.Replace('-', Path.DirectorySeparatorChar);
    }

    /// <summary>Friendly short name for a project path (last path segment).</summary>
    public static string FriendlyName(string fullPath)
    {
        var trimmed = fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var idx = Math.Max(trimmed.LastIndexOf(Path.DirectorySeparatorChar), trimmed.LastIndexOf(Path.AltDirectorySeparatorChar));
        return idx >= 0 && idx < trimmed.Length - 1 ? trimmed[(idx + 1)..] : trimmed;
    }
}
