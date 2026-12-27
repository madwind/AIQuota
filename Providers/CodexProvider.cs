using System.Diagnostics;
using System.Text.Json;

namespace AIQuota;

record WarmupOptions(string Model, string Effort);
record WarmupModel(string Id, string[] Efforts)
{
    public string PreferredEffort => Efforts.Contains("low") ? "low" : Efforts[0];
    public override string ToString() => Id;
}

sealed class CodexProvider : IQuotaProvider, IWarmupProvider
{
    public string Name => "Codex";
    internal static bool Exhausted(Pool[] pools) => pools.Any(p => p.Remaining <= 0 &&
        (p.Id is "codex/primary" or "codex/secondary" ||
         p.Id.StartsWith("codex/primary/", StringComparison.Ordinal) ||
         p.Id.StartsWith("codex/secondary/", StringComparison.Ordinal)));

    internal static long? WarmupDeadline(Pool[] pools, long now)
    {
        var primary = pools.FirstOrDefault(p => p.Id.StartsWith("codex/primary/", StringComparison.Ordinal));
        if (primary is not { Remaining: 100, Reset: long end, WindowMinutes: int minutes }
            || minutes <= 0 || Exhausted(pools)) return null;
        // Allow for second-level timestamps and small clock differences.
        var expected = now + minutes * 60L;
        return end >= expected - 5 && end <= expected + 5 ? end : null;
    }

    public bool ReserveWarmup(Settings settings, Pool[] pools, long now)
    {
        if (!settings.CodexWarmup || settings.WarmupUntil > now ||
            WarmupDeadline(pools, now) is not long end) return false;
        settings.WarmupUntil = end;
        return true;
    }

    public const string WarmupMessage = "Reply only OK. Do not use tools.";


    public static WarmupOptions? AutomaticChoice(WarmupModel[] models, string? model, string? effort)
    {
        var selected = model == null ? models[^1] : models.FirstOrDefault(m => m.Id == model);
        if (selected == null || (effort != null && !selected.Efforts.Contains(effort))) return null;
        return new(selected.Id, effort ?? selected.PreferredEffort);
    }

    public async Task<WarmupOptions> AutomaticOptions(string? model, string? effort, CancellationToken token) =>
        AutomaticChoice(await Models(token), model, effort) ?? throw new WarmupSelectionUnavailableException();

    public Task WarmupAsync(CancellationToken token, WarmupOptions options) =>
        Cli.Execute("codex", WarmupArguments(options), token);

    static bool IsToken(string value) => value.Length > 0 && char.IsAsciiLetterOrDigit(value[0]) &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_');

    internal static string WarmupArguments(WarmupOptions options)
    {
        if (!IsToken(options.Model) || !IsToken(options.Effort)) throw new InvalidDataException();
        return "exec --ephemeral --ignore-user-config --skip-git-repo-check " +
            "--sandbox read-only --web-search disabled --no-subagents --no-read-memories " +
            $"--model {options.Model} --effort {options.Effort} \"{WarmupMessage}\"";
    }

    const string Server = "app-server --stdio -c analytics.enabled=false";

    public static Task<WarmupModel[]> Models(CancellationToken token) =>
        Cli.RunProcess("codex", Server, async (p, ct) => ParseModels(await Query(p, "model/list", ct)), token);

    internal static WarmupModel[] ParseModels(JsonElement result)
    {
        var models = new List<WarmupModel>();
        foreach (var item in result.GetProperty("data").EnumerateArray())
        {
            if (item.TryGetProperty("hidden", out var hidden) && hidden.ValueKind == JsonValueKind.True) continue;
            if (!item.TryGetProperty("model", out var id) || id.GetString() is not string name || !IsToken(name) ||
                !item.TryGetProperty("supportedReasoningEfforts", out var levels) || levels.ValueKind != JsonValueKind.Array)
                continue;
            var efforts = levels.EnumerateArray().Select(e => e.GetProperty("reasoningEffort").GetString())
                .OfType<string>().Where(IsToken).Distinct().ToArray();
            if (efforts.Length > 0) models.Add(new(name, efforts));
        }
        if (models.Count == 0) throw new InvalidDataException();
        return models.ToArray();
    }

    public Task<Pool[]> ReadAsync(CancellationToken token) =>
        Cli.Run("codex", Server, async (p, ct) => Parse(await Query(p, "account/rateLimits/read", ct)), token);

    static async Task<JsonElement> Query(Process p, string method, CancellationToken ct)
    {
        await p.StandardInput.WriteLineAsync("""{"id":0,"method":"initialize","params":{"clientInfo":{"name":"aiquota","title":"AIQuota","version":"1.0"}}}""");
        await Reply(p, 0, ct);
        await p.StandardInput.WriteLineAsync("""{"method":"initialized"}""");
        await p.StandardInput.WriteLineAsync($$$"""{"id":1,"method":"{{{method}}}","params":{}}""");
        return await Reply(p, 1, ct);
    }

    static async Task<JsonElement> Reply(Process p, int id, CancellationToken ct)
    {
        while (await p.StandardOutput.ReadLineAsync(ct) is { } line)
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.TryGetProperty("id", out var v) && v.ValueKind == JsonValueKind.Number && v.GetInt32() == id)
                return root.GetProperty("result").Clone();
        }
        throw new EndOfStreamException();
    }

    internal static Pool[] Parse(JsonElement result)
    {
        var pools = new List<Pool>();
        if (result.TryGetProperty("rateLimitsByLimitId", out var map) && map.ValueKind == JsonValueKind.Object)
            foreach (var pair in map.EnumerateObject()) Add(pair.Name, pair.Value);
        if (pools.Count == 0)
        {
            var single = result.GetProperty("rateLimits");
            Add(single.TryGetProperty("limitId", out var key) ? key.GetString() ?? "codex" : "codex", single);
        }
        return pools.ToArray();

        void Add(string key, JsonElement limit)
        {
            var label = limit.TryGetProperty("limitName", out var name) ? name.GetString() ?? key : key;
            foreach (var item in limit.EnumerateObject())
            {
                var slot = item.Name;
                var w = item.Value;
                if (w.ValueKind != JsonValueKind.Object) continue;
                long? reset = w.TryGetProperty("resetsAt", out var r) && r.ValueKind == JsonValueKind.Number ? r.GetInt64() : null;
                if (w.TryGetProperty("remainingPercent", out var remaining) &&
                    w.TryGetProperty("limit", out var cap) && cap.ToString() != "unlimited")
                {
                    pools.Add(new($"{key}/{slot}", $"{label} · {slot}", remaining.GetDecimal(), reset));
                    continue;
                }
                if (!w.TryGetProperty("usedPercent", out var used)) continue;
                int? minutes = w.TryGetProperty("windowDurationMins", out var m) && m.ValueKind == JsonValueKind.Number
                    ? m.GetInt32() : null;
                var duration = minutes is int value ? Duration(value) : slot;
                pools.Add(new($"{key}/{slot}/{duration}", $"{label} · {duration}", 100 - used.GetDecimal(), reset, minutes));
            }
        }
    }

    static string Duration(int minutes) => minutes % 1440 == 0 ? $"{minutes / 1440}d"
        : minutes % 60 == 0 ? $"{minutes / 60}h" : $"{minutes}m";
}
