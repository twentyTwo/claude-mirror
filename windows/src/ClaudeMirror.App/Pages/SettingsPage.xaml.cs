using ClaudeMirror.App.Services;
using ClaudeMirror.App.ViewModels;
using ClaudeMirror.Core;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace ClaudeMirror.App.Pages;

/// <summary>One swatch in the color theme picker.</summary>
public sealed record ColorThemeOption(AppColorTheme Theme, string Name, SolidColorBrush Swatch)
{
    // The picker's items are announced by this.
    public override string ToString() => Name;
}

public sealed partial class SettingsPage : Page
{
    public MainViewModel Vm => App.Vm;

    public IReadOnlyList<ColorThemeOption> ColorThemes { get; } =
    [
        Option(AppColorTheme.Default, "Windows default"),
        Option(AppColorTheme.Orange, "Claude orange"),
        Option(AppColorTheme.Blue, "Blue"),
        Option(AppColorTheme.Teal, "Teal"),
        Option(AppColorTheme.Violet, "Violet"),
        Option(AppColorTheme.Rose, "Rose"),
    ];

    public SettingsPage()
    {
        InitializeComponent();
        ThemeChoice.SelectedIndex = (int)Vm.ThemePreference;
        ColorChoice.SelectedItem = ColorThemes.First(o => o.Theme == Vm.ColorTheme);
    }

    private void OnThemeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ThemeChoice.SelectedItem is RadioButton { Tag: string tag } && Enum.TryParse<AppThemePreference>(tag, out var preference))
            App.MainWindow?.SetThemePreference(preference);
    }

    private void OnColorChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ColorChoice.SelectedItem is ColorThemeOption option)
            App.MainWindow?.SetColorTheme(option.Theme);
    }

    private static ColorThemeOption Option(AppColorTheme theme, string name) =>
        new(theme, name, new SolidColorBrush(AccentPalette.ToColor(AccentPalette.For(theme).Base)));
}
