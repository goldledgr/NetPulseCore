using NetPulse.Core.Settings;
using NetPulse.Ipc;
using NetPulse.Worker.Changes;
using NetPulse.Worker.KillHost;
using NetPulse.Worker.Storage;

// Usage: NetPulse.Worker.KillHost <journal.db> <state-file> <ready-file>
if (args.Length != 3)
{
    Console.Error.WriteLine("Usage: NetPulse.Worker.KillHost <journal.db> <state-file> <ready-file>");
    return 2;
}

string databasePath = args[0], stateFile = args[1], readyFile = args[2];
const string NewValue = "4294967295";

var accessor = new FileBackedSettingAccessor(stateFile)
{
    HangAfterWriting = NewValue,
    OnHang = () => File.WriteAllText(readyFile, "hung"),
};

using var store = JournalStore.Open(databasePath);
var engine = new ChangeEngine(store, new SettingAccessorRegistry([accessor]), TimeProvider.System, Serilog.Core.Logger.None);
var preview = await engine.PreviewAsync([new ChangeProposal("os.networkThrottlingIndex", null, NewValue)], BatchTrigger.User, null, CancellationToken.None);
await engine.ApplyAsync(preview.PreviewToken, CancellationToken.None); // never returns: the write hangs
return 1;
