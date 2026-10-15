using ClaudeMirror.App.Services;
using ClaudeMirror.App.ViewModels;
using ClaudeMirror.Core;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace ClaudeMirror.App;

public partial class App : Application
{
    public static MainViewModel Vm { get; private set; } = null!;
    public static MainWindow? MainWindow { get; private set; }

    private static bool _exiting;

    public App()
    {
        InitializeComponent();
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        // Settle the theme before anything builds charts or badges; the window keeps it in sync afterwards.
        var settings = AppSettings.Load();
        // Color themes are Pro; the saved choice is kept for when Pro is active again.
        var color = License.IsPro(LicenseState.Load(), DateTimeOffset.UtcNow) ? settings.ColorTheme : AppColorTheme.Default;
        AppTheme.ApplyAccent(color);
        AppTheme.Apply(settings.Theme switch
        {
            AppThemePreference.Dark => true,
            AppThemePreference.Light => false,
            _ => RequestedTheme == ApplicationTheme.Dark,
        }, color);

        Vm = new MainViewModel(DispatcherQueue.GetForCurrentThread());
        MainWindow = new MainWindow();
        // Closing hides to the background: the taskbar strip stays live. Real exit
        // lives on the strip's right-click menu (BeginExit).
        MainWindow.AppWindow.Closing += (_, e) =>
        {
            if (_exiting) return;
            e.Cancel = true;
            MainWindow.AppWindow.Hide();
        };
        MainWindow.Activate();
        _ = Vm.RefreshCommand.ExecuteAsync(null);
    }

    internal static void BeginExit()
    {
        _exiting = true;
        Current.Exit();
        // Application.Exit alone can leave the message loop pumping when only the
        // no-activate strip window remains; Environment.Exit guarantees shutdown.
        Environment.Exit(0);
    }
}
