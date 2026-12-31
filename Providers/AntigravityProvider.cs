using System.Text.Json;

namespace AIQuota;

sealed class AntigravityProvider : IQuotaProvider, IWarmupProvider
{
    public string Name => "Google Antigravity";
    public string AccentColor => "#658DE8";
    public string DisplayName => "Antigravity";
    public AgyTokens Tokens { get; } = new();

    public const string HistoryKey = "agy:local";
    public const string WarmupKey = "agy";
    public WarmupProfile Profile { get; } = new(
        WarmupKey, "Antigravity Warm-Up", "Automatic (low token usage)", "Could not load models. Check the AGY CLI and sign-in.",
        "Antigravity quota exhausted.",
        Models, DefaultModel);

    const string WarmupAgent = """
        ---
        name: aiquota-warmup
        description: Warmup
        mainAgent: true
        subagent: false
        excludeDefaultComponents: true
        inheritCustomizations: false
        inheritMcp: false
        tools: []
        skills: []
        ---
        # Reply
        Reply only OK.
        """;

    public static Task<WarmupModel[]> Models(CancellationToken token) =>
        Cli.RunProcess("agy", "models", async (p, ct) => ParseModels(await p.StandardOutput.ReadToEndAsync(ct)), token);

    internal static WarmupModel[] ParseModels(string output)
    {
        var choices = new List<WarmupOptions>();
        foreach (var line in output.Split('\n'))
        {
            var tab = line.IndexOf('\t');
            if (tab <= 0) continue;
            var id = line[..tab];
            if (!char.IsAsciiLetterOrDigit(id[0]) || id.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.'))) continue;
            var split = id.LastIndexOf('-');
            var level = id[(split + 1)..];
            choices.Add(split > 0 && level is "none" or "low" or "medium" or "high" or "xhigh" or "max"
                ? new(id[..split], level) : new(id, "default"));
        }
        if (choices.Count == 0) throw new InvalidDataException("No AGY models");
        return choices.GroupBy(c => c.Model).Select(g => new WarmupModel(g.Key, g.Select(c => c.Effort).Distinct().ToArray())).ToArray();
    }

    internal static string ModelId(WarmupOptions option) =>
        option.Effort == "default" ? option.Model : $"{option.Model}-{option.Effort}";

    internal static WarmupModel DefaultModel(WarmupModel[] models) =>
        models.FirstOrDefault(m => m.Id == "gemini-helium" && m.PreferredEffort is "low" or "none") ??
        models.FirstOrDefault(m => m.PreferredEffort == "none") ??
        models.FirstOrDefault(m => m.PreferredEffort == "low") ?? models[0];

    public Task<WarmupReply> WarmupAsync(CancellationToken token, WarmupOptions choice) =>
        Cli.Execute("agy", $"--agent aiquota-warmup --model {ModelId(choice)} --disable-slash-commands --output-format json --print \"{IWarmupProvider.Message}\"",
            async (p, ct) =>
            {
                using var doc = await JsonDocument.ParseAsync(p.StandardOutput.BaseStream, cancellationToken: ct);
                var summary = WarmupResult(doc.RootElement);
                return new WarmupReply(summary, summary);
            }, token, WarmupAgent);

    internal static string WarmupResult(JsonElement root)
    {
        var result = root.GetProperty("status").GetString() == "SUCCESS" &&
            string.Equals(root.GetProperty("response").GetString()?.Trim(), "OK", StringComparison.OrdinalIgnoreCase)
            ? "Warm-up complete" : "Unconfirmed";
        if (root.TryGetProperty("usage", out var usage) && WarmupLog.Usage(usage, "total_tokens",
            "input_tokens", "cache_read_tokens", "output_tokens", "thinking_tokens") is { } counts)
        {
            result += $" · {counts}";
        }
        return result;
    }

    public Task<Pool[]> ReadAsync(CancellationToken token) =>
        Cli.Run("agy", "usage --json", async (p, ct) =>
        {
            using var doc = await JsonDocument.ParseAsync(p.StandardOutput.BaseStream, cancellationToken: ct);
            return Parse(doc.RootElement);
        }, token);

    internal static Pool? WeeklyPool(Pool[] pools, long now)
    {
        Pool? weekly = null;
        foreach (var pool in pools)
        {
            if (pool.WindowMinutes != QuotaRules.WeeklyMinutes) continue;
            if (weekly != null) return null;
            weekly = pool;
        }
        return weekly?.Reset is long end && end > now &&
            end <= now + QuotaRules.WeeklySeconds + QuotaRules.ResetToleranceSeconds ? weekly : null;
    }

    internal static Pool[] Parse(JsonElement root)
    {
        if (root.GetProperty("status").GetString() != "SUCCESS") throw new InvalidDataException();
        var pools = new List<Pool>();
        var groups = root.GetProperty("command").GetProperty("data").GetProperty("groups");
        foreach (var group in groups.EnumerateArray())
        foreach (var b in group.GetProperty("buckets").EnumerateArray())
        {
            string groupName = group.GetProperty("name").ToString();
            var reset = b.TryGetProperty("reset_time", out var r) && r.ValueKind == JsonValueKind.String
                ? r.GetDateTimeOffset().ToUnixTimeSeconds() : (long?)null;
            var label = groupName.EndsWith(" Models", StringComparison.OrdinalIgnoreCase) ? groupName[..^7] : groupName;
            var weekly = b.TryGetProperty("window", out var window) && window.ValueEquals("weekly");
            var name = weekly ? $"{label} · Weekly" : $"{label} · {b.GetProperty("name")}";
            pools.Add(new($"{groupName}/{b.GetProperty("id")}", name,
                b.GetProperty("remaining_fraction").GetDecimal() * 100, reset, weekly ? QuotaRules.WeeklyMinutes : null));
        }
        return pools.ToArray();
    }
}
