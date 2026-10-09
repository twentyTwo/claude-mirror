using ClaudeMirror.App.ViewModels;
using Microsoft.UI.Xaml.Controls;

namespace ClaudeMirror.App.Pages;

public sealed partial class TipsPage : Page
{
    public MainViewModel Vm => App.Vm;

    public TipsPage() => InitializeComponent();
}
