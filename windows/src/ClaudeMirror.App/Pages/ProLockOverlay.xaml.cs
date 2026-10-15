using ClaudeMirror.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace ClaudeMirror.App.Pages;

/// <summary>Laid over a Pro page on the free version: the page shows through faded, with the way to unlock it on top.</summary>
public sealed partial class ProLockOverlay : UserControl
{
    public ProLockOverlay()
    {
        InitializeComponent();
    }

    internal static async void OpenCheckout() =>
        await Windows.System.Launcher.LaunchUriAsync(new Uri(License.CheckoutUrl));

    private void OnBuyClick(object sender, RoutedEventArgs e) => OpenCheckout();

    private void OnHaveKeyClick(object sender, RoutedEventArgs e) => App.MainWindow?.ShowSettings();
}
