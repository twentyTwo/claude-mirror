using ClaudeMirror.App.Pages;
using ClaudeMirror.App.Services;
using ClaudeMirror.App.ViewModels;
using ClaudeMirror.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml.Media;
using WinRT.Interop;

namespace ClaudeMirror.App;

public sealed partial class MainWindow : Window
{
    private readonly TaskbarProgressService _taskbar = new();
    private readonly TaskbarStripWindow _taskbarStrip;
    private readonly MainViewModel _vm;
    private IntPtr _dynamicIcon;          // HICON currently applied to the window
    private string? _dynamicIconKey;      // what it was rendered from
    private readonly Windows.UI.ViewManagement.UISettings _uiSettings = new();
    private bool _retheming;             // mid accent swap: ignore the theme flip it causes

    public MainWindow()
    {
        InitializeComponent();
        _vm = App.Vm;
        _vm.PropertyChanged += OnVmPropertyChanged;
        TipsStaleBadge.Visibility = _vm.AiTipsStale ? Visibility.Visible : Visibility.Collapsed;

        _taskbarStrip = new TaskbarStripWindow();

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);

        // The root's ActualTheme is the single source of truth: it resolves the user's
        // choice against Windows and changes live when Windows flips app mode.
        Root.RequestedTheme = AppTheme.ToElementTheme(_vm.ThemePreference);
        Root.ActualThemeChanged += (_, _) => SyncTheme();
        Root.Loaded += (_, _) => SyncTheme();
        SyncTheme();
        // Default mirrors the Windows accent, so it follows when the user changes that.
        _uiSettings.ColorValuesChanged += (_, _) => DispatcherQueue.TryEnqueue(() =>
        {
            if (_vm.ColorTheme == AppColorTheme.Default) RefreshAccent();
        });
        AppWindow.SetIcon("Assets/AppIcon.ico");
        AppWindow.Resize(new Windows.Graphics.SizeInt32(1100, 720));

        Activated += (_, e) =>
        {
            // The taskbar button is created with the window; re-apply the last known state.
            _taskbar.Bind(WindowNative.GetWindowHandle(this));
            if (_vm.LastPressure is { } p)
            {
                _taskbar.Update(p);
                UpdateDynamicIcon(p);
                _taskbarStrip.Update(p);
            }
        };

        ContentFrame.Navigate(typeof(DashboardPage));
    }

    /// <summary>
    /// Makes the taskbar icon itself the live indicator: the two 5h/7d bars are
    /// rendered into an HICON and applied to the window whenever the limits move.
    /// Without limit data the static app icon is restored.
    /// </summary>
    private void UpdateDynamicIcon(UsagePressure pressure)
    {
        int? fivePct = pressure.FiveHourFraction is { } f ? (int)Math.Round(f * 100) : null;
        int? sevenPct = pressure.WeeklyFraction is { } w ? (int)Math.Round(w * 100) : null;

        var key = fivePct is null && sevenPct is null
            ? null
            : $"{fivePct}|{sevenPct}|{pressure.State}";
        if (key == _dynamicIconKey) return;

        if (key is null)
        {
            AppWindow.SetIcon("Assets/AppIcon.ico");
            DestroyDynamicIcon();
            _dynamicIconKey = null;
            return;
        }

        var icon = UsageIconFactory.Create(
            fivePct,
            fivePct is null ? null : UsageIconFactory.StateForFraction(pressure.FiveHourFraction!.Value),
            sevenPct,
            sevenPct is null ? null : UsageIconFactory.StateForFraction(pressure.WeeklyFraction!.Value));
        AppWindow.SetIcon(Microsoft.UI.Win32Interop.GetIconIdFromIcon(icon));
        DestroyDynamicIcon();
        _dynamicIcon = icon;
        _dynamicIconKey = key;
    }

    private void DestroyDynamicIcon()
    {
        if (_dynamicIcon != IntPtr.Zero)
        {
            PInvoke.DestroyIcon(_dynamicIcon);
            _dynamicIcon = IntPtr.Zero;
        }
    }

    private void OnVmPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.WindowTitle))
        {
            // The percentages go in the window title only (taskbar hover, Alt+Tab); in the window the pill already shows them.
            Title = _vm.WindowTitle;
        }
        else if (e.PropertyName == nameof(MainViewModel.PressureText))
        {
            PressureText.Text = _vm.PressureText;
            ToolTipService.SetToolTip(PressurePill, _vm.PressureToolTip.Length > 0 ? _vm.PressureToolTip : null);
            PressurePill.Background = _vm.PressureColors.Tint;
            PressureText.Foreground = _vm.PressureColors.Text;
            if (_vm.LastPressure is { } p)
            {
                _taskbar.Update(p);
                UpdateDynamicIcon(p);
                _taskbarStrip.Update(p);
            }
        }
        else if (e.PropertyName == nameof(MainViewModel.AsOfText))
        {
            AsOfText.Text = _vm.AsOfText;
        }
        else if (e.PropertyName == nameof(MainViewModel.AiTipsStale))
        {
            TipsStaleBadge.Visibility = _vm.AiTipsStale ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void OnPaneToggleRequested(TitleBar sender, object args) => Nav.IsPaneOpen = !Nav.IsPaneOpen;

    private void OnNavSelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (args.SelectedItem is not NavigationViewItem item || item.Tag is not string tag) return;
        var page = tag switch
        {
            "breakdown" => typeof(BreakdownPage),
            "insights" => typeof(InsightsPage),
            "tips" => typeof(TipsPage),
            "settings" => typeof(SettingsPage),
            _ => typeof(DashboardPage),
        };
        if (ContentFrame.CurrentSourcePageType != page)
            ContentFrame.Navigate(page, null, args.IsSettingsSelected ? null : new Microsoft.UI.Xaml.Media.Animation.SuppressNavigationTransitionInfo());
    }

    private async void OnRefreshClick(object sender, RoutedEventArgs e) =>
        await _vm.RefreshCommand.ExecuteAsync(null);

    public void SetThemePreference(AppThemePreference preference)
    {
        _vm.ThemePreference = preference;
        Root.RequestedTheme = AppTheme.ToElementTheme(preference);
    }

    public void SetColorTheme(AppColorTheme color)
    {
        if (color == AppTheme.ColorTheme) return;
        _vm.ColorTheme = color;
        RefreshAccent();
        SyncTheme();
    }

    private void RefreshAccent()
    {
        AppTheme.ApplyAccent(_vm.ColorTheme);

        // Accent brushes are resolved per theme and cached, so the tree only picks up
        // the new ones on a theme change: flip to the other theme and straight back.
        var requested = Root.RequestedTheme;
        _retheming = true;
        Root.RequestedTheme = Root.ActualTheme == ElementTheme.Dark ? ElementTheme.Light : ElementTheme.Dark;
        Root.RequestedTheme = requested;
        _retheming = false;
    }

    /// <summary>Carries the resolved theme to what XAML can't restyle by itself: caption buttons, code-built colors, live charts.</summary>
    private void SyncTheme()
    {
        if (_retheming) return;
        var dark = Root.ActualTheme == ElementTheme.Dark;
        AppWindow.TitleBar.PreferredTheme = dark ? TitleBarTheme.Dark : TitleBarTheme.Light;
        if (AppTheme.IsDark == dark && AppTheme.ColorTheme == _vm.ColorTheme) return;
        AppTheme.Apply(dark, _vm.ColorTheme);
        PressurePill.Background = _vm.PressureColors.Tint;
        PressureText.Foreground = _vm.PressureColors.Text;
        RepaintCharts(ContentFrame);
    }

    /// <summary>Legend and tooltip paints are fixed when a chart is created, so charts already on screen get the new ones here.</summary>
    private static void RepaintCharts(DependencyObject parent)
    {
        var colors = AppTheme.Chart;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is LiveChartsCore.SkiaSharpView.WinUI.CartesianChart cartesian)
            {
                cartesian.LegendTextPaint = new LiveChartsCore.SkiaSharpView.Painting.SolidColorPaint(colors.Text);
                cartesian.TooltipTextPaint = new LiveChartsCore.SkiaSharpView.Painting.SolidColorPaint(colors.Text);
                cartesian.TooltipBackgroundPaint = new LiveChartsCore.SkiaSharpView.Painting.SolidColorPaint(colors.Surface);
            }
            else if (child is LiveChartsCore.SkiaSharpView.WinUI.PieChart pie)
            {
                pie.LegendTextPaint = new LiveChartsCore.SkiaSharpView.Painting.SolidColorPaint(colors.Text);
                pie.TooltipTextPaint = new LiveChartsCore.SkiaSharpView.Painting.SolidColorPaint(colors.Text);
                pie.TooltipBackgroundPaint = new LiveChartsCore.SkiaSharpView.Painting.SolidColorPaint(colors.Surface);
            }
            RepaintCharts(child);
        }
    }
}
