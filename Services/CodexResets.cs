using System.Text.Json;

namespace AIQuota;

sealed record ResetNotice(DateTimeOffset TargetTime, bool IsEstimated)
{
    const string Feed = "https://gpt-resets.com/api/v1/status";
    static readonly HttpClient Client = new()
    {
        Timeout = TimeSpan.FromSeconds(10),
        MaxResponseContentBufferSize = 256 * 1024
    };

    public static async Task<ResetNotice[]> Fetch(CancellationToken token)
    {
        var data = await Client.GetByteArrayAsync(Feed, token);
        return Parse(data, DateTimeOffset.UtcNow);
    }

    internal static ResetNotice[] Parse(ReadOnlyMemory<byte> data, DateTimeOffset now)
    {
        using var document = JsonDocument.Parse(data);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("data", out var status) ||
            status.ValueKind != JsonValueKind.Object)
            throw new JsonException("Missing reset status data");

        var notices = new List<ResetNotice>(2);
        Add("scheduled_reset", "scheduled_for", false);
        Add("active_watch", "expires_at", true);
        return notices.ToArray();

        void Add(string key, string field, bool estimated)
        {
            if (!status.TryGetProperty(key, out var entry) || entry.ValueKind != JsonValueKind.Object ||
                !entry.TryGetProperty("reset_type", out var type) || type.ValueKind != JsonValueKind.String ||
                !type.ValueEquals("full") || !entry.TryGetProperty(field, out var timestamp) ||
                timestamp.ValueKind != JsonValueKind.String || !timestamp.TryGetDateTimeOffset(out var target) ||
                target <= now)
                return;
            notices.Add(new(target.ToUniversalTime(), estimated));
        }
    }
}
