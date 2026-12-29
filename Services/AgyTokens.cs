using Microsoft.Data.Sqlite;

namespace AIQuota;

// AGY CLI 1.6 stores per-generation counters in steps.metadata. Never read step_payload.
sealed class AgyTokens(string? directory = null)
{
    readonly string home = directory ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        ".gemini", "antigravity-cli", "conversations");
    readonly Dictionary<string, (long Modified, long Length, UsageEvent[] Events)> cache = new();

    public UsageHistory History(long? weeklyEnd, CancellationToken token)
    {
        lock (cache)
        {
            if (!Directory.Exists(home)) return new([], [], agyWeeklyEnd: weeklyEnd);
            var files = Directory.GetFiles(home, "*.db").ToHashSet();
            foreach (var removed in cache.Keys.Except(files).ToArray()) cache.Remove(removed);
            List<UsageEvent> events = [];
            foreach (var file in files)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    var info = new FileInfo(file);
                    var modified = info.LastWriteTimeUtc.Ticks;
                    var length = info.Length;
                    if (!cache.TryGetValue(file, out var entry) || entry.Modified != modified ||
                        entry.Length != length || File.Exists(file + "-wal"))
                    {
                        entry = (modified, length, Read(file, token));
                        cache[file] = entry;
                    }
                    events.AddRange(entry.Events);
                }
                catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
                {
                    Log.Info($"Skipping AGY session ({ex.GetType().Name})");
                    if (cache.TryGetValue(file, out var last)) events.AddRange(last.Events);
                }
            }
            return new(events.OrderBy(e => e.Time).ToArray(), [], agyWeeklyEnd: weeklyEnd);
        }
    }

    static UsageEvent[] Read(string file, CancellationToken token)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = file, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 1
        }.ToString());
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT metadata FROM steps WHERE step_type=15 AND typeof(metadata)='blob' AND length(metadata)<=1048576";
        using var rows = command.ExecuteReader();
        List<UsageEvent> events = [];
        while (rows.Read())
        {
            token.ThrowIfCancellationRequested();
            if (Parse((byte[])rows[0]) is { } item) events.Add(item);
        }
        return events.ToArray();
    }

    internal static UsageEvent? Parse(ReadOnlySpan<byte> metadata)
    {
        try
        {
            long time = 0, input = 0, output = 0, cached = 0, reasoning = 0;
            while (!metadata.IsEmpty)
            {
                var tag = Varint(ref metadata);
                var data = Field(ref metadata, tag, out _);
                if (tag is not (10 or 74)) continue; // created_at (1), model_usage (9)
                while (!data.IsEmpty)
                {
                    var key = Varint(ref data);
                    Field(ref data, key, out var number);
                    switch (tag, key)
                    {
                        case (10, 8): time = number; break;
                        case (74, 16): input = number; break;
                        case (74, 24): output = number; break;
                        case (74, 40): cached = number; break;
                        case (74, 72): reasoning = number; break;
                    }
                }
            }
            if (time is <= 0 or > 253402214399 || input + output + cached <= 0 ||
                input > int.MaxValue || cached > int.MaxValue || output > int.MaxValue || reasoning > output) return null;
            // AGY reports cache reads separately. Thinking is already included in output.
            return new(time, 0, 0, new(input + cached + output, input + cached, cached, output, reasoning));
        }
        catch (InvalidDataException) { return null; }
    }

    static long Varint(ref ReadOnlySpan<byte> data)
    {
        long value = 0;
        for (var shift = 0; shift < 63 && !data.IsEmpty; shift += 7)
        {
            var b = data[0];
            data = data[1..];
            value |= (long)(b & 127) << shift;
            if (b < 128) return value;
        }
        throw new InvalidDataException();
    }

    static ReadOnlySpan<byte> Field(ref ReadOnlySpan<byte> data, long tag, out long number)
    {
        number = 0;
        if (tag < 8) throw new InvalidDataException();
        if ((tag & 7) == 0) { number = Varint(ref data); return []; }
        var size = (tag & 7) switch
        {
            1 => 8, 2 => Varint(ref data), 5 => 4, _ => throw new InvalidDataException()
        };
        if (size > data.Length) throw new InvalidDataException();
        var bytes = data[..(int)size];
        data = data[(int)size..];
        return bytes;
    }
}
