using System.Text.Json;

namespace AIQuota;

sealed class AntigravityProvider : IQuotaProvider
{
    public string Name => "Google Antigravity";

    public Task<Pool[]> ReadAsync(CancellationToken token) =>
        Cli.Run("agy", "usage --json", async (p, ct) =>
        {
            using var doc = await JsonDocument.ParseAsync(p.StandardOutput.BaseStream, cancellationToken: ct);
            return Parse(doc.RootElement);
        }, token);

    internal static Pool[] Parse(JsonElement root)
    {
        if (root.GetProperty("status").GetString() != "SUCCESS") throw new InvalidDataException();
        var pools = new List<Pool>();
        foreach (var group in root.GetProperty("command").GetProperty("data").GetProperty("groups").EnumerateArray())
        foreach (var b in group.GetProperty("buckets").EnumerateArray())
        {
            string groupName = group.GetProperty("name").ToString();
            var reset = b.TryGetProperty("reset_time", out var r) && r.ValueKind == JsonValueKind.String
                ? r.GetDateTimeOffset().ToUnixTimeSeconds() : (long?)null;
            pools.Add(new($"{groupName}/{b.GetProperty("id")}", $"{groupName} · {b.GetProperty("name")}",
                b.GetProperty("remaining_fraction").GetDecimal() * 100, reset));
        }
        return pools.ToArray();
    }
}
