using NetPulse.Core.Settings;
using System.Diagnostics;
using NetPulse.Core.Journal;
using NetPulse.Worker.Changes;
using NetPulse.Worker.KillHost;

namespace NetPulse.Worker.Tests;

/// <summary>
/// PRD M2 exit criterion: kill a real process in the middle of a change, then check that recovery
/// restores the original value. The "system" is a file so it survives the kill.
/// </summary>
public sealed class KillTests : IDisposable
{
    private readonly TempJournal _temp = new();

    public void Dispose() => _temp.Dispose();

    [Fact]
    public async Task Change_interrupted_by_process_kill_is_rolled_back_on_next_start()
    {
        var ct = TestContext.Current.CancellationToken;
        string stateFile = Path.Combine(_temp.Directory, "system-value.txt");
        string readyFile = Path.Combine(_temp.Directory, "ready.txt");
        File.WriteAllText(stateFile, "10");

        using (var host = StartKillHost(_temp.Path, stateFile, readyFile))
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(60);
            while (!File.Exists(readyFile))
            {
                if (host.HasExited)
                    Assert.Fail($"Kill host exited early with code {host.ExitCode}: {host.StandardError.ReadToEnd()}");
                Assert.True(DateTime.UtcNow < deadline, "Kill host never reached the middle of the change.");
                await Task.Delay(50, ct);
            }

            host.Kill(entireProcessTree: true);
            await host.WaitForExitAsync(ct);
        }

        // The crash left the new value in place and the journal mid-change.
        Assert.Equal("4294967295", File.ReadAllText(stateFile));

        using var store = _temp.Open();
        var stuck = store.GetRecoverableEntries().Single().Entry;
        Assert.Equal(JournalState.Applying, stuck.State);

        var engine = new ChangeEngine(store, new SettingAccessorRegistry([new FileBackedSettingAccessor(stateFile)]), TimeProvider.System, Serilog.Core.Logger.None);
        var outcomes = await engine.RunRecoveryAsync(false, ct);

        Assert.Equal(JournalState.RolledBack, outcomes.Single().FinalState);
        Assert.Equal("10", File.ReadAllText(stateFile));
        Assert.Equal(0, store.CountUnresolved());
    }

    private static Process StartKillHost(string db, string stateFile, string readyFile)
    {
        string dir = AppContext.BaseDirectory;
        string exe = Path.Combine(dir, "NetPulse.Worker.KillHost.exe");
        var startInfo = File.Exists(exe)
            ? new ProcessStartInfo(exe)
            : new ProcessStartInfo("dotnet") { ArgumentList = { Path.Combine(dir, "NetPulse.Worker.KillHost.dll") } };
        startInfo.ArgumentList.Add(db);
        startInfo.ArgumentList.Add(stateFile);
        startInfo.ArgumentList.Add(readyFile);
        startInfo.UseShellExecute = false;
        startInfo.RedirectStandardError = true;
        startInfo.CreateNoWindow = true;
        return Process.Start(startInfo)!;
    }
}
