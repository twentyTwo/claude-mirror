using ClaudeMirror.App.ViewModels;
using ClaudeMirror.Core;
using LiveChartsCore;
using LiveChartsCore.SkiaSharpView;
using LiveChartsCore.SkiaSharpView.Painting;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI.ViewManagement;

namespace ClaudeMirror.App.Services;

/// <summary>
/// One status hue in three strengths: <see cref="Solid"/> for bars and underlines, <see cref="Tint"/> for a
/// pill background over a card, and <see cref="Text"/> for the label on that tint (4.5:1 or better on it).
/// </summary>
public sealed record StatusColors(SolidColorBrush Solid, SolidColorBrush Tint, SolidColorBrush Text);

/// <summary>Limit states (green/amber/red) plus the neutral info and unknown badges, per theme.</summary>
public sealed record StatusPalette(StatusColors Ok, StatusColors Warning, StatusColors High, StatusColors Info, StatusColors Unknown)
{
    public static StatusPalette ForTheme(bool dark) => dark
        ? new(Make(0x4CC38A, 0x6FD8A4, dark), Make(0xF5A623, 0xFFC35C, dark), Make(0xFF6B5E, 0xFF9A90, dark),
              Make(0x5AA9F5, 0x8CC4FF, dark), Make(0x8A8A8A, 0xCFCFCF, dark))
        : new(Make(0x1B7F4D, 0x0E6B3C, dark), Make(0xB48200, 0x7A5200, dark), Make(0xC42B1C, 0xA3221A, dark),
              Make(0x2B6CB0, 0x1D5694, dark), Make(0x6E6E6E, 0x454545, dark));

    public StatusColors For(UsagePressureState state) => state switch
    {
        UsagePressureState.High => High,
        UsagePressureState.Warning => Warning,
        UsagePressureState.Ok => Ok,
        _ => Unknown,
    };

    public StatusColors For(InsightImpact impact) => impact switch
    {
        InsightImpact.High => High,
        InsightImpact.Medium => Warning,
        InsightImpact.Low => Info,
        _ => Unknown,
    };

    // Dark surfaces need a stronger tint than light ones for the pill to read as a shape.
    private static StatusColors Make(uint solid, uint text, bool dark) =>
        new(Brush(solid, 0xFF), Brush(solid, dark ? (byte)0x38 : (byte)0x29), Brush(text, 0xFF));

    private static SolidColorBrush Brush(uint rgb, byte alpha) =>
        new(Microsoft.UI.ColorHelper.FromArgb(alpha, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
}

/// <summary>
/// A color theme's accent as the seven shades WinUI builds its accent brushes from: the light theme fills
/// with <see cref="Dark1"/> under white text, the dark theme with <see cref="Light2"/> under black text.
/// </summary>
public sealed record AccentPalette(uint Base, uint Light1, uint Light2, uint Light3, uint Dark1, uint Dark2, uint Dark3)
{
    public static AccentPalette For(AppColorTheme theme) => theme switch
    {
        AppColorTheme.Claude => new(0xD97757, 0xE48B6C, 0xF0A58A, 0xF8C4B0, 0xB5573A, 0x944228, 0x6E2E1A),
        AppColorTheme.Ocean => new(0x2A78D6, 0x4F92E3, 0x7DB2F0, 0xA9CDF7, 0x1F62B5, 0x174C8F, 0x103766),
        AppColorTheme.Forest => new(0x0E8A82, 0x1FA79D, 0x4FC4BA, 0x8CDDD5, 0x0B736C, 0x085A55, 0x05423E),
        AppColorTheme.Twilight => new(0x7646E0, 0x8E66E8, 0xAB8DF0, 0xC9B6F7, 0x5F33C2, 0x4A2699, 0x351A70),
        AppColorTheme.Rose => new(0xC23A80, 0xD45A97, 0xE586B4, 0xF2B3D0, 0xA32C69, 0x80204F, 0x5C1638),
        _ => FromWindows(),
    };

    /// <summary>The accent the user picked in Windows, which is what Default shows.</summary>
    private static AccentPalette FromWindows()
    {
        var ui = new UISettings();
        return new(Rgb(UIColorType.Accent), Rgb(UIColorType.AccentLight1), Rgb(UIColorType.AccentLight2), Rgb(UIColorType.AccentLight3),
                   Rgb(UIColorType.AccentDark1), Rgb(UIColorType.AccentDark2), Rgb(UIColorType.AccentDark3));

        uint Rgb(UIColorType type)
        {
            var c = ui.GetColorValue(type);
            return (uint)(c.R << 16 | c.G << 8 | c.B);
        }
    }

    public static Windows.UI.Color ToColor(uint rgb) =>
        Microsoft.UI.ColorHelper.FromArgb(0xFF, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
}

/// <summary>
/// A color theme: its accent (see <see cref="AccentPalette.For"/>) plus an order of the eight reference chart
/// slots (blue, orange, aqua, amber, pink, green, violet, red). The first three are the theme's chart colors.
/// Each order was checked with the dataviz validator in both modes: every pair in the first three is
/// distinguishable, and every neighboring pair in the full order is too.
/// </summary>
public sealed record ColorThemeDefinition(AppColorTheme Id, string Name, string Description, int[] ChartSlots);

public static class AppColorThemes
{
    public static IReadOnlyList<ColorThemeDefinition> All { get; } =
    [
        new(AppColorTheme.Default, "Windows default", "your Windows accent with blue, orange and teal charts", [0, 1, 2, 3, 4, 5, 6, 7]),
        new(AppColorTheme.Claude, "Claude", "Claude orange accent with orange, blue and teal charts", [1, 0, 2, 3, 4, 5, 6, 7]),
        new(AppColorTheme.Ocean, "Ocean", "blue accent with blue, teal and amber charts", [0, 2, 3, 4, 5, 7, 6, 1]),
        new(AppColorTheme.Forest, "Forest", "teal accent with teal, amber and violet charts", [2, 3, 6, 1, 0, 4, 5, 7]),
        new(AppColorTheme.Twilight, "Twilight", "violet accent with violet, teal and amber charts", [6, 2, 3, 4, 5, 7, 0, 1]),
        new(AppColorTheme.Rose, "Rose", "rose accent with pink, blue and amber charts", [4, 0, 3, 2, 1, 6, 5, 7]),
    ];

    public static ColorThemeDefinition Get(AppColorTheme id) => All.FirstOrDefault(t => t.Id == id) ?? All[0];
}

/// <summary>
/// The app's current light/dark state and color theme. XAML follows the window's RequestedTheme and the
/// accent resources on its own; this carries the same choices to the code-built pieces (chart paints,
/// status brushes) and tells them when one changes.
/// </summary>
public static class AppTheme
{
    private static bool? _isDark;

    public static bool IsDark => _isDark ?? false;
    public static AppColorTheme ColorTheme { get; private set; }
    public static ChartPalette Chart { get; private set; } = ChartPalette.ForTheme(false);
    public static StatusPalette Status { get; private set; } = StatusPalette.ForTheme(false);

    /// <summary>Raised on the UI thread after the palettes switch.</summary>
    public static event Action? Changed;

    /// <summary>The XAML theme a preference asks for; Default lets Windows decide.</summary>
    public static ElementTheme ToElementTheme(AppThemePreference preference) => preference switch
    {
        AppThemePreference.Light => ElementTheme.Light,
        AppThemePreference.Dark => ElementTheme.Dark,
        _ => ElementTheme.Default,
    };

    /// <summary>
    /// Points the app's accent resources at a color theme. Elements already on screen keep their old
    /// brushes until their theme is re-resolved, which the window does.
    /// </summary>
    /// <remarks>
    /// Default writes the Windows accent rather than clearing the overrides: XAML only re-resolves
    /// these keys at runtime if they were already overridden when the app started.
    /// </remarks>
    public static void ApplyAccent(AppColorTheme theme)
    {
        var resources = Application.Current.Resources;
        var accent = AccentPalette.For(theme);
        resources["SystemAccentColor"] = AccentPalette.ToColor(accent.Base);
        resources["SystemAccentColorLight1"] = AccentPalette.ToColor(accent.Light1);
        resources["SystemAccentColorLight2"] = AccentPalette.ToColor(accent.Light2);
        resources["SystemAccentColorLight3"] = AccentPalette.ToColor(accent.Light3);
        resources["SystemAccentColorDark1"] = AccentPalette.ToColor(accent.Dark1);
        resources["SystemAccentColorDark2"] = AccentPalette.ToColor(accent.Dark2);
        resources["SystemAccentColorDark3"] = AccentPalette.ToColor(accent.Dark3);
    }

    public static void Apply(bool dark, AppColorTheme color)
    {
        if (_isDark == dark && ColorTheme == color) return;
        _isDark = dark;
        ColorTheme = color;
        Chart = ChartPalette.ForTheme(dark, color);
        Status = StatusPalette.ForTheme(dark);

        // Defaults for charts created from now on; live ones are repainted by the window.
        var colors = Chart;
        LiveCharts.Configure(c => c
            .AddDefaultTheme()
            .WithLegendTextSize(12)
            .WithTooltipTextSize(12)
            .WithLegendTextPaint(new SolidColorPaint(colors.Text))
            .WithTooltipTextPaint(new SolidColorPaint(colors.Text))
            .WithTooltipBackgroundPaint(new SolidColorPaint(colors.Surface)));

        Changed?.Invoke();
    }
}
