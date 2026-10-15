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
    private string _currentTag = "dashboard";

    public MainWindow()
    {
        InitializeComponent();
        _vm = App.Vm;
        _vm.PropertyChanged += OnVmPropertyChanged;
        SyncProBadges();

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
            if (_vm.EffectiveColorTheme == AppColorTheme.Default) RefreshAccent();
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
            SyncProBadges();
        }
        else if (e.PropertyName == nameof(MainViewModel.IsPro))
        {
            SyncProBadges();
            // Pro brings back the saved color theme; losing it falls back to the default.
            if (AppTheme.ColorTheme != _vm.EffectiveColorTheme)
            {
                RefreshAccent();
                SyncTheme();
            }
            ApplyProLock();
        }
    }

    private void OnPaneToggleRequested(TitleBar sender, object args) => Nav.IsPaneOpen = !Nav.IsPaneOpen;

    private void OnNavSelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (args.SelectedItem is NavigationViewItem { Tag: string tag }) Navigate(tag);
    }

    private void Navigate(string tag)
    {
        var page = tag switch
        {
            "breakdown" => typeof(BreakdownPage),
            "insights" => typeof(InsightsPage),
            "tips" => typeof(TipsPage),
            "settings" => typeof(SettingsPage),
            _ => typeof(DashboardPage),
        };
        _currentTag = tag;
        if (ContentFrame.CurrentSourcePageType != page)
            ContentFrame.Navigate(page, null, new Microsoft.UI.Xaml.Media.Animation.SuppressNavigationTransitionInfo());
    }

    private void OnContentNavigated(object sender, Microsoft.UI.Xaml.Navigation.NavigationEventArgs e) => ApplyProLock();

    /// <summary>
    /// On the free version the Pro pages still render, faded under a wash as a preview;
    /// the page itself is disabled and hidden from screen readers so only the overlay is usable.
    /// </summary>
    private void ApplyProLock()
    {
        var locked = !_vm.IsPro && _currentTag is "insights" or "tips";
        ProLock.Visibility = locked ? Visibility.Visible : Visibility.Collapsed;
        if (ContentFrame.Content is Control page)
        {
            page.IsEnabled = !locked;
            page.Opacity = locked ? 0.45 : 1;
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAccessibilityView(page,
                locked ? Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw : Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Content);
        }
    }

    public void ShowSettings() => Nav.SelectedItem = SettingsItem;

    /// <summary>PRO tags on the locked pages, and the stale-tips dot only where the tips can be refreshed.</summary>
    private void SyncProBadges()
    {
        var free = _vm.IsPro ? Visibility.Collapsed : Visibility.Visible;
        InsightsProTag.Visibility = free;
        TipsProTag.Visibility = free;
        TipsStaleBadge.Visibility = _vm.IsPro && _vm.AiTipsStale ? Visibility.Visible : Visibility.Collapsed;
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
        AppTheme.ApplyAccent(_vm.EffectiveColorTheme);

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
        if (AppTheme.IsDark == dark && AppTheme.ColorTheme == _vm.EffectiveColorTheme) return;
        AppTheme.Apply(dark, _vm.EffectiveColorTheme);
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
