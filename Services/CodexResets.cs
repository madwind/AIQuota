using System.Text.Json;

namespace AIQuota;

sealed record ResetNotice(DateTimeOffset Time, bool Banked, bool Before)
{
    const string Feed = "https://raw.githubusercontent.com/vertopolkaLF/codex-minibar/main/data/codex-resets.json";
    static readonly HttpClient Client = new()
    {
        Timeout = TimeSpan.FromSeconds(15),
        MaxResponseContentBufferSize = 256 * 1024
    };

    public static async Task<ResetNotice[]> Fetch(CancellationToken token)
    {
        var data = await Client.GetByteArrayAsync(Feed, token);
        return Parse(data);
    }

    internal static ResetNotice[] Parse(ReadOnlyMemory<byte> data)
    {
        using var document = JsonDocument.Parse(data);
        var root = document.RootElement;
        if (root.GetProperty("schema_version").GetInt32() is not (1 or 2))
            throw new InvalidDataException("Unsupported reset feed version");

        var notices = new List<ResetNotice>();
        foreach (var entry in root.GetProperty("resets").EnumerateArray())
        {
            var type = entry.GetProperty("type").GetString();
            var timing = entry.TryGetProperty("timing", out var value) ? value.GetString() : "exact";
            if (type is not ("forced" or "banked") || timing is not ("exact" or "before"))
                continue;
            var time = entry.GetProperty("reset_at").GetDateTimeOffset();
            notices.Add(new(time, type == "banked", timing == "before"));
        }
        return notices.OrderBy(n => n.Time).ToArray();
    }
}
