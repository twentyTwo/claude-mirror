using ClaudeLens.App.ViewModels;
using Microsoft.UI.Xaml.Controls;

namespace ClaudeLens.App.Pages;

public sealed partial class InsightsPage : Page
{
    public MainViewModel Vm => App.Vm;

    public InsightsPage() => InitializeComponent();
}
