using System.Text.Json;
using System.Text.Json.Serialization;

namespace ClaudeLens.Core;

/// <summary>User settings persisted as JSON. Token budgets of 0 disable the corresponding limit indicator.</summary>
public sealed class AppSettings
{
    public long FiveHourTokenBudget { get; set; }
    public long WeeklyTokenBudget { get; set; }
    public string? ClaudeDirectoryOverride { get; set; }
    public string? PricingOverridePath { get; set; }

    public static string DefaultDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ClaudeLens");

    public static string DefaultPath => Path.Combine(DefaultDirectory, "settings.json");

    public static AppSettings Load(string? path = null)
    {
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
