import Foundation

/// Light/dark choice for the app; System follows macOS.
public enum AppThemePreference: String, CaseIterable, Codable, Sendable {
    case system = "System", light = "Light", dark = "Dark"
}

/// An accent plus a matched set of chart colors; Default uses the macOS accent color.
public enum AppColorTheme: String, CaseIterable, Codable, Sendable {
    case `default` = "Default", claude = "Claude", ocean = "Ocean", forest = "Forest", twilight = "Twilight", rose = "Rose"
}

public enum SubscriptionPlan: String, CaseIterable, Codable, Sendable {
    case unknown = "Unknown", pro = "Pro", max5x = "Max5x", max20x = "Max20x"
}

public enum Plans {
    public static func monthlyUsd(_ plan: SubscriptionPlan) -> Double? {
        switch plan {
        case .pro: return 20
        case .max5x: return 100
        case .max20x: return 200
        case .unknown: return nil
        }
    }

    public static func label(_ plan: SubscriptionPlan) -> String {
        switch plan {
        case .pro: return "Pro"
        case .max5x: return "Max 5x"
        case .max20x: return "Max 20x"
        case .unknown: return "unknown"
        }
    }
}

/// User settings persisted as JSON, with the same keys as the Windows app's settings.json.
/// Token budgets of 0 disable the corresponding limit indicator.
public struct AppSettings: Codable, Equatable, Sendable {
    public var fiveHourTokenBudget: Int = 0
    public var weeklyTokenBudget: Int = 0
    public var claudeDirectoryOverride: String?
    public var pricingOverridePath: String?
    /// Subscription plan, chosen on the Insights page (not stored by Claude Code locally).
    public var plan: SubscriptionPlan = .unknown
    /// Model alias passed to `claude -p --model` for personalized insights.
    public var insightsModel: String = "sonnet"
    /// Explicit path to the claude executable when it is not found automatically.
    public var claudeCliPath: String?
    public var theme: AppThemePreference = .system
    public var colorTheme: AppColorTheme = .default

    public init() {}

    enum CodingKeys: String, CodingKey {
        case fiveHourTokenBudget = "FiveHourTokenBudget"
        case weeklyTokenBudget = "WeeklyTokenBudget"
        case claudeDirectoryOverride = "ClaudeDirectoryOverride"
        case pricingOverridePath = "PricingOverridePath"
        case plan = "Plan"
        case insightsModel = "InsightsModel"
        case claudeCliPath = "ClaudeCliPath"
        case theme = "Theme"
        case colorTheme = "ColorTheme"
    }

    /// Tolerant: missing or unrecognized values keep their defaults.
    public init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        fiveHourTokenBudget = (try? c.decode(Int.self, forKey: .fiveHourTokenBudget)) ?? 0
        weeklyTokenBudget = (try? c.decode(Int.self, forKey: .weeklyTokenBudget)) ?? 0
        claudeDirectoryOverride = try? c.decode(String.self, forKey: .claudeDirectoryOverride)
        pricingOverridePath = try? c.decode(String.self, forKey: .pricingOverridePath)
        plan = (try? c.decode(SubscriptionPlan.self, forKey: .plan)) ?? .unknown
        insightsModel = (try? c.decode(String.self, forKey: .insightsModel)) ?? "sonnet"
        claudeCliPath = try? c.decode(String.self, forKey: .claudeCliPath)
        theme = (try? c.decode(AppThemePreference.self, forKey: .theme)) ?? .system
        colorTheme = (try? c.decode(AppColorTheme.self, forKey: .colorTheme)) ?? .default
    }

    public func encode(to encoder: Encoder) throws {
        var c = encoder.container(keyedBy: CodingKeys.self)
        try c.encode(fiveHourTokenBudget, forKey: .fiveHourTokenBudget)
        try c.encode(weeklyTokenBudget, forKey: .weeklyTokenBudget)
        try c.encodeIfPresent(claudeDirectoryOverride, forKey: .claudeDirectoryOverride)
        try c.encodeIfPresent(pricingOverridePath, forKey: .pricingOverridePath)
        try c.encode(plan, forKey: .plan)
        try c.encode(insightsModel, forKey: .insightsModel)
        try c.encodeIfPresent(claudeCliPath, forKey: .claudeCliPath)
        try c.encode(theme, forKey: .theme)
        try c.encode(colorTheme, forKey: .colorTheme)
    }

    /// `~/Library/Application Support/ClaudeMirror` (XDG-style `~/.local/share/ClaudeMirror` elsewhere).
    public static var defaultDirectory: String {
        #if os(macOS)
        let base = (Paths.home as NSString).appendingPathComponent("Library/Application Support")
        #else
        let base = (Paths.home as NSString).appendingPathComponent(".local/share")
        #endif
        return (base as NSString).appendingPathComponent("ClaudeMirror")
    }

    public static var defaultPath: String { (defaultDirectory as NSString).appendingPathComponent("settings.json") }

    public static func load(path: String? = nil) -> AppSettings {
        guard let data = FileManager.default.contents(atPath: path ?? defaultPath),
              let settings = try? JSONDecoder().decode(AppSettings.self, from: data) else { return AppSettings() }
        return settings
    }

    public func save(path: String? = nil) {
        let path = path ?? Self.defaultPath
        let encoder = JSONEncoder()
        encoder.outputFormatting = [.prettyPrinted, .sortedKeys]
        guard let data = try? encoder.encode(self) else { return }
        try? FileManager.default.createDirectory(atPath: (path as NSString).deletingLastPathComponent, withIntermediateDirectories: true)
        try? data.write(to: URL(fileURLWithPath: path), options: .atomic)
    }
}
