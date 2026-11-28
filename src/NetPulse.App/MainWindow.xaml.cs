using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using NetPulse.App.ViewModels;
using NetPulse.Platform.Monitoring;
using Windows.Foundation;
using Windows.Graphics;

namespace NetPulse.App;

public sealed partial class MainWindow : Window
{
    private readonly ConnectionMonitor _monitor = new();
    private readonly DispatcherQueue _dispatcher;

    public DashboardViewModel Vm { get; } = new();

    public MainWindow()
    {
        InitializeComponent();
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleBar);
        AppWindow.Resize(new SizeInt32(1100, 760));
        if (AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter presenter)
        {
            presenter.PreferredMinimumWidth = 1100;
            presenter.PreferredMinimumHeight = 720;
        }

        _dispatcher = DispatcherQueue.GetForCurrentThread();
        _monitor.Updated += OnSnapshot;
        _monitor.Start();
        Closed += async (_, _) =>
        {
            _monitor.Updated -= OnSnapshot;
            await _monitor.DisposeAsync();
        };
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
    public Visibility Visibility(bool visible) => visible ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;
    public Visibility InverseVisibility(bool visible) => Visibility(!visible);
#pragma warning restore CA1822
}
