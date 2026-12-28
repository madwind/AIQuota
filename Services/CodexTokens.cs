using System.Text.Json;

namespace AIQuota;

record TokenWindow(long? Current, long? Previous, long? PreviousEnd);
record LocalLimit(int Minutes, long Reset, decimal Remaining);
record LocalSnapshot(DateTimeOffset Time, LocalLimit? Primary, LocalLimit? Secondary)
{
    public static LocalSnapshot? Parse(JsonElement payload, DateTimeOffset time)
    {
        if (!payload.TryGetProperty("rate_limits", out var limits) || limits.ValueKind != JsonValueKind.Object ||
            !limits.TryGetProperty("limit_id", out var id) || id.ValueKind != JsonValueKind.String || !id.ValueEquals("codex")) return null;
        LocalLimit? Limit(string name)
        {
            if (!limits.TryGetProperty(name, out var slot) || slot.ValueKind != JsonValueKind.Object ||
                !slot.TryGetProperty("window_minutes", out var duration) || duration.ValueKind != JsonValueKind.Number ||
                !duration.TryGetInt32(out var minutes) || minutes <= 0 ||
                !slot.TryGetProperty("resets_at", out var end) || end.ValueKind != JsonValueKind.Number ||
                !end.TryGetInt64(out var reset) || reset <= time.ToUnixTimeSeconds() ||
                !slot.TryGetProperty("used_percent", out var percent) || percent.ValueKind != JsonValueKind.Number ||
                !percent.TryGetDecimal(out var used) || used is < 0 or > 100)
                return null;
            return new(minutes, reset, 100 - used);
        }
        var primary = Limit("primary");
        var secondary = Limit("secondary");
        return primary == null && secondary == null ? null : new(time, primary, secondary);
    }
}

// Only timestamps, counters and file positions survive a refresh.
sealed class CodexTokens(string? home = null)
{
    static readonly object Gate = new();
    readonly string database = home == null ? UsageStore.DefaultPath : UsageStore.ResolvePath(home);
    public int FilesRead { get; private set; }
    readonly byte[] buffer = new byte[65536];
    public string Home { get; } = (home ?? Environment.GetEnvironmentVariable("CODEX_HOME")) is { } path &&
        !string.IsNullOrWhiteSpace(path) ? path : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
    public LocalSnapshot? Latest { get; private set; }

    public Dictionary<string, TokenWindow> Read(Pool[] pools, Dictionary<string, long?> previous,
        long now, CancellationToken token, string[]? changed = null, string? account = null)
    {
        lock (Gate)
        {
            using var db = new UsageStore(database);
            if (changed == null && account != null) db.Observe(account, pools, now);
            Scan(db, token, changed);
            Latest = db.Latest(now);
            var result = new Dictionary<string, TokenWindow>();
            foreach (var pool in pools)
            {
                if (pool.WindowMinutes is not int minutes || minutes <= 0 ||
                    !(pool.Id.StartsWith("codex/primary/") || pool.Id.StartsWith("codex/secondary/"))) continue;
                var length = minutes * 60L;
                var archived = account == null ? null : db.Last(account, pool.Id, true);
                var prior = archived?.Closed ?? previous.GetValueOrDefault(pool.Id);
                long? current = pool.FrozenSeconds == null && pool.Reset is long end && end > now && end - length <= now
                    ? db.Sum(end - length, now + 1) : null;
                var past = prior is long last ? db.Sum(archived?.Start ?? last - length, last) : 0;
                result[pool.Id] = new(current, past > 0 ? past : null, prior);
            }
            return result;
        }
    }

    public UsageHistory History(CancellationToken token, string? account = null, bool import = true, bool rebuild = false)
    {
        lock (Gate)
        {
            using var db = new UsageStore(database);
            if (import || rebuild) Scan(db, token, null, rebuild);
            return db.History(account);
        }
    }

    void Scan(UsageStore db, CancellationToken token, string[]? changed, bool rebuild = false)
    {
        FilesRead = 0;
        var files = changed != null ? changed.Select(path => new FileInfo(path)) :
            new[] { "sessions", "archived_sessions" }.Select(name => Path.Combine(Home, name))
                .Where(Directory.Exists).SelectMany(path => new DirectoryInfo(path).EnumerateFiles("*.jsonl", SearchOption.AllDirectories));
        // Stage only parsed counters. Keep the write transaction short so that
        // saving preferences and warm-up reservations needn't wait for disk scans.
        List<(FileInfo File, Session Session)> pending = [];
        foreach (var file in files)
        {
            token.ThrowIfCancellationRequested();
            if (!file.Exists && !rebuild) continue;
            var prior = rebuild ? null : db.Progress(file.FullName);
            if (prior != null && (file.Length < prior.Offset || file.CreationTimeUtc.Ticks != prior.Created ||
                file.Length == prior.Offset && file.LastWriteTimeUtc.Ticks != prior.Modified)) prior = null;
            if (file.Length == (prior?.Offset ?? 0)) continue;
            var session = new Session(prior);
            try
            {
                session.Append(file, buffer, token);
                FilesRead++;
            }
            catch (Exception ex) when (!rebuild && ex is (IOException or UnauthorizedAccessException))
            {
                Log.Info($"Skipping unavailable session ({ex.GetType().Name})");
                continue;
            }
            pending.Add((file, session));
        }
        token.ThrowIfCancellationRequested();
        if (rebuild && !pending.Any(p => p.Session.Events.Count > 0))
            throw new InvalidDataException("No session usage to rebuild");
        if (pending.Count == 0) return;
        db.Begin();
        if (rebuild) db.ClearSessionData();
        foreach (var (file, session) in pending)
        {
            token.ThrowIfCancellationRequested();
            db.Save(file, session.Offset, session.Total, session.Events, session.Snapshots);
        }
        token.ThrowIfCancellationRequested();
        db.Commit();
    }

    sealed class Session(FileProgress? prior)
    {
        public long Offset = prior?.Offset ?? 0;
        public TokenCounts Total = prior?.Counts ?? default;
        public readonly List<UsageEvent> Events = [];
        public readonly List<LocalSnapshot> Snapshots = [];

        public void Append(FileInfo file, byte[] buffer, CancellationToken token)
        {
            using var input = file.Open(FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            input.Position = Offset;
            // Large chat/tool records can be skipped without allocating a string for each one.
            var used = 0;
            var skip = false;
            while (input.Position < file.Length)
            {
                token.ThrowIfCancellationRequested();
                var read = input.Read(buffer, used, (int)Math.Min(buffer.Length - used, file.Length - input.Position));
                if (read == 0) break;
                var remaining = buffer.AsSpan(0, used + read);
                while (remaining.IndexOf((byte)'\n') is int i && i >= 0)
                {
                    if (!skip) Parse(remaining[..i]);
                    skip = false;
                    remaining = remaining[(i + 1)..];
                    Offset = input.Position - remaining.Length;
                }
                // Leave any unfinished line for the next refresh.
                skip |= remaining.Length == buffer.Length;
                used = skip ? 0 : remaining.Length;
                if (!skip) remaining.CopyTo(buffer);
            }
        }

        void Parse(ReadOnlySpan<byte> line)
        {
            if (line.IndexOf("\"token_count\""u8) < 0) return;
            try
            {
                var root = JsonElement.Parse(line);
                if (!root.TryGetProperty("type", out var type) || !type.ValueEquals("event_msg") ||
                    !root.TryGetProperty("payload", out var payload) ||
                    !payload.TryGetProperty("type", out var kind) || !kind.ValueEquals("token_count") ||
                    !root.TryGetProperty("timestamp", out var stamp) || !stamp.TryGetDateTimeOffset(out var time)) return;
                if (LocalSnapshot.Parse(payload, time) is { } snapshot)
                {
                    Snapshots.Add(snapshot);
                }
                if (!payload.TryGetProperty("info", out var info) || info.ValueKind != JsonValueKind.Object ||
                    !info.TryGetProperty("total_token_usage", out var usage) ||
                    !usage.TryGetProperty("total_tokens", out var count) || !count.TryGetInt64(out var next) || next < 0)
                    return;
                // Rate-limit updates can repeat the same cumulative counter.
                long Field(string name) => usage.TryGetProperty(name, out var field) &&
                    field.ValueKind == JsonValueKind.Number && field.TryGetInt64(out var value) && value >= 0 ? value : 0;
                var current = new TokenCounts(next, Field("input_tokens"), Field("cached_input_tokens"),
                    Field("output_tokens"), Field("reasoning_output_tokens"));
                var delta = current.ChangeFrom(Total);
                Total = current;
                if (delta.Total > 0) Events.Add(new(time.ToUnixTimeSeconds(), time.UtcTicks, next, delta));
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException) { }
        }
    }
}
