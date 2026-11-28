using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using NetPulse.Core.Journal;
using NetPulse.Ipc;

namespace NetPulse.Worker.Storage;

/// <summary>An entry plus the transient flag of its batch, for recovery.</summary>
public sealed record RecoverableEntry(JournalEntryInfo Entry, bool IsTransient);

/// <summary>
/// Write-ahead journal of every change (PRD §5.5, §6). SQLite in WAL mode with synchronous=FULL,
/// so a "Pending" row is on disk before the system is touched.
/// Each row carries a SHA-256 checksum of its immutable fields to detect corruption.
/// (Security comes from the folder ACL and from re-validating every row against the catalog.)
/// </summary>
public sealed class JournalStore : IDisposable
{
    private const char Separator = '\u001f';
    private const string NullMarker = "\u0000";

    private readonly SqliteConnection _connection;
    private readonly TimeProvider _time;
    private readonly Lock _lock = new();

    private JournalStore(SqliteConnection connection, TimeProvider time)
    {
        _connection = connection;
        _time = time;
    }

    public static JournalStore Open(string databasePath, TimeProvider? time = null)
    {
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
        }.ToString();

        var connection = new SqliteConnection(connectionString);
        connection.Open();
        var store = new JournalStore(connection, time ?? TimeProvider.System);
        store.Execute("PRAGMA journal_mode=WAL; PRAGMA synchronous=FULL; PRAGMA foreign_keys=ON;");
        store.Execute(Schema);
        return store;
    }

    private const string Schema = """
        CREATE TABLE IF NOT EXISTS Meta(
            Key TEXT PRIMARY KEY,
            Value TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS Batch(
            Id INTEGER PRIMARY KEY AUTOINCREMENT,
            CreatedUtc TEXT NOT NULL,
            Trigger TEXT NOT NULL,
            ProfileId TEXT NULL,
            IsTransient INTEGER NOT NULL,
            State TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS Entry(
            Id INTEGER PRIMARY KEY AUTOINCREMENT,
            BatchId INTEGER NOT NULL REFERENCES Batch(Id),
            CatalogEntryId TEXT NOT NULL,
            AdapterId TEXT NULL,
            TargetKey TEXT NOT NULL,
            OriginalValue TEXT NULL,
            ProposedValue TEXT NULL,
            State TEXT NOT NULL,
            RequiresReboot INTEGER NOT NULL,
            Error TEXT NULL,
            CreatedUtc TEXT NOT NULL,
            UpdatedUtc TEXT NOT NULL,
            Checksum TEXT NOT NULL);
        CREATE INDEX IF NOT EXISTS Entry_State ON Entry(State);
        CREATE TABLE IF NOT EXISTS Baseline(
            TargetKey TEXT PRIMARY KEY,
            CatalogEntryId TEXT NOT NULL,
            AdapterId TEXT NULL,
            Value TEXT NULL,
            CapturedUtc TEXT NOT NULL,
            Checksum TEXT NOT NULL);
        CREATE TRIGGER IF NOT EXISTS Baseline_NoDelete BEFORE DELETE ON Baseline
            BEGIN SELECT RAISE(ABORT, 'baseline rows are permanent'); END;
        CREATE TRIGGER IF NOT EXISTS Baseline_NoUpdate BEFORE UPDATE ON Baseline
            BEGIN SELECT RAISE(ABORT, 'baseline rows are permanent'); END;
        """;

    // ---------- Batches ----------

    public long CreateBatch(BatchTrigger trigger, string? profileId, bool isTransient)
    {
        lock (_lock)
        {
            using var cmd = Command("""
                INSERT INTO Batch(CreatedUtc, Trigger, ProfileId, IsTransient, State)
                VALUES($created, $trigger, $profile, $transient, $state);
                SELECT last_insert_rowid();
                """);
            cmd.Parameters.AddWithValue("$created", Now());
            cmd.Parameters.AddWithValue("$trigger", trigger.ToString());
            cmd.Parameters.AddWithValue("$profile", (object?)profileId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$transient", isTransient ? 1 : 0);
            cmd.Parameters.AddWithValue("$state", BatchState.Open.ToString());
            return (long)cmd.ExecuteScalar()!;
        }
    }

    public void SetBatchState(long batchId, BatchState state)
    {
        lock (_lock)
        {
            using var cmd = Command("UPDATE Batch SET State = $state WHERE Id = $id;");
            cmd.Parameters.AddWithValue("$state", state.ToString());
            cmd.Parameters.AddWithValue("$id", batchId);
            if (cmd.ExecuteNonQuery() != 1) throw new KeyNotFoundException($"Batch {batchId} not found.");
        }
    }

    /// <summary>Marks batches left open by a crash as failed.</summary>
    public int FailOpenBatches()
    {
        lock (_lock)
        {
            using var cmd = Command("UPDATE Batch SET State = $failed WHERE State = $open;");
            cmd.Parameters.AddWithValue("$failed", BatchState.Failed.ToString());
            cmd.Parameters.AddWithValue("$open", BatchState.Open.ToString());
            return cmd.ExecuteNonQuery();
        }
    }

    public IReadOnlyList<BatchInfo> GetBatches(int maxBatches)
    {
        lock (_lock)
        {
            using var cmd = Command("SELECT Id, CreatedUtc, Trigger, ProfileId, IsTransient, State FROM Batch ORDER BY Id DESC LIMIT $max;");
            cmd.Parameters.AddWithValue("$max", Math.Clamp(maxBatches, 1, 1000));
            var batches = new List<(long Id, DateTimeOffset Created, BatchTrigger Trigger, string? Profile, bool Transient, BatchState State)>();
            using (var reader = cmd.ExecuteReader())
            {
                while (reader.Read())
                {
                    batches.Add((reader.GetInt64(0), ParseTime(reader.GetString(1)), Enum.Parse<BatchTrigger>(reader.GetString(2)),
                        reader.IsDBNull(3) ? null : reader.GetString(3), reader.GetInt64(4) == 1, Enum.Parse<BatchState>(reader.GetString(5))));
                }
            }
            return batches.Select(b => new BatchInfo(b.Id, b.Created, b.Trigger, b.Profile, b.Transient, b.State, GetEntriesUnlocked("WHERE BatchId = $p ORDER BY Id", b.Id))).ToList();
        }
    }

    // ---------- Entries ----------

    public long AddPendingEntry(long batchId, string catalogEntryId, Guid? adapterId, string targetKey,
        string? originalValue, string? proposedValue, bool requiresReboot)
    {
        lock (_lock)
        {
            string now = Now();
            using var cmd = Command("""
                INSERT INTO Entry(BatchId, CatalogEntryId, AdapterId, TargetKey, OriginalValue, ProposedValue,
                                  State, RequiresReboot, Error, CreatedUtc, UpdatedUtc, Checksum)
                VALUES($batch, $catalog, $adapter, $key, $original, $proposed, $state, $reboot, NULL, $now, $now, $checksum);
                SELECT last_insert_rowid();
                """);
            cmd.Parameters.AddWithValue("$batch", batchId);
            cmd.Parameters.AddWithValue("$catalog", catalogEntryId);
            cmd.Parameters.AddWithValue("$adapter", (object?)adapterId?.ToString("D") ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$key", targetKey);
            cmd.Parameters.AddWithValue("$original", (object?)originalValue ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$proposed", (object?)proposedValue ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$state", JournalState.Pending.ToString());
            cmd.Parameters.AddWithValue("$reboot", requiresReboot ? 1 : 0);
            cmd.Parameters.AddWithValue("$now", now);
            cmd.Parameters.AddWithValue("$checksum", EntryChecksum(batchId, catalogEntryId, adapterId, targetKey, originalValue, proposedValue, requiresReboot));
            return (long)cmd.ExecuteScalar()!;
        }
    }

    /// <summary>Moves an entry to a new state, enforcing the journal state machine.</summary>
    public JournalState TransitionEntry(long entryId, JournalState to, string? error = null)
    {
        lock (_lock)
        {
            var current = GetEntryUnlocked(entryId) ?? throw new KeyNotFoundException($"Journal entry {entryId} not found.");
            JournalStateMachine.Transition(current.State, to);
            using var cmd = Command("UPDATE Entry SET State = $state, Error = $error, UpdatedUtc = $now WHERE Id = $id AND State = $from;");
            cmd.Parameters.AddWithValue("$state", to.ToString());
            cmd.Parameters.AddWithValue("$error", (object?)error ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$now", Now());
            cmd.Parameters.AddWithValue("$id", entryId);
            cmd.Parameters.AddWithValue("$from", current.State.ToString());
            if (cmd.ExecuteNonQuery() != 1) throw new InvalidOperationException($"Journal entry {entryId} changed concurrently.");
            return to;
        }
    }

    public JournalEntryInfo? GetEntry(long entryId)
    {
        lock (_lock) return GetEntryUnlocked(entryId);
    }

    public IReadOnlyList<JournalEntryInfo> GetEntriesForBatch(long batchId)
    {
        lock (_lock) return GetEntriesUnlocked("WHERE BatchId = $p ORDER BY Id", batchId);
    }

    /// <summary>Entries in any of the given states, newest first.</summary>
    public IReadOnlyList<JournalEntryInfo> GetEntriesInStates(IEnumerable<JournalState> states)
    {
        var wanted = states.Select(s => s.ToString()).ToHashSet(StringComparer.Ordinal);
        lock (_lock)
        {
            return GetEntriesUnlocked("ORDER BY Id DESC", null).Where(e => wanted.Contains(e.State.ToString())).ToList();
        }
    }

    /// <summary>Entries that recovery might need to act on, newest first, with their batch's transient flag.</summary>
    public IReadOnlyList<RecoverableEntry> GetRecoverableEntries()
    {
        lock (_lock)
        {
            using var cmd = Command("SELECT Id, IsTransient FROM Batch;");
            var transient = new Dictionary<long, bool>();
            using (var reader = cmd.ExecuteReader())
                while (reader.Read()) transient[reader.GetInt64(0)] = reader.GetInt64(1) == 1;

            return GetEntriesUnlocked("ORDER BY Id DESC", null)
                .Where(e => !JournalStateMachine.IsTerminal(e.State))
                .Select(e => new RecoverableEntry(e, transient.GetValueOrDefault(e.BatchId)))
                .ToList();
        }
    }

    /// <summary>Changes that didn't finish cleanly or still need attention (shown to the UI at start).</summary>
    public int CountUnresolved()
    {
        lock (_lock)
        {
            using var cmd = Command("SELECT COUNT(*) FROM Entry WHERE State IN ('Pending','Applying','Verifying','RollingBack','Reverting','NeedsAttention');");
            return Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        }
    }

    // ---------- Baselines ----------

    /// <summary>Records the pre-NetPulse value of a target the first time it's touched. Never overwrites.</summary>
    public bool TryAddBaseline(string targetKey, string catalogEntryId, Guid? adapterId, string? value)
    {
        lock (_lock)
        {
            using var cmd = Command("""
                INSERT OR IGNORE INTO Baseline(TargetKey, CatalogEntryId, AdapterId, Value, CapturedUtc, Checksum)
                VALUES($key, $catalog, $adapter, $value, $now, $checksum);
                """);
            cmd.Parameters.AddWithValue("$key", targetKey);
            cmd.Parameters.AddWithValue("$catalog", catalogEntryId);
            cmd.Parameters.AddWithValue("$adapter", (object?)adapterId?.ToString("D") ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$value", (object?)value ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$now", Now());
            cmd.Parameters.AddWithValue("$checksum", BaselineChecksum(targetKey, catalogEntryId, adapterId, value));
            return cmd.ExecuteNonQuery() == 1;
        }
    }

    public IReadOnlyList<BaselineInfo> GetBaselines()
    {
        lock (_lock)
        {
            using var cmd = Command("SELECT TargetKey, CatalogEntryId, AdapterId, Value, CapturedUtc, Checksum FROM Baseline ORDER BY CapturedUtc;");
            var list = new List<BaselineInfo>();
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                string key = reader.GetString(0), catalog = reader.GetString(1);
                Guid? adapter = reader.IsDBNull(2) ? null : Guid.Parse(reader.GetString(2));
                string? value = reader.IsDBNull(3) ? null : reader.GetString(3);
                bool valid = BaselineChecksum(key, catalog, adapter, value) == reader.GetString(5);
                list.Add(new BaselineInfo(key, catalog, adapter, value, ParseTime(reader.GetString(4)), valid));
            }
            return list;
        }
    }

    // ---------- Meta ----------

    public string? GetMeta(string key)
    {
        lock (_lock)
        {
            using var cmd = Command("SELECT Value FROM Meta WHERE Key = $key;");
            cmd.Parameters.AddWithValue("$key", key);
            return cmd.ExecuteScalar() as string;
        }
    }

    public void SetMeta(string key, string value)
    {
        lock (_lock)
        {
            using var cmd = Command("INSERT INTO Meta(Key, Value) VALUES($key, $value) ON CONFLICT(Key) DO UPDATE SET Value = excluded.Value;");
            cmd.Parameters.AddWithValue("$key", key);
            cmd.Parameters.AddWithValue("$value", value);
            cmd.ExecuteNonQuery();
        }
    }

    // ---------- Internals ----------

    private JournalEntryInfo? GetEntryUnlocked(long id) => GetEntriesUnlocked("WHERE Id = $p", id).SingleOrDefault();

    private List<JournalEntryInfo> GetEntriesUnlocked(string whereAndOrder, long? parameter)
    {
        using var cmd = Command($"""
            SELECT Id, BatchId, CatalogEntryId, AdapterId, TargetKey, OriginalValue, ProposedValue,
                   State, RequiresReboot, Error, CreatedUtc, UpdatedUtc, Checksum
            FROM Entry {whereAndOrder};
            """);
        if (parameter is long p) cmd.Parameters.AddWithValue("$p", p);

        var list = new List<JournalEntryInfo>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            long batchId = reader.GetInt64(1);
            string catalog = reader.GetString(2);
            Guid? adapter = reader.IsDBNull(3) ? null : Guid.Parse(reader.GetString(3));
            string key = reader.GetString(4);
            string? original = reader.IsDBNull(5) ? null : reader.GetString(5);
            string? proposed = reader.IsDBNull(6) ? null : reader.GetString(6);
            bool reboot = reader.GetInt64(8) == 1;
            bool valid = EntryChecksum(batchId, catalog, adapter, key, original, proposed, reboot) == reader.GetString(12);

            list.Add(new JournalEntryInfo(
                reader.GetInt64(0), batchId, catalog, adapter, key, original, proposed,
                Enum.Parse<JournalState>(reader.GetString(7)), reboot,
                reader.IsDBNull(9) ? null : reader.GetString(9),
                ParseTime(reader.GetString(10)), ParseTime(reader.GetString(11)), valid));
        }
        return list;
    }

    private static string EntryChecksum(long batchId, string catalog, Guid? adapter, string key, string? original, string? proposed, bool reboot) =>
        Hash(batchId.ToString(CultureInfo.InvariantCulture), catalog, adapter?.ToString("D"), key, original, proposed, reboot ? "1" : "0");

    private static string BaselineChecksum(string key, string catalog, Guid? adapter, string? value) =>
        Hash(key, catalog, adapter?.ToString("D"), value);

    private static string Hash(params string?[] parts)
    {
        string joined = string.Join(Separator, parts.Select(p => p ?? NullMarker));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(joined)));
    }

    private SqliteCommand Command(string sql)
    {
        var cmd = _connection.CreateCommand();
        cmd.CommandText = sql;
        return cmd;
    }

    private void Execute(string sql)
    {
        using var cmd = Command(sql);
        cmd.ExecuteNonQuery();
    }

    private string Now() => _time.GetUtcNow().ToString("O", CultureInfo.InvariantCulture);

    private static DateTimeOffset ParseTime(string value) =>
        DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    public void Dispose() => _connection.Dispose();
}
