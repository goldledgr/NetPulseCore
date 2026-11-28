using Microsoft.Data.Sqlite;
using NetPulse.Core.Journal;
using NetPulse.Ipc;

namespace NetPulse.Worker.Tests;

public class JournalStoreTests
{
    [Fact]
    public void Entries_follow_the_state_machine()
    {
        using var temp = new TempJournal();
        using var store = temp.Open();
        long batch = store.CreateBatch(BatchTrigger.User, null, false);
        long id = store.AddPendingEntry(batch, "os.networkThrottlingIndex", null, "reg:x", "10", "4294967295", true);

        Assert.Equal(JournalState.Pending, store.GetEntry(id)!.State);
        store.TransitionEntry(id, JournalState.Applying);
        Assert.Throws<InvalidJournalTransitionException>(() => store.TransitionEntry(id, JournalState.Applied));
        store.TransitionEntry(id, JournalState.Verifying);
        store.TransitionEntry(id, JournalState.PendingReboot, "needs restart");

        var entry = store.GetEntry(id)!;
        Assert.Equal(JournalState.PendingReboot, entry.State);
        Assert.Equal("needs restart", entry.Error);
        Assert.True(entry.ChecksumValid);
        Assert.True(entry.RequiresReboot);
    }

    [Fact]
    public void Null_values_are_preserved()
    {
        using var temp = new TempJournal();
        using var store = temp.Open();
        long batch = store.CreateBatch(BatchTrigger.User, null, false);
        long id = store.AddPendingEntry(batch, "e", null, "reg:e", null, "1", false);
        var entry = store.GetEntry(id)!;
        Assert.Null(entry.OriginalValue);
        Assert.True(entry.ChecksumValid);
    }

    [Fact]
    public void Baseline_is_recorded_once_and_cannot_be_changed()
    {
        using var temp = new TempJournal();
        using var store = temp.Open();
        Assert.True(store.TryAddBaseline("reg:x", "os.networkThrottlingIndex", null, "10"));
        Assert.False(store.TryAddBaseline("reg:x", "os.networkThrottlingIndex", null, "99"));
        Assert.Equal("10", store.GetBaselines().Single().Value);

        using var raw = new SqliteConnection($"Data Source={temp.Path};Pooling=False");
        raw.Open();
        using var delete = raw.CreateCommand();
        delete.CommandText = "DELETE FROM Baseline;";
        Assert.Throws<SqliteException>(() => delete.ExecuteNonQuery());
        using var update = raw.CreateCommand();
        update.CommandText = "UPDATE Baseline SET Value = '1';";
        Assert.Throws<SqliteException>(() => update.ExecuteNonQuery());
    }

    [Fact]
    public void Tampered_entry_fails_checksum()
    {
        using var temp = new TempJournal();
        using var store = temp.Open();
        long batch = store.CreateBatch(BatchTrigger.User, null, false);
        long id = store.AddPendingEntry(batch, "os.networkThrottlingIndex", null, "reg:x", "10", "4294967295", false);

        using var raw = new SqliteConnection($"Data Source={temp.Path};Pooling=False");
        raw.Open();
        using var cmd = raw.CreateCommand();
        cmd.CommandText = "UPDATE Entry SET OriginalValue = '1' WHERE Id = $id;";
        cmd.Parameters.AddWithValue("$id", id);
        cmd.ExecuteNonQuery();

        Assert.False(store.GetEntry(id)!.ChecksumValid);
    }

    [Fact]
    public void Data_survives_reopen()
    {
        using var temp = new TempJournal();
        long id;
        using (var store = temp.Open())
        {
            long batch = store.CreateBatch(BatchTrigger.Profile, "light", false);
            id = store.AddPendingEntry(batch, "e", null, "reg:e", "a", "b", false);
            store.SetMeta("k", "v");
        }
        using (var store = temp.Open())
        {
            Assert.Equal(JournalState.Pending, store.GetEntry(id)!.State);
            Assert.Equal("v", store.GetMeta("k"));
            Assert.Equal("light", store.GetBatches(10).Single().ProfileId);
            Assert.Equal(1, store.CountUnresolved());
        }
    }

    [Fact]
    public void Recoverable_entries_carry_transient_flag_and_skip_terminal_states()
    {
        using var temp = new TempJournal();
        using var store = temp.Open();
        long normal = store.CreateBatch(BatchTrigger.User, null, false);
        long gaming = store.CreateBatch(BatchTrigger.GamingMode, null, true);
        long a = store.AddPendingEntry(normal, "e", null, "k1", "1", "2", false);
        long b = store.AddPendingEntry(gaming, "e", null, "k2", "1", "2", false);
        long c = store.AddPendingEntry(normal, "e", null, "k3", "1", "2", false);
        store.TransitionEntry(c, JournalState.RollingBack);
        store.TransitionEntry(c, JournalState.RolledBack);

        var recoverable = store.GetRecoverableEntries();
        Assert.Equal([b, a], recoverable.Select(r => r.Entry.Id));
        Assert.True(recoverable[0].IsTransient);
        Assert.False(recoverable[1].IsTransient);
    }

    [Fact]
    public void Open_batches_are_failed_on_recovery()
    {
        using var temp = new TempJournal();
        using var store = temp.Open();
        store.CreateBatch(BatchTrigger.User, null, false);
        Assert.Equal(1, store.FailOpenBatches());
        Assert.Equal(BatchState.Failed, store.GetBatches(1).Single().State);
    }
}
