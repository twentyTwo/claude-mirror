using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Animation;

namespace ClaudeMirror.App.Pages;

public sealed partial class BreakdownPage : Page
{
    // Survives leaving and coming back to the Breakdown menu item.
    private static int _lastTab;

    public BreakdownPage()
    {
        InitializeComponent();
        Tabs.SelectedItem = Tabs.Items[_lastTab];
    }

    private void OnTabChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (sender.SelectedItem is not { Tag: string tag } item) return;
        _lastTab = sender.Items.IndexOf(item);
        var page = tag switch
        {
            "sessions" => typeof(SessionsPage),
            "models" => typeof(ModelsPage),
            _ => typeof(ProjectsPage),
        };
        if (TabFrame.CurrentSourcePageType != page)
            TabFrame.Navigate(page, null, new SuppressNavigationTransitionInfo());
    }
}
