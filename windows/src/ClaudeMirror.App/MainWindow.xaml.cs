using ClaudeMirror.App.Pages;
using ClaudeMirror.App.Services;
using ClaudeMirror.App.ViewModels;
using ClaudeMirror.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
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

    public MainWindow()
    {
        InitializeComponent();
        _vm = App.Vm;
        _vm.PropertyChanged += OnVmPropertyChanged;

        _taskbarStrip = new TaskbarStripWindow();

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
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
            Title = _vm.WindowTitle;
            AppTitleBar.Title = _vm.WindowTitle;
        }
        else if (e.PropertyName == nameof(MainViewModel.PressureText))
        {
            PressureText.Text = _vm.PressureText;
            PressurePill.Background = _vm.PressureBrush;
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
    }

    private void OnNavSelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (args.SelectedItem is not NavigationViewItem item || item.Tag is not string tag) return;
        var page = tag switch
        {
            "projects" => typeof(ProjectsPage),
            "models" => typeof(ModelsPage),
            "sessions" => typeof(SessionsPage),
            "insights" => typeof(InsightsPage),
            "tips" => typeof(TipsPage),
            _ => typeof(DashboardPage),
        };
        if (ContentFrame.CurrentSourcePageType != page)
            ContentFrame.Navigate(page, null, args.IsSettingsSelected ? null : new Microsoft.UI.Xaml.Media.Animation.SuppressNavigationTransitionInfo());
    }

    private async void OnRefreshClick(object sender, RoutedEventArgs e) =>
        await _vm.RefreshCommand.ExecuteAsync(null);
}
