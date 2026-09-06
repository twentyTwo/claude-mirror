using ClaudeLens.App.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace ClaudeLens.App.Pages;

public sealed partial class DashboardPage : Page
{
    public MainViewModel Vm => App.Vm;

    public DashboardPage()
    {
        InitializeComponent();
        Vm.PropertyChanged += OnVmPropertyChanged;
        ApplyBars();
    }

    private void OnVmPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.FiveHourBudgetText) or nameof(MainViewModel.SevenDayBudgetText))
            ApplyBars();
    }

    private void ApplyBars()
    {
        var p = Vm.LastPressure;
        FiveHourBar.Value = (p?.FiveHourFraction ?? 0) * 100;
        SevenDayBar.Value = (p?.WeeklyFraction ?? 0) * 100;

        var brush = Vm.PressureBrush as SolidColorBrush;
        var color = brush?.Color ?? Microsoft.UI.Colors.Gray;
        FiveHourBar.Foreground = new SolidColorBrush(color);
        SevenDayBar.Foreground = new SolidColorBrush(color);
    }
}
