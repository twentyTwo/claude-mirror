using Xunit;

namespace ClaudeMirror.Core.Tests;

public class AppSettingsTests
{
    [Fact]
    public void ColorThemeSurvivesSaveAndLoad()
    {
        var path = Path.Combine(Path.GetTempPath(), $"claude-mirror-settings-{Guid.NewGuid():N}.json");
        try
        {
            new AppSettings { Theme = AppThemePreference.Dark, ColorTheme = AppColorTheme.Twilight }.Save(path);
            var loaded = AppSettings.Load(path);

            Assert.Equal(AppThemePreference.Dark, loaded.Theme);
            Assert.Equal(AppColorTheme.Twilight, loaded.ColorTheme);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void SettingsSavedBeforeColorThemesLoadAsDefault()
    {
        var path = Path.Combine(Path.GetTempPath(), $"claude-mirror-settings-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(path, """{ "Theme": "Light", "InsightsModel": "sonnet" }""");

            Assert.Equal(AppColorTheme.Default, AppSettings.Load(path).ColorTheme);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
