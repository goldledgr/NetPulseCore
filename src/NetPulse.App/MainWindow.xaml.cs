using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using NetPulse.App.Pages;
using NetPulse.App.Services;
using NetPulse.App.ViewModels;
using NetPulse.Platform.Monitoring;
using Windows.Foundation;
using Windows.Graphics;

namespace NetPulse.App;

public sealed partial class MainWindow : Window
{
    private readonly DispatcherQueue _dispatcher;
    private readonly Dictionary<string, UIElement> _pages = new();

    public DashboardViewModel Vm { get; } = new();

    public MainWindow()
    {
        InitializeComponent();
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleBar);
        AppWindow.Resize(new SizeInt32(1240, 800));
        if (AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter presenter)
        {
            presenter.PreferredMinimumWidth = 1100;
            presenter.PreferredMinimumHeight = 720;
        }

        _dispatcher = DispatcherQueue.GetForCurrentThread();
        AppServices.Monitor.Updated += OnSnapshot;
        AppServices.Monitor.Start();
        Closed += OnClosed;
    }

    private async void OnClosed(object sender, WindowEventArgs args)
    {
        AppServices.Monitor.Updated -= OnSnapshot;
        // Gaming Mode is transient: undo it on exit (the worker's recovery also covers crashes).
        await GamingPage.StopModeAsync(showErrors: false);
        await AppServices.Worker.DisposeAsync();
        await AppServices.Monitor.DisposeAsync();
    }

    private void OnNavSelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        string tag = (args.SelectedItem as NavigationViewItem)?.Tag as string ?? "dashboard";
        bool dashboard = tag == "dashboard";
        DashboardPanel.Visibility = dashboard ? Visibility.Visible : Visibility.Collapsed;
        PageHost.Visibility = dashboard ? Visibility.Collapsed : Visibility.Visible;
        if (dashboard) return;

        if (!_pages.TryGetValue(tag, out var page))
        {
            page = tag switch
            {
                "diagnostics" => new DiagnosticsPage(),
                "dns" => new DnsPage(),
                "optimizer" => new OptimizerPage(),
                "debloater" => new DebloaterPage(),
                "gaming" => new GamingPage(),
                "settings" => new SettingsPage(),
                _ => new HistoryPage(),
            };
            if (tag != "history") _pages[tag] = page; // History re-reads on each visit
        }
        PageHost.Content = page;
    }

    private void OnSnapshot(MonitorSnapshot snapshot) =>
        _dispatcher.TryEnqueue(() =>
        {
            Vm.Apply(snapshot);
            DrawSparklines();
        });

    private void OnSparkSizeChanged(object sender, SizeChangedEventArgs e) => DrawSparklines();

    /// <summary>Both lines share one scale (the larger of the two maxima) so they're comparable.</summary>
    private void DrawSparklines()
    {
        double width = SparkHost.ActualWidth, height = SparkHost.ActualHeight;
        if (width <= 0 || height <= 0) return;
        double max = Math.Max(0.01, Vm.DownloadHistory.Concat(Vm.UploadHistory).DefaultIfEmpty(0).Max());
        DownLine.Points = ToPoints(Vm.DownloadHistory, width, height, max);
        UpLine.Points = ToPoints(Vm.UploadHistory, width, height, max);
    }

    private static PointCollection ToPoints(IReadOnlyCollection<double> values, double width, double height, double max)
    {
        var points = new PointCollection();
        double step = width / (DashboardViewModel.SparklineLength - 1);
        int offset = DashboardViewModel.SparklineLength - values.Count; // newest sample on the right
        int i = 0;
        foreach (double v in values)
        {
            points.Add(new Point((offset + i) * step, height - 1 - v / max * (height - 2)));
            i++;
        }
        return points;
    }

    // Instance methods because x:Bind function bindings call them through the window instance.
#pragma warning disable CA1822
    public Visibility ShowIf(bool visible) => visible ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;
    public Visibility HideIf(bool visible) => ShowIf(!visible);
#pragma warning restore CA1822
}
