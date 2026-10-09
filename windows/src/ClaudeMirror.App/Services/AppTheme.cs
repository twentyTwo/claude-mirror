using ClaudeMirror.App.ViewModels;
using ClaudeMirror.Core;
using LiveChartsCore;
using LiveChartsCore.SkiaSharpView;
using LiveChartsCore.SkiaSharpView.Painting;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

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
/// The app's current light/dark state. XAML follows the window's RequestedTheme on its own; this carries
/// the same choice to the code-built pieces (chart paints, status brushes) and tells them when it flips.
/// </summary>
public static class AppTheme
{
    private static bool? _isDark;

    public static bool IsDark => _isDark ?? false;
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

    public static void Apply(bool dark)
    {
        if (_isDark == dark) return;
        _isDark = dark;
        Chart = ChartPalette.ForTheme(dark);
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
