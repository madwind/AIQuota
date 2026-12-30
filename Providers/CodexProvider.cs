using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Security.Cryptography;
using System.Text;

namespace AIQuota;

sealed class CodexProvider : IQuotaProvider, IWarmupProvider
{
    public string? AccountKey { get; private set; }
    internal static Pool? Primary(Pool[] pools) => pools.FirstOrDefault(p =>
        p.Id == "codex/primary" || p.Id.StartsWith("codex/primary/", StringComparison.Ordinal));
    public string Name => "Codex";
    public Pool[] CountdownPools(Pool[] pools)
    {
        var windows = pools.Where(p => p.Id.StartsWith("codex/", StringComparison.Ordinal) &&
            p.WindowMinutes is 300 or 10080).ToArray();
        // A short reset alone cannot restore an exhausted weekly quota.
        var blocked = windows.FirstOrDefault(p => p.WindowMinutes == 10080 && p.Remaining <= 0);
        return blocked == null ? windows : [blocked];
    }

    internal static bool Exhausted(Pool[] pools) => pools.Any(p => p.Remaining <= 0 &&
        (p.Id is "codex/primary" or "codex/secondary" ||
         p.Id.StartsWith("codex/primary/", StringComparison.Ordinal) ||
         p.Id.StartsWith("codex/secondary/", StringComparison.Ordinal)));

    internal static Pool? Weekly(Pool[] pools) => pools.FirstOrDefault(p =>
        p.Id == "codex/secondary" || p.Id.StartsWith("codex/secondary/", StringComparison.Ordinal));

    internal static WarmupState? PendingWarmup(Settings settings, Pool[] pools, long now)
    {
        if (Exhausted(pools)) return null;
        long Deadline(Pool? pool, long reservedUntil)
        {
            if (reservedUntil > now || pool is not { Remaining: 100, Reset: long end, WindowMinutes: int minutes }
                || minutes <= 0) return 0;
            // Allow for second-level timestamps and small clock differences.
            var expected = now + minutes * 60L;
            return end >= expected - 5 && end <= expected + 5 ? end : 0;
        }
        var primary = Deadline(Primary(pools), settings.WarmupUntil);
        var weekly = Deadline(Weekly(pools), settings.WeeklyWarmupUntil);
        return primary == 0 && weekly == 0 ? null : new(primary, weekly);
    }

    public bool Pending(Settings settings, Pool[] candidates, long observedAt) =>
        PendingWarmup(settings, candidates, observedAt) != null;

    public bool ReserveWarmup(Settings settings, Pool[] pools, long now)
    {
        if (!Profile.Read(settings).Enabled || PendingWarmup(settings, pools, now) is not { } pending) return false;
        if (pending.Until > 0) settings.WarmupUntil = pending.Until;
        if (pending.WeeklyUntil > 0) settings.WeeklyWarmupUntil = pending.WeeklyUntil;
        return true;
    }

    public WarmupReservation? Reserve(Settings settings, Pool[] pools, long observedAt, bool automatic)
    {
        if (!automatic) return ReserveManual(settings, pools);
        var previous = (settings.WarmupUntil, settings.WeeklyWarmupUntil);
        // Model lookup latency must not shift the start of the window.
        if (!ReserveWarmup(settings, pools, observedAt)) return null;
        void Restore() => (settings.WarmupUntil, settings.WeeklyWarmupUntil) = previous;
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if ((settings.WarmupUntil != previous.WarmupUntil && settings.WarmupUntil > now) ||
            (settings.WeeklyWarmupUntil != previous.WeeklyWarmupUntil && settings.WeeklyWarmupUntil > now))
            return new(Restore);
        Restore();
        return null;
    }

    internal static WarmupReservation ReserveManual(Settings settings, Pool[] pools)
    {
        var previous = (settings.WarmupUntil, settings.WeeklyWarmupUntil);
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var reset = Primary(pools)?.Reset;
        if (reset <= now) reset = null;
        settings.WarmupUntil = Math.Max(previous.WarmupUntil, reset ?? now + 60);
        if (Weekly(pools)?.Reset is long weekly && weekly > now)
            settings.WeeklyWarmupUntil = Math.Max(previous.WeeklyWarmupUntil, weekly);
        void Extend() => settings.WarmupUntil = Math.Max(settings.WarmupUntil, DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 60);
        return new(() => (settings.WarmupUntil, settings.WeeklyWarmupUntil) = previous, reset == null ? Extend : null);
    }

    public const string WarmupKey = "codex";
    public WarmupProfile Profile { get; } = new(
        WarmupKey, "Codex Warm-Up", "Automatic (lightweight)", "Could not load models. Check the Codex CLI and sign-in.",
        "Warm-up unavailable while a Codex quota is empty.",
        Models, Lightweight);

    // model/list has no price field. Prefer known lightweight families, then the CLI list tail.
    internal static WarmupModel Lightweight(WarmupModel[] models) =>
        models.FirstOrDefault(m => m.Id.EndsWith("-luna", StringComparison.Ordinal)) ??
        models.FirstOrDefault(m => m.Id.EndsWith("-nano", StringComparison.Ordinal)) ??
        models.FirstOrDefault(m => m.Id.EndsWith("-mini", StringComparison.Ordinal) && m.PreferredEffort is "none" or "minimal" or "low") ??
        models[^1];

    public Task<WarmupReply> WarmupAsync(CancellationToken token, WarmupOptions options) =>
        Cli.Execute("codex", Server, (p, ct) => SendIsolated(p, options, ct), token);

    static bool IsToken(string value) => value.Length > 0 && char.IsAsciiLetterOrDigit(value[0]) &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_');

    internal static void ValidateOptions(WarmupOptions options)
    {
        if (!IsToken(options.Model) || !IsToken(options.Effort)) throw new InvalidDataException();
    }

    internal static JsonObject IsolatedThread(WarmupOptions options) => new()
    {
        ["model"] = options.Model, ["ephemeral"] = true, ["isolatedDynamicTools"] = true,
        ["baseInstructions"] = "", ["developerInstructions"] = "",
        ["dynamicTools"] = new JsonArray(), ["environments"] = new JsonArray()
    };

    static async Task<WarmupReply> SendIsolated(Process p, WarmupOptions options, CancellationToken ct)
    {
        string thread;
        try
        {
            ValidateOptions(options);
            var result = await Query(p, "thread/start", ct, IsolatedThread(options));
            var info = result.GetProperty("thread");
            if (!info.GetProperty("ephemeral").GetBoolean() || result.GetProperty("model").GetString() != options.Model)
                throw new InvalidDataException();
            thread = info.GetProperty("id").GetString() ?? throw new InvalidDataException();
            ct.ThrowIfCancellationRequested();
        }
        catch (Exception ex) { throw new WarmupStartException(ex); }

        var turn = new JsonObject
        {
            ["threadId"] = thread, ["effort"] = options.Effort,
            ["input"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = IWarmupProvider.Message, ["text_elements"] = new JsonArray() })
        };
        await p.StandardInput.WriteLineAsync(new JsonObject
        {
            ["id"] = 2, ["method"] = "turn/start", ["params"] = turn
        }.ToJsonString());
        var turnId = (await Reply(p, 2, ct)).GetProperty("turn").GetProperty("id").GetString();
        return await ReadWarmup(p.StandardOutput, thread, turnId ?? throw new InvalidDataException(), ct);
    }

    internal static async Task<WarmupReply> ReadWarmup(TextReader output, string thread, string turnId, CancellationToken ct)
    {
        string? reply = null;
        string? tokens = null;
        while (await output.ReadLineAsync(ct) is { } line)
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (!root.TryGetProperty("method", out var method) || !root.TryGetProperty("params", out var data) ||
                !data.TryGetProperty("threadId", out var id) || id.GetString() != thread) continue;
            if (method.ValueEquals("turn/completed"))
            {
                var turn = data.GetProperty("turn");
                if (turn.GetProperty("id").GetString() != turnId) continue;
                if (!turn.GetProperty("status").ValueEquals("completed") || string.IsNullOrWhiteSpace(reply))
                    throw new InvalidDataException();
                return new(reply.Trim(), tokens);
            }
            if (!data.TryGetProperty("turnId", out var current) || current.GetString() != turnId) continue;
            if (method.ValueEquals("item/completed"))
            {
                var item = data.GetProperty("item");
                if (item.GetProperty("type").ValueEquals("agentMessage")) reply = item.GetProperty("text").GetString();
            }
            else if (method.ValueEquals("thread/tokenUsage/updated") && data.TryGetProperty("tokenUsage", out var usage)
                && usage.ValueKind == JsonValueKind.Object)
            {
                // The ephemeral thread contains only this warm-up, possibly with multiple calls.
                string? Counts(string scope) => usage.TryGetProperty(scope, out var counts)
                    ? WarmupLog.Usage(counts, "totalTokens", "inputTokens", "cachedInputTokens",
                        "outputTokens", "reasoningOutputTokens") : null;
                tokens = Counts("total") ?? Counts("last") ?? tokens;
            }
        }
        throw new EndOfStreamException();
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

    internal static string? Identify(JsonElement result)
    {
        if (!result.TryGetProperty("account", out var account) || account.ValueKind != JsonValueKind.Object ||
            !account.TryGetProperty("email", out var address) || string.IsNullOrWhiteSpace(address.GetString())) return null;
        var workspace = account.TryGetProperty("workspaceName", out var name) ? name.GetString() : null;
        var identity = address.GetString()!.Trim().ToLowerInvariant() + "\n" + workspace;
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
    }

    internal static Task<string?> CurrentAccount(CancellationToken token) =>
        Cli.RunProcess("codex", Server, async (p, ct) => Identify(await Query(p, "account/read", ct)), token);

    public async Task<Pool[]> ReadAsync(CancellationToken token)
    {
        string? key = null;
        var pools = await Cli.Run("codex", Server, async (p, ct) =>
        {
            var result = await Query(p, "account/rateLimits/read", ct);
            await p.StandardInput.WriteLineAsync("""{"id":2,"method":"account/read","params":{"refreshToken":false}}""");
            try { key = Identify(await Reply(p, 2, ct)); }
            catch (KeyNotFoundException) { Log.Info("Account identity unavailable"); }
            return Parse(result);
        }, token);
        AccountKey = key;
        return pools;
    }

    static async Task<JsonElement> Query(Process p, string method, CancellationToken ct, JsonObject? parameters = null)
    {
        async Task Send(string request)
        {
            await p.StandardInput.WriteLineAsync(request);
            Log.Info($"Codex pid={p.Id} >> {request}");
        }
        await Send(parameters != null ? """{"id":0,"method":"initialize","params":{"clientInfo":{"name":"aiquota","version":"1.0"},"capabilities":{"experimentalApi":true}}}""" :
            """{"id":0,"method":"initialize","params":{"clientInfo":{"name":"aiquota","title":"AIQuota","version":"1.0"}}}""");
        await Reply(p, 0, ct);
        await Send("""{"method":"initialized"}""");
        await Send(new JsonObject { ["id"] = 1, ["method"] = method, ["params"] = parameters ?? new JsonObject() }.ToJsonString());
        return await Reply(p, 1, ct);
    }

    static async Task<JsonElement> Reply(Process p, int id, CancellationToken ct)
    {
        while (await p.StandardOutput.ReadLineAsync(ct) is { } line)
        {
            using var doc = CodexLog.Response(p.Id, line);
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
                if (w.TryGetProperty("limit", out var cap) && cap.ToString() == "unlimited") continue;
                decimal left;
                if (w.TryGetProperty("remainingPercent", out var remaining) && remaining.ValueKind == JsonValueKind.Number)
                    left = remaining.GetDecimal();
                else if (w.TryGetProperty("usedPercent", out var used)) left = 100 - used.GetDecimal();
                else continue;
                int? minutes = w.TryGetProperty("windowDurationMins", out var m) && m.ValueKind == JsonValueKind.Number
                    ? m.GetInt32() : null;
                var duration = minutes is int value ? Duration(value) : slot;
                pools.Add(new(minutes == null ? $"{key}/{slot}" : $"{key}/{slot}/{duration}", $"{label} · {duration}", left, reset, minutes));
            }
        }
    }

    static string Duration(int minutes) => minutes % 1440 == 0 ? $"{minutes / 1440}d"
        : minutes % 60 == 0 ? $"{minutes / 60}h" : $"{minutes}m";
}
