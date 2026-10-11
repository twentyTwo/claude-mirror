using System.Text.Json;
using System.Text.Json.Serialization;

namespace ClaudeMirror.Core;

/// <summary>Light/dark choice for the app window; System follows the Windows app mode.</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum AppThemePreference { System = 0, Light = 1, Dark = 2 }

/// <summary>An accent plus a matched set of chart colors; Default uses the Windows accent.</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum AppColorTheme { Default = 0, Claude, Ocean, Forest, Twilight, Rose }

/// <summary>User settings persisted as JSON. Token budgets of 0 disable the corresponding limit indicator.</summary>
public sealed class AppSettings
{
    public long FiveHourTokenBudget { get; set; }
    public long WeeklyTokenBudget { get; set; }
    public string? ClaudeDirectoryOverride { get; set; }
    public string? PricingOverridePath { get; set; }
    /// <summary>Subscription plan, chosen on the Insights page (not stored by Claude Code locally).</summary>
    public SubscriptionPlan Plan { get; set; }
    /// <summary>Model alias passed to `claude -p --model` for personalized insights.</summary>
    public string InsightsModel { get; set; } = "sonnet";
    /// <summary>Explicit path to the claude executable when it is not on PATH.</summary>
    public string? ClaudeCliPath { get; set; }
    public AppThemePreference Theme { get; set; }
    public AppColorTheme ColorTheme { get; set; }

    public static string DefaultDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ClaudeMirror");

    public static string DefaultPath => Path.Combine(DefaultDirectory, "settings.json");

    /// <summary>Settings folders used under earlier names (Claude Miro, Claude Lens), newest first.</summary>
    private static readonly string[] LegacyDirectories =
    [
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ClaudeMiro"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ClaudeLens"),
    ];

    /// <summary>One-time copy of the pre-rename settings folder so existing users keep their settings and cache.</summary>
    private static void MigrateLegacyDirectory()
    {
        if (Directory.Exists(DefaultDirectory)) return;
        var legacy = LegacyDirectories.FirstOrDefault(Directory.Exists);
        if (legacy is null) return;
        try
        {
            Directory.CreateDirectory(DefaultDirectory);
            foreach (var file in Directory.GetFiles(legacy))
                File.Copy(file, Path.Combine(DefaultDirectory, Path.GetFileName(file)));
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public static AppSettings Load(string? path = null)
    {
        if (path is null) MigrateLegacyDirectory();
        path ??= DefaultPath;
        if (!File.Exists(path)) return new AppSettings();
        try
        {
            return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path)) ?? new AppSettings();
        }
        catch (JsonException)
        {
            return new AppSettings();
        }
    }

    public void Save(string? path = null)
    {
        path ??= DefaultPath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(this, new JsonSerializerOptions
        {
            WriteIndented = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        }));
    }
}
