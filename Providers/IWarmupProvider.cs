namespace AIQuota;

sealed class WarmupSelectionUnavailableException : Exception { }

record WarmupOptions(string Model, string Effort);
record WarmupModel(string Id, string[] Efforts)
{
    static readonly string[] EffortOrder = ["none", "minimal", "low", "medium", "high", "xhigh", "max", "ultra", "persistent"];
    public string PreferredEffort => EffortOrder.FirstOrDefault(Efforts.Contains) ?? Efforts[0];
    public override string ToString() => Id;
}

readonly record struct WarmupReply(string Display, string Stored)
{
    public static WarmupReply Exchange(string text, string? usage = null) =>
        new(WarmupLog.Exchange(text, usage: usage), WarmupLog.Exchange(text, forLog: true, usage: usage));
}

readonly record struct WarmupPreferences(bool Enabled, string? Model = null, string? Effort = null);

sealed record WarmupProfile(
    string Key, string Title, string AutomaticLabel, string LoadError, string ExhaustedMessage,
    Func<CancellationToken, Task<WarmupModel[]>> Models, Func<WarmupModel[], WarmupModel> DefaultModel)
{
    public WarmupPreferences Read(Settings settings) => settings.Warmups.GetValueOrDefault(Key);
    public void Write(Settings settings, WarmupPreferences preferences) => settings.Warmups[Key] = preferences;

    public WarmupOptions? Select(WarmupModel[] models, string? model, string? effort)
    {
        var selected = model == null ? DefaultModel(models) : models.FirstOrDefault(m => m.Id == model);
        if (selected == null || effort != null && !selected.Efforts.Contains(effort)) return null;
        return new(selected.Id, effort ?? selected.PreferredEffort);
    }
}

// A null reservation skips the request. Providers without deadlines need no callbacks.
sealed record WarmupReservation(Action? Rollback = null, Action? Confirm = null);

interface IWarmupProvider
{
    const string Message = "Reply OK";
    WarmupProfile Profile { get; }
    bool Pending(Settings settings, Pool[] candidates, long observedAt) =>
        candidates.Any(p => settings.WarmupDeadlines.GetValueOrDefault(Profile.Key + "/" + p.Id) <= observedAt);

    WarmupReservation? Reserve(Settings settings, Pool[] pools, long observedAt, bool automatic)
    {
        if (automatic && (!Profile.Read(settings).Enabled || !Pending(settings, pools, observedAt))) return null;
        var previous = settings.WarmupDeadlines;
        var deadlines = new Dictionary<string, long>(previous);
        foreach (var pool in pools)
        {
            var key = Profile.Key + "/" + pool.Id;
            if (pool.Reset is long end && end > observedAt)
                deadlines[key] = Math.Max(deadlines.GetValueOrDefault(key), end);
        }
        settings.WarmupDeadlines = deadlines;
        return new(() => settings.WarmupDeadlines = previous);
    }
    async Task<WarmupOptions> AutomaticOptions(string? model, string? effort, CancellationToken token) =>
        Profile.Select(await Profile.Models(token), model, effort) ?? throw new WarmupSelectionUnavailableException();
    Task<WarmupReply> WarmupAsync(CancellationToken token, WarmupOptions options);
}
