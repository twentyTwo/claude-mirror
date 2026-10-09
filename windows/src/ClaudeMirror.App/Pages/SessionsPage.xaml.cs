using ClaudeMirror.App.ViewModels;
using Microsoft.UI.Xaml.Controls;

namespace ClaudeMirror.App.Pages;

public sealed partial class SessionsPage : Page
{
    public MainViewModel Vm => App.Vm;

    public SessionsPage() => InitializeComponent();
}
