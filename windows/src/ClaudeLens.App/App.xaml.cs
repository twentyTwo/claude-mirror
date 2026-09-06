using ClaudeLens.App.ViewModels;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace ClaudeLens.App;

public partial class App : Application
{
    public static MainViewModel Vm { get; private set; } = null!;

    private Window? _window;

    public App()
    {
        InitializeComponent();
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        Vm = new MainViewModel(DispatcherQueue.GetForCurrentThread());
        _window = new MainWindow();
        _window.Activate();
        _ = Vm.RefreshCommand.ExecuteAsync(null);
    }
}
