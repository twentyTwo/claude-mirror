using ClaudeMirror.App.Services;
using ClaudeMirror.App.ViewModels;
using ClaudeMirror.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SkiaSharp;

namespace ClaudeMirror.App.Pages;

/// <summary>One tile in the color theme picker: the theme's accent and its three chart colors, as shown in the current mode.</summary>
public sealed record ColorThemeOption(AppColorTheme Theme, string Name, string Label,
    SolidColorBrush Accent, SolidColorBrush Chart1, SolidColorBrush Chart2, SolidColorBrush Chart3)
{
    // The picker's items are announced by this.
    public override string ToString() => Label;
}

public sealed partial class SettingsPage : Page
{
    private bool _rebuilding;

    public MainViewModel Vm => App.Vm;

    public SettingsPage()
    {
        InitializeComponent();
        ThemeChoice.SelectedIndex = (int)Vm.ThemePreference;
        BuildColorChoices();
        // Light and dark use different shades, so the tiles follow the mode.
        ActualThemeChanged += (_, _) => BuildColorChoices();
        // Without Pro the picker shows the default theme that is actually in use.
        Vm.PropertyChanged += OnVmPropertyChanged;
        Unloaded += (_, _) => Vm.PropertyChanged -= OnVmPropertyChanged;
        VersionText.Text = $"Claude Mirror {typeof(App).Assembly.GetName().Version?.ToString(3)}";
    }

    private void OnVmPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.IsPro)) BuildColorChoices();
    }

    private void OnBuyClick(object sender, RoutedEventArgs e) => ProLockOverlay.OpenCheckout();

    private void BuildColorChoices()
    {
        var dark = ActualTheme == ElementTheme.Dark;
        var options = AppColorThemes.All.Select(t => Option(t, dark)).ToList();
        _rebuilding = true;
        ColorChoice.ItemsSource = options;
        ColorChoice.SelectedItem = options.First(o => o.Theme == Vm.EffectiveColorTheme);
        _rebuilding = false;
    }

    private void OnThemeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ThemeChoice.SelectedItem is RadioButton { Tag: string tag } && Enum.TryParse<AppThemePreference>(tag, out var preference))
            App.MainWindow?.SetThemePreference(preference);
    }

    private void OnColorChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_rebuilding && ColorChoice.SelectedItem is ColorThemeOption option)
            App.MainWindow?.SetColorTheme(option.Theme);
    }

    private static ColorThemeOption Option(ColorThemeDefinition theme, bool dark)
    {
        // The accent shade the app actually fills with in this mode.
        var accent = AccentPalette.For(theme.Id);
        var chart = ChartPalette.ForTheme(dark, theme.Id).Categorical;
        return new(theme.Id, theme.Name, $"{theme.Name}: {theme.Description}",
            new SolidColorBrush(AccentPalette.ToColor(dark ? accent.Light2 : accent.Dark1)),
            Brush(chart[0]), Brush(chart[1]), Brush(chart[2]));
    }

    private static SolidColorBrush Brush(SKColor c) => new(Microsoft.UI.ColorHelper.FromArgb(c.Alpha, c.Red, c.Green, c.Blue));
}
