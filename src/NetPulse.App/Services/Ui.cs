using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace NetPulse.App.Services;

/// <summary>Small builders so code-built pages share the monochrome design tokens.</summary>
internal static class Ui
{
    public static Brush Brush(string key) => (Brush)Application.Current.Resources[key];
    public static Style Style(string key) => (Style)Application.Current.Resources[key];

    public static Border Card(UIElement child) => new() { Style = Style("CardStyle"), Child = child };
    public static TextBlock Label(string text)
    {
        // Card labels are section headings for screen readers, read in normal case rather than spelled out.
        var t = new TextBlock { Text = text.ToUpperInvariant(), Style = Style("CardLabel") };
        AutomationProperties.SetName(t, text);
        AutomationProperties.SetHeadingLevel(t, AutomationHeadingLevel.Level2);
        return t;
    }

    /// <summary>Gives a control the name a screen reader announces (for inputs without a visible label of their own).</summary>
    public static T Named<T>(T element, string name) where T : DependencyObject
    {
        AutomationProperties.SetName(element, name);
        return element;
    }
    public static TextBlock Mono(string text, double size = 13) => new() { Text = text, Style = Style("Value"), FontSize = size };

    public static TextBlock Text(string text, bool secondary = false, double size = 14, bool bold = false) => new()
    {
        Text = text,
        FontSize = size,
        TextWrapping = TextWrapping.Wrap,
        FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
        Foreground = Brush(secondary ? "TextSecondaryBrush" : "TextPrimaryBrush"),
    };

    public static Button Primary(string text, RoutedEventHandler click)
    {
        var b = new Button
        {
            Content = text,
            Background = Brush("TextPrimaryBrush"),
            Foreground = Brush("CanvasBrush"),
            FontWeight = FontWeights.SemiBold,
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(16, 8, 16, 8),
        };
        b.Click += click;
        return b;
    }

    public static Button Secondary(string text, RoutedEventHandler click)
    {
        var b = new Button
        {
            Content = text,
            Background = Brush("InteractiveBrush"),
            BorderBrush = Brush("InteractiveBorderBrush"),
            Foreground = Brush("TextPrimaryBrush"),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(14, 7, 14, 7),
        };
        b.Click += click;
        return b;
    }

    public static StackPanel Stack(double spacing, params UIElement[] children)
    {
        var s = new StackPanel { Spacing = spacing };
        foreach (var c in children) s.Children.Add(c);
        return s;
    }

    public static StackPanel Row(double spacing, params UIElement[] children)
    {
        var s = Stack(spacing, children);
        s.Orientation = Orientation.Horizontal;
        return s;
    }

    /// <summary>A simple table: header row plus data rows, fixed column widths.</summary>
    public static Grid Table(string[] headers, IEnumerable<UIElement[]> rows, params GridLength[] widths)
    {
        var g = new Grid { ColumnSpacing = 16, RowSpacing = 8 };
        foreach (var w in widths) g.ColumnDefinitions.Add(new ColumnDefinition { Width = w });
        int r = 0;
        void AddRow(UIElement[] cells)
        {
            g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            for (int c = 0; c < cells.Length; c++)
            {
                Grid.SetRow((FrameworkElement)cells[c], r);
                Grid.SetColumn((FrameworkElement)cells[c], c);
                g.Children.Add(cells[c]);
            }
            r++;
        }
        AddRow(headers.Select(h => (UIElement)Label(h)).ToArray());
        foreach (var row in rows) AddRow(row);
        return g;
    }

    /// <summary>Standard page frame: title, subtitle, then content cards.</summary>
    public static ScrollViewer Page(string title, string subtitle, params UIElement[] content)
    {
        var heading = new TextBlock { Text = title, FontSize = 26, FontWeight = FontWeights.SemiBold, FontFamily = (FontFamily)Application.Current.Resources["DisplayFont"], Foreground = Brush("TextPrimaryBrush") };
        AutomationProperties.SetHeadingLevel(heading, AutomationHeadingLevel.Level1);
        var s = Stack(16, Stack(4, heading, Text(subtitle, secondary: true)));
        foreach (var c in content) s.Children.Add(c);
        return new ScrollViewer { Content = s, Padding = new Thickness(24, 8, 24, 24) };
    }

    public static async Task MessageAsync(XamlRoot root, string title, string message)
    {
        var dialog = new ContentDialog { XamlRoot = root, Title = title, Content = Text(message), CloseButtonText = "OK", DefaultButton = ContentDialogButton.Close };
        await dialog.ShowAsync();
    }

    public static async Task<bool> ConfirmAsync(XamlRoot root, string title, string message, string confirmText)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = root, Title = title, Content = Text(message),
            PrimaryButtonText = confirmText, CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Close,
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }
}
