using Microsoft.UI.Xaml;
using Windows.UI.ViewManagement;

namespace NetPulse.App;

public partial class App : Application
{
    private static readonly string[] MonochromeOverrides =
    [
        "SystemAccentColor", "SystemAccentColorLight1", "SystemAccentColorLight2", "SystemAccentColorLight3",
        "SystemAccentColorDark1", "SystemAccentColorDark2", "SystemAccentColorDark3",
        "NavigationViewContentBackground", "NavigationViewContentGridBorderBrush", "NavigationViewExpandedPaneBackground",
        "NavigationViewDefaultPaneBackground", "NavigationViewTopPaneBackground",
    ];

    private Window? _window;

    public App()
    {
        InitializeComponent();
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        // In High Contrast the user's system colors must win over the monochrome styling.
        if (new AccessibilitySettings().HighContrast)
            foreach (string key in MonochromeOverrides) Resources.Remove(key);

        _window = new MainWindow();
        _window.Activate();
    }
}
