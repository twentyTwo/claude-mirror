using ClaudeLens.App.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace ClaudeLens.App.Pages;

public sealed partial class LimitsPage : Page
{
    public MainViewModel Vm => App.Vm;

    public LimitsPage() => InitializeComponent();

    private async void OnSaveClick(object sender, RoutedEventArgs e) =>
        await Vm.SaveBudgetsCommand.ExecuteAsync(null);

    private void OnProPreset(object sender, RoutedEventArgs e)
    {
        Vm.Budget5hMillions = 40;
        Vm.BudgetWeekMillions = 250;
    }

    private void OnMaxPreset(object sender, RoutedEventArgs e)
    {
        Vm.Budget5hMillions = 100;
        Vm.BudgetWeekMillions = 600;
    }
}
