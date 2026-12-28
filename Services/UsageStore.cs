using Microsoft.Data.Sqlite;
using System.Text.Json;

namespace AIQuota;

record TrackedWindow(int Minutes, long Start, long Deadline, long LastSeen, decimal Used, long? Closed, bool Early);
record FileProgress(long Offset, long Modified, long Created, TokenCounts Counts);

// One short-lived connection per refresh. Readers see only committed imports.
sealed class UsageStore : IDisposable
{
    internal const string FileName = "AIQuota.db";
    static readonly Lazy<string> DatabasePath = new(() => ResolvePath(AppContext.BaseDirectory));
    internal static string DefaultPath => DatabasePath.Value;

    internal static string ResolvePath(string directory)
    {
        var path = Path.Combine(directory, FileName);
        var legacy = Path.Combine(directory, "usage.db");
        if (File.Exists(path) || !File.Exists(legacy)) return path;
        try
        {
            // Let SQLite recover interrupted writes before moving the main file.
            using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
                   { DataSource = legacy, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString()))
            {
                connection.Open();
                using var cmd = connection.CreateCommand();
                cmd.CommandText = "PRAGMA schema_version";
                cmd.ExecuteScalar();
            }
            foreach (var suffix in new[] { "-wal", "-shm", "-journal" })
                if (File.Exists(legacy + suffix) || File.Exists(path + suffix)) return legacy;
            File.Move(legacy, path);
            return path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
        {
            Log.Error("Database rename", ex);
            return File.Exists(path) ? path : legacy;
        }
    }
    readonly SqliteConnection db;
    SqliteTransaction? transaction;

    public UsageStore(string path)
    {
        db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        try
        {
            db.Open();
            Execute("""
                CREATE TABLE IF NOT EXISTS preferences(id INTEGER PRIMARY KEY CHECK(id=1), data BLOB NOT NULL);
                CREATE TABLE IF NOT EXISTS warmups(
                    account TEXT NOT NULL, started INTEGER NOT NULL, model TEXT, effort TEXT, result TEXT NOT NULL,
                    automatic INTEGER NOT NULL, PRIMARY KEY(account,started));
                CREATE TABLE IF NOT EXISTS files(
                    path TEXT PRIMARY KEY COLLATE NOCASE, position INTEGER, modified INTEGER, created INTEGER,
                    total INTEGER, input INTEGER, cached INTEGER, output INTEGER, reasoning INTEGER);
                CREATE TABLE IF NOT EXISTS tokens(
                    stamp INTEGER, counter INTEGER, time INTEGER, total INTEGER, input INTEGER, cached INTEGER,
                    output INTEGER, reasoning INTEGER, PRIMARY KEY(stamp,counter));
                CREATE INDEX IF NOT EXISTS tokens_time ON tokens(time);
                CREATE TABLE IF NOT EXISTS local_limits(
                    stamp INTEGER PRIMARY KEY, pmins INTEGER, pend INTEGER, prem REAL,
                    smins INTEGER, send INTEGER, srem REAL);
                CREATE TABLE IF NOT EXISTS observations(
                    account TEXT, pool TEXT, time INTEGER, minutes INTEGER, deadline INTEGER, remaining REAL, frozen INTEGER,
                    PRIMARY KEY(account,pool,time));
                CREATE TABLE IF NOT EXISTS periods(
                    account TEXT, pool TEXT, minutes INTEGER, start INTEGER, deadline INTEGER,
                    seen INTEGER, used REAL, closed INTEGER, early INTEGER, PRIMARY KEY(account,pool,start));
                """);
        }
        catch { db.Dispose(); throw; }
    }

    public void Dispose()
    {
        transaction?.Dispose();
        db.Dispose();
    }

    public void Begin() => transaction = db.BeginTransaction();
    public void Commit()
    {
        transaction!.Commit();
        transaction.Dispose();
        transaction = null;
    }

    SqliteCommand Command(string sql, params object?[] values)
    {
        var cmd = db.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = sql;
        Bind(cmd, values);
        return cmd;
    }

    static void Bind(SqliteCommand cmd, ReadOnlySpan<object?> values)
    {
        for (var i = 0; i < values.Length; i++)
        {
            var value = values[i] ?? DBNull.Value;
            if (i < cmd.Parameters.Count) cmd.Parameters[i].Value = value;
            else cmd.Parameters.AddWithValue("$" + i, value);
        }
    }

    void Execute(string sql, params object?[] values)
    {
        using var cmd = Command(sql, values);
        cmd.ExecuteNonQuery();
    }

    public Settings? LoadSettings()
    {
        using var cmd = Command("SELECT data FROM preferences WHERE id=1");
        if (cmd.ExecuteScalar() is not byte[] data) return null;
        return JsonSerializer.Deserialize(data, QuotaJson.Default.Settings) ?? throw new JsonException();
    }

    public void WriteSettings(Settings settings) =>
        Execute("INSERT OR REPLACE INTO preferences VALUES(1,$0)",
            JsonSerializer.SerializeToUtf8Bytes(settings, QuotaJson.Default.Settings));

    public void WriteWarmup(string account, WarmupRun run)
    {
        Execute("INSERT OR REPLACE INTO warmups VALUES($0,$1,$2,$3,$4,$5)",
            account, run.Time.UtcTicks, run.Options?.Model, run.Options?.Effort, run.Result, run.Automatic);
        Execute("""
            DELETE FROM warmups WHERE account=$0 AND started NOT IN
            (SELECT started FROM warmups WHERE account=$0 ORDER BY started DESC LIMIT $1)
            """, account, WarmupLog.Limit);
    }

    public WarmupRun[] Warmups(string account)
    {
        using var cmd = Command("""
            SELECT started,model,effort,result,automatic FROM warmups
            WHERE account=$0 ORDER BY started DESC LIMIT $1
            """, account, WarmupLog.Limit);
        using var r = cmd.ExecuteReader();
        List<WarmupRun> runs = [];
        while (r.Read())
            runs.Add(new(new DateTimeOffset(r.GetInt64(0), TimeSpan.Zero),
                r.IsDBNull(1) ? null : new(r.GetString(1), r.GetString(2)), r.GetString(3), r.GetBoolean(4)));
        return runs.ToArray();
    }

    public void ClearSessionData() => Execute("DELETE FROM files; DELETE FROM tokens; DELETE FROM local_limits;");

    static TokenCounts Counts(SqliteDataReader r) =>
        new(r.GetInt64(3), r.GetInt64(4), r.GetInt64(5), r.GetInt64(6), r.GetInt64(7));

    public FileProgress? Progress(string path)
    {
        using var cmd = Command("SELECT position,modified,created,total,input,cached,output,reasoning FROM files WHERE path=$0", path);
        using var r = cmd.ExecuteReader();
        return r.Read() ? new(r.GetInt64(0), r.GetInt64(1), r.GetInt64(2), Counts(r)) : null;
    }

    // Reuse the prepared statement and its parameters for every row in a session file.
    static void InsertRow(SqliteCommand cmd, params ReadOnlySpan<object?> values)
    {
        Bind(cmd, values);
        cmd.ExecuteNonQuery();
    }

    public void Save(FileInfo file, long position, TokenCounts counts, List<UsageEvent> events, List<LocalSnapshot> limits)
    {
        if (events.Count > 0)
        {
            using var tokens = Command("INSERT OR IGNORE INTO tokens VALUES($0,$1,$2,$3,$4,$5,$6,$7)");
            foreach (var e in events)
                InsertRow(tokens, e.Ticks, e.Counter, e.Time, e.Delta.Total, e.Delta.Input, e.Delta.Cached,
                    e.Delta.Output, e.Delta.Reasoning);
        }
        if (limits.Count > 0)
        {
            using var snapshots = Command("INSERT OR REPLACE INTO local_limits VALUES($0,$1,$2,$3,$4,$5,$6)");
            foreach (var s in limits)
                InsertRow(snapshots, s.Time.UtcTicks, s.Primary?.Minutes, s.Primary?.Reset, s.Primary?.Remaining,
                    s.Secondary?.Minutes, s.Secondary?.Reset, s.Secondary?.Remaining);
        }
        Execute("INSERT OR REPLACE INTO files VALUES($0,$1,$2,$3,$4,$5,$6,$7,$8)", file.FullName, position,
            file.LastWriteTimeUtc.Ticks, file.CreationTimeUtc.Ticks, counts.Total, counts.Input, counts.Cached, counts.Output, counts.Reasoning);
    }

    public long Sum(long start, long end)
    {
        using var cmd = Command("SELECT COALESCE(SUM(total),0) FROM tokens WHERE time >= $0 AND time < $1", start, end);
        return (long)cmd.ExecuteScalar()!;
    }

    static LocalSnapshot Snapshot(SqliteDataReader r)
    {
        LocalLimit? Slot(int i) => r.IsDBNull(i) ? null : new(r.GetInt32(i), r.GetInt64(i+1), r.GetDecimal(i+2));
        return new(new DateTimeOffset(r.GetInt64(0), TimeSpan.Zero), Slot(1), Slot(4));
    }

    public LocalSnapshot? Latest(long now)
    {
        using var cmd = Command("SELECT * FROM local_limits WHERE stamp < $0 ORDER BY stamp DESC LIMIT 1",
            DateTimeOffset.FromUnixTimeSeconds(now + 1).UtcTicks);
        using var r = cmd.ExecuteReader();
        return r.Read() ? Snapshot(r) : null;
    }

    static TrackedWindow Window(SqliteDataReader r) => new(r.GetInt32(2), r.GetInt64(3), r.GetInt64(4),
        r.GetInt64(5), r.GetDecimal(6), r.IsDBNull(7) ? null : r.GetInt64(7), r.GetBoolean(8));

    public TrackedWindow? Last(string account, string pool, bool closed)
    {
        using var cmd = Command("SELECT * FROM periods WHERE account=$0 AND pool=$1 AND (closed IS NOT NULL)=$2 ORDER BY start DESC LIMIT 1",
            account, pool, closed);
        using var r = cmd.ExecuteReader();
        return r.Read() ? Window(r) : null;
    }

    // Only authenticated CLI readings can open or close a tracked window.
    public void Observe(string account, Pool[] pools, long now)
    {
        Begin();
        foreach (var pool in pools)
        {
            if (pool.WindowMinutes is not int minutes || minutes <= 0 ||
                !(pool.Id.StartsWith("codex/primary/") || pool.Id.StartsWith("codex/secondary/"))) continue;
            Execute("INSERT OR REPLACE INTO observations VALUES($0,$1,$2,$3,$4,$5,$6)",
                account, pool.Id, now, minutes, pool.Reset, pool.Remaining, pool.FrozenSeconds != null);
            var old = Last(account, pool.Id, false);
            if (pool.Reset is not long end || end <= now || old?.LastSeen > now) continue;
            var start = end - minutes * 60L;
            var used = 100 - pool.Remaining;
            var idle = pool.FrozenSeconds.HasValue;
            if (old != null)
            {
                var rolled = old.Deadline <= now;
                var early = !rolled && end > old.Deadline + 5 && used < old.Used &&
                    start >= old.LastSeen - 5 && start < old.Deadline - 5;
                if (!rolled && !early)
                {
                    if (!idle && Math.Abs(end - old.Deadline) <= 5)
                        Execute("UPDATE periods SET seen=$0, used=$1 WHERE account=$2 AND pool=$3 AND closed IS NULL",
                            now, used, account, pool.Id);
                    continue;
                }
                var close = early ? Math.Clamp(start, old.LastSeen, now) : old.Deadline;
                Execute("UPDATE periods SET closed=$0, early=$1 WHERE account=$2 AND pool=$3 AND closed IS NULL",
                    close, early, account, pool.Id);
                start = Math.Max(start, close);
            }
            if (idle || start > now + 5) continue;
            Execute("INSERT OR IGNORE INTO periods VALUES($0,$1,$2,$3,$4,$5,$6,NULL,0)",
                account, pool.Id, minutes, start, end, now, used);
        }
        Commit();
    }

    public UsageHistory History(string? account)
    {
        List<UsageEvent> events = [];
        List<LocalSnapshot> limits = [];
        List<TrackedWindow> periods = [];
        using (var cmd = Command("SELECT * FROM tokens ORDER BY stamp"))
        using (var r = cmd.ExecuteReader())
            while (r.Read()) events.Add(new(r.GetInt64(2), r.GetInt64(0), r.GetInt64(1), Counts(r)));
        using (var cmd = Command("SELECT * FROM local_limits ORDER BY stamp"))
        using (var r = cmd.ExecuteReader())
            while (r.Read()) limits.Add(Snapshot(r));
        using (var cmd = Command("SELECT * FROM periods WHERE account=$0 ORDER BY start", account))
        using (var r = cmd.ExecuteReader())
            while (r.Read()) periods.Add(Window(r));
        return new(events.ToArray(), limits.ToArray(), periods.ToArray());
    }
}
