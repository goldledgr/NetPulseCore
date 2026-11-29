using System.Diagnostics;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using NetPulse.App.Services;
using NetPulse.Core.Catalog;
using NetPulse.Core.Settings;
using NetPulse.Ipc;
using NetPulse.Platform.Diagnostics;
using NetPulse.Platform.Network;
using Windows.Networking.Connectivity;

namespace NetPulse.App.Pages;

/// <summary>Module 4: Gaming Mode, contention view and bufferbloat test (PRD GAME-*).</summary>
public sealed class GamingPage : UserControl
{
    private static long? _gamingBatchId;
    private readonly TextBlock _modeStatus = Ui.Text("", secondary: true);
    private readonly Button _modeButton;
    private readonly StackPanel _games = Ui.Stack(6);
    private readonly TextBox _gameInput = Ui.Named(new TextBox { PlaceholderText = "Game executable name, e.g. valorant.exe", MinWidth = 320 }, "Game executable name");
    private readonly StackPanel _contention = Ui.Stack(6);
    private readonly ProgressBar _bloatProgress = new() { Maximum = 1, Visibility = Visibility.Collapsed };
    private readonly TextBlock _bloatResult = Ui.Text("", size: 14);
    private readonly DispatcherQueueTimer _watch;
    private bool _sawGameRunning;

    public static long? ActiveGamingBatch => _gamingBatchId;

    public GamingPage()
    {
        _modeButton = Ui.Primary("Start Gaming Mode", async (_, _) => await ToggleModeAsync());
        Content = Ui.Page("Gaming", "Keeps background traffic out of the way while you play. Gaming Mode undoes itself when you stop it, close NetPulse, or your game exits.",
            Ui.Card(Ui.Stack(10, Ui.Label("Gaming Mode"),
                Ui.Text("While on: Windows Update stops sharing updates with other PCs (Delivery Optimization off), and traffic from your listed games is marked high priority (DSCP 46) for routers that honour it.", secondary: true),
                Ui.Row(12, _modeButton), _modeStatus,
                Ui.Label("Your games"), Ui.Text("If a listed game is running when Gaming Mode starts, Gaming Mode ends automatically when the game closes.", secondary: true, size: 12),
                Ui.Row(12, _gameInput, Ui.Secondary("Add", (_, _) => AddGame())), _games)),
            Ui.Card(Ui.Stack(10, Ui.Label("What's using the network right now"), Ui.Secondary("Refresh", (_, _) => RefreshContention()), _contention)),
            Ui.Card(Ui.Stack(10, Ui.Label("Bufferbloat test"),
                Ui.Text("Measures how much your ping rises when the connection is busy: 10 s idle, 10 s full-speed download, 10 s full-speed upload (Cloudflare's speed-test servers). This uses a lot of data on fast connections.", secondary: true),
                Ui.Primary("Run bufferbloat test", async (_, _) => await BufferbloatAsync()), _bloatProgress, _bloatResult)));

        _watch = DispatcherQueue.GetForCurrentThread().CreateTimer();
        _watch.Interval = TimeSpan.FromSeconds(3);
        _watch.Tick += async (_, _) => await WatchGamesAsync();
        _watch.Start();
        Loaded += (_, _) => { RenderGames(); RefreshContention(); UpdateModeUi(); };
    }

    private void UpdateModeUi()
    {
        _modeButton.Content = _gamingBatchId is null ? "Start Gaming Mode" : "Stop Gaming Mode";
        _modeStatus.Text = _gamingBatchId is null ? "Off" : "● On";
    }

    private async Task ToggleModeAsync()
    {
        if (_gamingBatchId is null)
        {
            var proposals = await BuildProposalsAsync();
            if (proposals.Count == 0)
            {
                await Ui.MessageAsync(XamlRoot, "Nothing to change",
                    "Delivery Optimization is controlled by a Group Policy on this PC, and no games are listed for priority marking. Add a game below, then start Gaming Mode again.");
                return;
            }
            var result = await ChangeFlow.RunAsync(XamlRoot, proposals, BatchTrigger.GamingMode, "gaming-mode", "Start Gaming Mode");
            if (result is { AllSucceeded: true }) { _gamingBatchId = result.BatchId; _sawGameRunning = AnyGameRunning(); }
        }
        else
        {
            await StopModeAsync(showErrors: true);
        }
        UpdateModeUi();
    }

    /// <summary>Only what this PC allows: DO is skipped when a policy owns it; DSCP marks only when games are listed.</summary>
    private static async Task<List<ChangeProposal>> BuildProposalsAsync()
    {
        var list = new List<ChangeProposal>();
        var doEntry = OptimizationCatalog.Find("debloat.deliveryOptimization")!;
        try
        {
            var facts = await Task.Run(() => AppServices.Readers.Find(doEntry)!.GetFactsAsync(new SettingTarget(doEntry, null), CancellationToken.None));
            if (!facts.IsManagedByPolicy) list.Add(new ChangeProposal(doEntry.Id, null, "0"));
        }
        catch (Exception ex) { Debug.WriteLine(ex); }

        if (AppServices.Settings.GameExecutables.Count > 0)
            list.Add(new ChangeProposal("gaming.dscp", null, ExecutableList.Format(AppServices.Settings.GameExecutables.Take(ExecutableList.MaxCount))));
        return list;
    }

    public static async Task<bool> StopModeAsync(bool showErrors, XamlRoot? root = null)
    {
        if (_gamingBatchId is not long id) return true;
        try
        {
            var r = await AppServices.Worker.SendAsync<ChangeResultResponse>(new RollbackBatchRequest(id, AcknowledgeDrift: true));
            _gamingBatchId = null;
            return r.AllSucceeded;
        }
        catch (Exception ex) when (!showErrors || root is null)
        {
            Debug.WriteLine(ex);
            return false; // the worker's crash recovery reverts transient changes on its next start
        }
    }

    private async Task WatchGamesAsync()
    {
        if (_gamingBatchId is null || AppServices.Settings.GameExecutables.Count == 0) return;
        bool running = AnyGameRunning();
        if (running) _sawGameRunning = true;
        else if (_sawGameRunning)
        {
            _sawGameRunning = false;
            await StopModeAsync(showErrors: false);
            UpdateModeUi();
        }
    }

    private static bool AnyGameRunning() => AppServices.Settings.GameExecutables.Any(g =>
    {
        var ps = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(g));
        foreach (var p in ps) p.Dispose();
        return ps.Length > 0;
    });

    private void AddGame()
    {
        string name = Path.GetFileName(_gameInput.Text.Trim());
        if (name.Length == 0 || !name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return;
        if (!AppServices.Settings.GameExecutables.Contains(name, StringComparer.OrdinalIgnoreCase)) AppServices.Settings.GameExecutables.Add(name);
        AppServices.Settings.Save();
        _gameInput.Text = "";
        RenderGames();
    }

    private void RenderGames()
    {
        _games.Children.Clear();
        foreach (var g in AppServices.Settings.GameExecutables.ToList())
            _games.Children.Add(Ui.Row(12, Ui.Mono(g), Ui.Named(Ui.Secondary("Remove", (_, _) => { AppServices.Settings.GameExecutables.Remove(g); AppServices.Settings.Save(); RenderGames(); }), $"Remove {g}")));
    }

    private void RefreshContention()
    {
        _contention.Children.Clear();
        try
        {
            var games = AppServices.Settings.GameExecutables.Select(Path.GetFileNameWithoutExtension).ToHashSet(StringComparer.OrdinalIgnoreCase);
            _contention.Children.Add(Ui.Table(["App", "Open connections"],
                ConnectionsReader.Read().Take(10).Select(p => new UIElement[] { Ui.Text(games.Contains(p.ProcessName) ? $"{p.ProcessName} (your game)" : p.ProcessName, bold: games.Contains(p.ProcessName)), Ui.Mono(p.Established.ToString()) }),
                new GridLength(1, GridUnitType.Star), GridLength.Auto));
        }
        catch (Exception ex) { _contention.Children.Add(Ui.Text($"Couldn't read connections: {ex.Message}", secondary: true)); }
    }

    private async Task BufferbloatAsync()
    {
        var cost = NetworkInformation.GetInternetConnectionProfile()?.GetConnectionCost();
        if (cost is not null && cost.NetworkCostType != NetworkCostType.Unrestricted &&
            !await Ui.ConfirmAsync(XamlRoot, "Metered connection", "This connection is marked as metered. The test can use hundreds of megabytes. Run it anyway?", "Run test"))
            return;
        if (!await Ui.ConfirmAsync(XamlRoot, "Run bufferbloat test?", "About 30 seconds. Your connection will be fully loaded for 20 of them.", "Run test")) return;

        _bloatProgress.Visibility = Visibility.Visible;
        _bloatResult.Text = "";
        try
        {
            var progress = new Progress<(double Fraction, string Step)>(p => { _bloatProgress.Value = p.Fraction; _bloatResult.Text = p.Step + "…"; });
            var r = await Task.Run(() => BufferbloatTest.RunAsync(progress, CancellationToken.None));
            _bloatResult.Text = $"Grade {r.Grade} · ping rises by {r.AddedMs:0} ms under load\n" +
                $"Idle {r.IdleMs:0} ms · while downloading {r.DownloadLoadedMs:0} ms ({r.DownloadMbps:0} Mbps) · while uploading {r.UploadLoadedMs:0} ms ({r.UploadMbps:0} Mbps)\n" +
                (r.Grade >= NetPulse.Core.Diagnostics.BufferbloatGrade.C ? "Your router lets its queue fill up. Turning on SQM / Smart Queue QoS in the router settings helps most." : "Your connection stays responsive under load.");
        }
        catch (Exception ex) { _bloatResult.Text = $"Test failed: {ex.Message}"; }
        finally { _bloatProgress.Visibility = Visibility.Collapsed; }
    }
}
