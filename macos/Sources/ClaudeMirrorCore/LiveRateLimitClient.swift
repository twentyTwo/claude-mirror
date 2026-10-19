import Foundation
#if canImport(FoundationNetworking)
import FoundationNetworking
#endif
#if canImport(Security)
import Security
#endif

/// Where Claude Code keeps its OAuth tokens: `~/.claude/.credentials.json`, or on macOS the login
/// keychain item "Claude Code-credentials". Both hold the same JSON (`{"claudeAiOauth": {…}}`).
public protocol CredentialsStore {
    func read() -> Data?
    func write(_ data: Data) -> Bool
}

public struct FileCredentialsStore: CredentialsStore {
    public let path: String

    public init(claudeDirectory: String) {
        path = (claudeDirectory as NSString).appendingPathComponent(".credentials.json")
    }

    public func read() -> Data? { FileManager.default.contents(atPath: path) }

    public func write(_ data: Data) -> Bool { (try? data.write(to: URL(fileURLWithPath: path), options: .atomic)) != nil }
}

#if canImport(Security)
/// Claude Code's keychain item on macOS. macOS asks the user once before letting another app read it.
public struct KeychainCredentialsStore: CredentialsStore {
    public static let service = "Claude Code-credentials"

    public init() {}

    private var query: [String: Any] {
        [kSecClass as String: kSecClassGenericPassword, kSecAttrService as String: Self.service]
    }

    public func read() -> Data? {
        var q = query
        q[kSecReturnData as String] = true
        q[kSecMatchLimit as String] = kSecMatchLimitOne
        var result: AnyObject?
        guard SecItemCopyMatching(q as CFDictionary, &result) == errSecSuccess else { return nil }
        return result as? Data
    }

    public func write(_ data: Data) -> Bool {
        SecItemUpdate(query as CFDictionary, [kSecValueData as String: data] as CFDictionary) == errSecSuccess
    }
}
#endif

/// Fetches the live 5-hour / weekly rate limits from Anthropic's OAuth usage endpoint — the same
/// numbers Claude Code's /usage shows — reusing the credentials Claude Code already stores.
/// No separate login or API key. Returns nil (never throws) when not signed in, rate-limited,
/// or on any failure; callers fall back to the local cache.
public final class LiveRateLimitClient: @unchecked Sendable {
    private static let usageURL = URL(string: "https://api.anthropic.com/api/oauth/usage")!
    private static let tokenURL = URL(string: "https://console.anthropic.com/v1/oauth/token")!
    private static let betaHeader = "oauth-2025-04-20"

    private let stores: [CredentialsStore]
    private let lock = NSLock()
    private var cooldownUntil = Date.distantPast

    public init(claudeDirectory: String) {
        var stores: [CredentialsStore] = [FileCredentialsStore(claudeDirectory: claudeDirectory)]
        #if canImport(Security)
        stores.append(KeychainCredentialsStore())
        #endif
        self.stores = stores
    }

    public init(stores: [CredentialsStore]) {
        self.stores = stores
    }

    struct OAuthTokens {
        var accessToken: String
        var refreshToken: String
        var expiresAtMs: Int
        var store: CredentialsStore

        var isExpired: Bool { Int(Date().timeIntervalSince1970 * 1000) >= expiresAtMs - 60_000 }
    }

    public func fetch() async -> RateLimitInfo? {
        if lock.locked({ Date() < cooldownUntil }) { return nil }
        guard var creds = loadCredentials() else { return nil }

        if creds.isExpired {
            // Claude Code rotates the token itself — re-read before refreshing.
            if let fresh = loadCredentials(), !fresh.isExpired {
                creds = fresh
            } else {
                guard let refreshed = await refresh(creds) else { return nil }
                creds = refreshed
            }
        }

        var (status, body) = await getUsage(creds.accessToken)
        if status == 401, let refreshed = await refresh(creds) {
            (status, body) = await getUsage(refreshed.accessToken)
        }
        if status == 403 && body.contains("Request not allowed") {
            // Anthropic's edge fingerprints the TLS handshake; fall back to curl when this one is rejected.
            (status, body) = getUsageViaCurl(creds.accessToken)
        }
        if status == 429 {
            lock.locked { cooldownUntil = Date().addingTimeInterval(60) }
            return nil
        }
        guard status == 200 else { return nil }
        return RateLimitReader.parseUtilization(json: body, fetchedAt: Date())
    }

    private func loadCredentials() -> OAuthTokens? {
        for store in stores {
            guard let data = store.read(),
                  let root = JSON.object(JSON.parse(data)),
                  let oauth = JSON.object(root["claudeAiOauth"]),
                  let access = JSON.string(oauth["accessToken"]), !access.isEmpty,
                  let refresh = JSON.string(oauth["refreshToken"]), !refresh.isEmpty else { continue }
            return OAuthTokens(accessToken: access, refreshToken: refresh, expiresAtMs: JSON.int(oauth["expiresAt"]) ?? 0, store: store)
        }
        return nil
    }

    /// Exchanges the refresh token and writes the new access token back where it came from, keeping all other content.
    private func refresh(_ creds: OAuthTokens) async -> OAuthTokens? {
        var request = URLRequest(url: Self.tokenURL, timeoutInterval: 10)
        request.httpMethod = "POST"
        request.setValue("application/json", forHTTPHeaderField: "Content-Type")
        request.httpBody = try? JSONSerialization.data(withJSONObject: ["refresh_token": creds.refreshToken, "grant_type": "refresh_token"])
        let (status, data) = await send(request)
        guard (200..<300).contains(status),
              let json = JSON.object(JSON.parse(data)),
              let access = JSON.string(json["access_token"]), !access.isEmpty,
              let expiresIn = JSON.double(json["expires_in"]) else { return nil }

        var updated = creds
        updated.accessToken = access
        updated.expiresAtMs = Int(Date().timeIntervalSince1970 * 1000 + expiresIn * 1000)

        // Losing the write-back only costs a refresh next time.
        if let data = creds.store.read(), var root = JSON.object(JSON.parse(data)), var oauth = JSON.object(root["claudeAiOauth"]) {
            oauth["accessToken"] = updated.accessToken
            oauth["expiresAt"] = updated.expiresAtMs
            root["claudeAiOauth"] = oauth
            if let out = try? JSONSerialization.data(withJSONObject: root, options: [.prettyPrinted]) {
                _ = creds.store.write(out)
            }
        }
        return updated
    }

    private func getUsage(_ accessToken: String) async -> (Int, String) {
        var request = URLRequest(url: Self.usageURL, timeoutInterval: 10)
        request.setValue("Bearer \(accessToken)", forHTTPHeaderField: "Authorization")
        request.setValue(Self.betaHeader, forHTTPHeaderField: "anthropic-beta")
        let (status, data) = await send(request)
        return (status, String(decoding: data, as: UTF8.self))
    }

    private func send(_ request: URLRequest) async -> (Int, Data) {
        await withCheckedContinuation { continuation in
            URLSession.shared.dataTask(with: request) { data, response, _ in
                continuation.resume(returning: ((response as? HTTPURLResponse)?.statusCode ?? 0, data ?? Data()))
            }.resume()
        }
    }

    private func getUsageViaCurl(_ accessToken: String) -> (Int, String) {
        let process = Process()
        process.executableURL = URL(fileURLWithPath: "/usr/bin/curl")
        process.arguments = ["-s", "-m", "10", "-w", "\n%{http_code}", Self.usageURL.absoluteString,
                             "-H", "Authorization: Bearer \(accessToken)",
                             "-H", "anthropic-beta: \(Self.betaHeader)", "-H", "Content-Type: application/json"]
        let out = Pipe()
        process.standardOutput = out
        process.standardError = FileHandle.nullDevice
        do { try process.run() } catch { return (0, "") }
        let data = out.fileHandleForReading.readDataToEndOfFile()
        process.waitUntilExit()
        let text = String(decoding: data, as: UTF8.self)
        guard let newline = text.lastIndex(of: "\n") else { return (0, "") }
        let status = Int(text[text.index(after: newline)...].trimmingCharacters(in: .whitespacesAndNewlines)) ?? 0
        return (status, String(text[..<newline]))
    }
}
