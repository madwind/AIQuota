using System.Text.Json.Serialization;

namespace AIQuota;

record Pool(string Id, string Name, decimal Remaining, long? Reset, int? WindowMinutes = null)
{
    // A first full reading can show its deadline before it is safe to record a cycle.
    public long? FrozenSeconds { get; init; }
    public bool ResetPending { get; init; }

    public string Percent => Remaining switch
    {
        > 99 and < 100 => ">99%",
        > 0 and < 1 => "<1%",
        _ => $"{decimal.Floor(Remaining)}%"
    };
}

record Cycle(long? Reset, decimal Remaining, long? Notified);
record WarmupRun(DateTimeOffset Time, WarmupOptions? Options, string Result, bool Automatic = false);
record WarmupState(long Until, long WeeklyUntil = 0);
class Settings
{
    public int? X { get; set; }
    public int? Y { get; set; }
    public bool DockRight { get; set; } = true;
    public bool DockBottom { get; set; } = true;
    public bool Hidden { get; set; }
    public Dictionary<string, WarmupPreferences> Warmups { get; set; } = new();
    public Dictionary<string, long> WarmupDeadlines { get; set; } = new();
    public long WarmupUntil { get; set; }
    public long WeeklyWarmupUntil { get; set; }
    public string? WarmupAccount { get; set; }
    public Dictionary<string, WarmupState> OtherAccounts { get; set; } = new();
    public void SelectAccount(string key)
    {
        if (WarmupAccount == key) return;
        // Associate the legacy reservation with the first identified account.
        if (WarmupAccount != null)
        {
            OtherAccounts[WarmupAccount] = new(WarmupUntil, WeeklyWarmupUntil);
            OtherAccounts.Remove(key, out var state);
            WarmupUntil = state?.Until ?? 0;
            WeeklyWarmupUntil = state?.WeeklyUntil ?? 0;
            foreach (var id in Cycles.Keys.Where(k => k.StartsWith("Codex/", StringComparison.Ordinal)).ToArray())
                Cycles.Remove(id);
        }
        WarmupAccount = key;
    }
    public bool Toast { get; set; } = true;
    public bool Sound { get; set; } = true;
    public string Language { get; set; } = Localization.English;
    public string Theme { get; set; } = "System";
    public Dictionary<string, Cycle> Cycles { get; set; } = new();
}

// Read only during the upgrade from the original flat preferences.
record LegacyWarmups(bool CodexWarmup, string? AutomaticModel, string? AutomaticEffort,
    bool AgyWarmup, string? AgyModel, string? AgyEffort, WarmupRun[]? AgyHistory);

[JsonSerializable(typeof(LegacyWarmups))]
[JsonSerializable(typeof(Settings))]
partial class QuotaJson : JsonSerializerContext;
