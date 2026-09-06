using ClaudeLens.App.ViewModels;
using Microsoft.UI.Xaml.Controls;

namespace ClaudeLens.App.Pages;

public sealed partial class ModelsPage : Page
{
    public MainViewModel Vm => App.Vm;

    public ModelsPage() => InitializeComponent();
}
