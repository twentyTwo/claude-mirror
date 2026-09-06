using ClaudeLens.App.ViewModels;
using Microsoft.UI.Xaml.Controls;

namespace ClaudeLens.App.Pages;

public sealed partial class ProjectsPage : Page
{
    public MainViewModel Vm => App.Vm;

    public ProjectsPage() => InitializeComponent();
}
