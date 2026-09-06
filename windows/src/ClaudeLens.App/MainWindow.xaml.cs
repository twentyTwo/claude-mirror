using ClaudeLens.App.Pages;
using ClaudeLens.App.Services;
using ClaudeLens.App.ViewModels;
using ClaudeLens.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using WinRT.Interop;

namespace ClaudeLens.App;

public sealed partial class MainWindow : Window
{
    private readonly TaskbarProgressService _taskbar = new();
    private readonly MainViewModel _vm;

    public MainWindow()
    {
        InitializeComponent();
        _vm = App.Vm;
        _vm.PropertyChanged += OnVmPropertyChanged;

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        AppWindow.SetIcon("Assets/AppIcon.ico");
        AppWindow.Resize(new Windows.Graphics.SizeInt32(1100, 720));

        Activated += (_, e) =>
        {
            // The taskbar button is created with the window; re-apply the last known state.
            _taskbar.Bind(WindowNative.GetWindowHandle(this));
            if (_vm.LastPressure is { } p) _taskbar.Update(p);
        };

        ContentFrame.Navigate(typeof(DashboardPage));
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
            if (_vm.LastPressure is { } p) _taskbar.Update(p);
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
            "limits" => typeof(LimitsPage),
            _ => typeof(DashboardPage),
        };
        if (ContentFrame.CurrentSourcePageType != page)
            ContentFrame.Navigate(page, null, args.IsSettingsSelected ? null : new Microsoft.UI.Xaml.Media.Animation.SuppressNavigationTransitionInfo());
    }

    private async void OnRefreshClick(object sender, RoutedEventArgs e) =>
        await _vm.RefreshCommand.ExecuteAsync(null);
}
