import Foundation

/// Parses one JSONL transcript line into a `UsageRecord`.
/// Tolerant by design (see docs/data-format.md): lines that are not assistant messages
/// with a usage block, or that fail to parse, yield nil.
public enum TranscriptParser {
    public static func parseLine(_ line: String, projectFolder: String) -> UsageRecord? {
        guard !line.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty else { return nil }
        return parse(JSON.parse(line), projectFolder: projectFolder)
    }

    static func parse(_ value: Any?, projectFolder: String) -> UsageRecord? {
        guard let root = JSON.object(value),
              JSON.string(root["type"]) == "assistant",
              let msg = JSON.object(root["message"]),
              let usage = JSON.object(msg["usage"]),
              let tsText = JSON.string(root["timestamp"]),
              let ts = ISODate.parse(tsText) else { return nil }

        let branch = JSON.string(root["gitBranch"])
        // One API response is written as several lines (one per content block), each with its
        // own uuid but the same message id + request id and a copy of the usage block.
        let messageId = JSON.string(msg["id"])
        let responseId = (messageId?.isEmpty ?? true) ? nil : messageId! + ":" + (JSON.string(root["requestId"]) ?? "")
        var toolCalls = 0
        for block in JSON.array(msg["content"]) ?? [] where JSON.string(JSON.object(block)?["type"]) == "tool_use" {
            toolCalls += 1
        }

        return UsageRecord(
            timestamp: ts,
            sessionId: JSON.string(root["sessionId"]) ?? "",
            uuid: JSON.string(root["uuid"]) ?? "",
            sessionCwd: JSON.string(root["cwd"]),
            projectFolder: projectFolder,
            model: JSON.string(msg["model"]) ?? "unknown",
            inputTokens: JSON.int(usage["input_tokens"]) ?? 0,
            outputTokens: JSON.int(usage["output_tokens"]) ?? 0,
            cacheCreationTokens: JSON.int(usage["cache_creation_input_tokens"]) ?? 0,
            cacheReadTokens: JSON.int(usage["cache_read_input_tokens"]) ?? 0,
            gitBranch: (branch?.isEmpty ?? true) || branch == "HEAD" ? nil : branch,
            toolCalls: toolCalls,
            responseId: responseId)
    }

    public struct Title: Equatable {
        public var sessionId: String
        public var title: String
        public var isCustom: Bool
    }

    /// Session title from an `ai-title` line (Claude Code's generated title) or a `custom-title`
    /// line (set by the user, which wins). Nil for any other line.
    public static func parseTitle(_ line: String) -> Title? {
        guard line.contains("\"custom-title\"") || line.contains("\"ai-title\"") else { return nil }
        return title(from: JSON.parse(line))
    }

    static func title(from value: Any?) -> Title? {
        guard let root = JSON.object(value) else { return nil }
        let type = JSON.string(root["type"])
        let title: String?
        switch type {
        case "custom-title": title = JSON.string(root["customTitle"])
        case "ai-title": title = JSON.string(root["aiTitle"])
        default: title = nil
        }
        let trimmed = title?.trimmingCharacters(in: .whitespacesAndNewlines) ?? ""
        guard !trimmed.isEmpty, let sessionId = JSON.string(root["sessionId"]), !sessionId.isEmpty else { return nil }
        return Title(sessionId: sessionId, title: trimmed, isCustom: type == "custom-title")
    }
}

/// Discovers and loads Claude Code transcript files from `~/.claude/projects/<encoded-cwd>/**/*.jsonl`,
/// de-duplicating on (sessionId, uuid) and merging the per-content-block lines of one API response
/// (same message id + request id) into a single record.
public final class TranscriptLoader {
    public static var defaultClaudeDirectory: String {
        (Paths.home as NSString).appendingPathComponent(".claude")
    }

    /// Number of lines skipped for being malformed or unparseable on the last load.
    public private(set) var skippedLines = 0
    /// Number of records dropped as duplicates on the last load.
    public private(set) var duplicateRecords = 0
    /// Session titles (lowercased sessionId → title) found on the last load.
    public private(set) var sessionTitles: [String: String] = [:]

    public init() {}

    private static let assistantMarker = Array("\"assistant\"".utf8)
    private static let aiTitleMarker = Array("\"ai-title\"".utf8)
    private static let customTitleMarker = Array("\"custom-title\"".utf8)

    public func loadAll(claudeDirectory: String) -> [UsageRecord] {
        skippedLines = 0
        duplicateRecords = 0
        sessionTitles = [:]
        var customTitles = Set<String>()

        let fm = FileManager.default
        let projectsDir = (claudeDirectory as NSString).appendingPathComponent("projects")
        var isDir: ObjCBool = false
        guard fm.fileExists(atPath: projectsDir, isDirectory: &isDir), isDir.boolValue else { return [] }

        var records: [UsageRecord] = []
        var seen = Set<String>()
        var byResponse: [String: Int] = [:]

        let projectDirs = ((try? fm.contentsOfDirectory(atPath: projectsDir)) ?? []).sorted()
        for folderName in projectDirs {
            let projectDir = (projectsDir as NSString).appendingPathComponent(folderName)
            guard fm.fileExists(atPath: projectDir, isDirectory: &isDir), isDir.boolValue else { continue }
            // Subagent transcripts live in <session>/subagents/*.jsonl and are billed like any other turn.
            for file in Self.jsonlFiles(under: projectDir) {
                guard let data = fm.contents(atPath: file) else { continue }
                for line in Self.lines(of: data) {
                    let isAssistant = Self.contains(line, Self.assistantMarker)
                    let mayBeTitle = !isAssistant
                        && (Self.contains(line, Self.aiTitleMarker) || Self.contains(line, Self.customTitleMarker))
                    let parsed = (isAssistant || mayBeTitle) ? JSON.parse(Data(line)) : nil
                    guard let record = isAssistant ? TranscriptParser.parse(parsed, projectFolder: folderName) : nil else {
                        // Titles are rewritten as a session evolves: keep the latest, a user-set one beats generated ones.
                        if let t = TranscriptParser.title(from: parsed) {
                            let key = t.sessionId.lowercased()
                            if t.isCustom { customTitles.insert(key) }
                            if t.isCustom || !customTitles.contains(key) { sessionTitles[key] = t.title }
                        } else {
                            skippedLines += 1
                        }
                        continue
                    }

                    if !record.uuid.isEmpty, !seen.insert(record.sessionId + "\u{1}" + record.uuid).inserted {
                        duplicateRecords += 1
                        continue
                    }

                    // Further lines of an already-seen API response: fold them into the first one.
                    // Usage is repeated on each line, but the final output count may only appear on the last.
                    if let rid = record.responseId {
                        if let idx = byResponse[rid] {
                            var first = records[idx]
                            first.inputTokens = max(first.inputTokens, record.inputTokens)
                            first.outputTokens = max(first.outputTokens, record.outputTokens)
                            first.cacheCreationTokens = max(first.cacheCreationTokens, record.cacheCreationTokens)
                            first.cacheReadTokens = max(first.cacheReadTokens, record.cacheReadTokens)
                            first.toolCalls += record.toolCalls
                            records[idx] = first
                            duplicateRecords += 1
                            continue
                        }
                        byResponse[rid] = records.count
                    }
                    records.append(record)
                }
            }
        }
        return records
    }

    public func title(forSession sessionId: String) -> String? { sessionTitles[sessionId.lowercased()] }

    private static func jsonlFiles(under dir: String) -> [String] {
        guard let e = FileManager.default.enumerator(atPath: dir) else { return [] }
        var files: [String] = []
        while let rel = e.nextObject() as? String {
            if rel.hasSuffix(".jsonl") { files.append((dir as NSString).appendingPathComponent(rel)) }
        }
        return files.sorted()
    }

    /// Lines without their terminator ("\n" or "\r\n"); a final newline does not start an empty line.
    private static func lines(of data: Data) -> [ArraySlice<UInt8>] {
        let bytes = [UInt8](data)
        var result = bytes.split(separator: 10, omittingEmptySubsequences: false)
        if result.last?.isEmpty == true { result.removeLast() }
        return result.map { $0.last == 13 ? $0.dropLast() : $0 }
    }

    private static func contains(_ haystack: ArraySlice<UInt8>, _ needle: [UInt8]) -> Bool {
        guard haystack.count >= needle.count, let first = needle.first else { return false }
        var i = haystack.startIndex
        let end = haystack.endIndex - needle.count
        while i <= end {
            if haystack[i] == first {
                var j = 1
                while j < needle.count && haystack[i + j] == needle[j] { j += 1 }
                if j == needle.count { return true }
            }
            i += 1
        }
        return false
    }

    /// Best-effort decoding of an encoded project folder name, e.g. `-Users-me-my-app` → `/Users/me/my/app`
    /// or `d--Repositories-my-app` → `D:\Repositories\my\app`. Ambiguous when a real segment contains '-',
    /// so records' `cwd` is preferred.
    public static func decodeProjectFolder(_ folderName: String) -> String {
        let chars = Array(folderName)
        if chars.count > 3 && chars[1] == "-" && chars[2] == "-" {
            let drive = String(chars[0]).uppercased()
            let rest = String(chars[3...]).replacingOccurrences(of: "-", with: "\\")
            return drive + ":\\" + rest
        }
        return folderName.replacingOccurrences(of: "-", with: "/")
    }

    /// Friendly short name for a project path (last path segment); handles both / and \ separators.
    public static func friendlyName(_ fullPath: String) -> String {
        var trimmed = fullPath
        while let last = trimmed.last, last == "/" || last == "\\" { trimmed.removeLast() }
        if let idx = trimmed.lastIndex(where: { $0 == "/" || $0 == "\\" }) {
            let next = trimmed.index(after: idx)
            return next < trimmed.endIndex ? String(trimmed[next...]) : trimmed
        }
        return trimmed
    }
}
