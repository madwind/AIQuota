namespace AIQuota;

sealed class Reading
{
    const int QuotaMaxAgeSeconds = 90;
    readonly QuotaTracker quota = new();
    readonly WarmupRunner runner;
    string? account;

    public Reading(IQuotaProvider provider, string? historyKey = null, bool cliDetected = true)
    {
        Provider = provider;
        CliDetected = cliDetected;
        account = historyKey;
        runner = new(quota, historyKey == null ? [] : State.Warmups(historyKey));
    }

    public IQuotaProvider Provider { get; }
    public bool CliDetected { get; private set; }
    public Log.Category LogCategory => Provider is CodexProvider ? Log.Category.Codex : Log.Category.System;
    public Pool[] Pools => quota.Pools;
    readonly CodexTokens tokens = new();
    public string SessionHome => tokens.Home;
    public ResetNotice[] ResetNotices { get; set; } = [];
    public Pool[] DisplayPools => quota.DisplayPools;
    public Dictionary<string, TokenWindow> TokenWindows { get; private set; } = [];
    public bool IsStale => quota.IsStale;
    public bool WarmupBlocked => Provider is AntigravityProvider ? Pools.Any(p => p.Remaining <= 0) :
        Provider is CodexProvider && CodexPools.Exhausted(Pools);
    public bool AccountKnown => Provider is not CodexProvider || account != null;
    internal string? AccountKey => account;
    public bool QuotaUnavailable => Provider is CodexProvider or AntigravityProvider &&
        (IsStale || !AccountKnown || DateTimeOffset.UtcNow.ToUnixTimeSeconds() - quota.ObservedAt > QuotaMaxAgeSeconds ||
         (Provider is CodexProvider ? CodexProvider.Primary(Pools) == null : Pools.Length == 0));
    public WarmupStatus Availability => Provider is not IWarmupProvider ? WarmupStatus.Unsupported :
        Warming ? WarmupStatus.Running :
        WarmupBlocked ? WarmupStatus.Exhausted :
        QuotaUnavailable ? WarmupStatus.QuotaUnavailable : WarmupStatus.Ready;

    internal bool CanDispatch(string? current) =>
        current != null && current == account && !QuotaUnavailable && !WarmupBlocked;

    internal WarmupRun[] WarmupHistory => runner.WarmupHistory;
    internal void UseAccount(Settings settings, string? key, WarmupRun[]? history = null)
    {
        if (key != account)
        {
            quota.Clear();
            TokenWindows = [];
            runner.ResetHistory(history ?? []);
        }
        account = key;
        if (key != null) settings.SelectAccount(key);
    }
    public bool SuggestWarmup(Settings settings) => NeedsWarmup(settings) && !((IWarmupProvider)Provider).Profile.Read(settings).Enabled;
    public bool NeedsWarmup(Settings settings) => Provider is IWarmupProvider warmup && CanWarmUp &&
        quota.Candidates.Length > 0 && warmup.Pending(settings, quota.Candidates, quota.ObservedAt);

    internal void UpdatePools(Pool[] pools, long now) => quota.UpdatePools(pools, now, Provider is IWarmupProvider);
    internal bool ApplySnapshot(LocalSnapshot snapshot, long now) => quota.ApplySnapshot(snapshot, now, AccountKnown);

    public UsageSource CreateUsageSource()
    {
        if (Provider is AntigravityProvider agy)
            return new(Provider.DisplayName, CanRebuild: false, HasFiveHours: false, TracksQuota: false,
                "Weeks are estimated from the latest Antigravity reset.",
                (token, _, _) =>
                {
                    var end = AntigravityProvider.WeeklyPool(Pools, DateTimeOffset.UtcNow.ToUnixTimeSeconds())?.Reset;
                    return Task.Run(() => agy.Tokens.History(end, token), token);
                });

        if (Provider is not CodexProvider) throw new NotSupportedException(Provider.Name);
        var source = new CodexTokens();
        return new(Provider.DisplayName, CanRebuild: true, HasFiveHours: true, TracksQuota: true,
            "Quota is the last observed value. Tracked windows use the current account. Early reset times are approximate.",
            (token, import, rebuild) =>
            {
                var key = account;
                return Task.Run(() => source.History(token, key, import, rebuild), token);
            });
    }

    internal async Task<bool> ReadTokens(Settings settings, CancellationToken token, string[]? changed = null)
    {
        var pools = Pools;
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        try
        {
            var previous = pools.ToDictionary(p => p.Id, p => settings.Cycles.GetValueOrDefault(Provider.Name + "/" + p.Id)?.Notified);
            var key = account;
            var (windows, snapshot) = await Task.Run(() =>
            {
                lock (tokens)
                    return (tokens.Read(pools, previous, now, token, changed, key), tokens.Latest);
            }, token);
            if (Pools != pools || token.IsCancellationRequested) return false;
            var update = windows.Count != TokenWindows.Count || windows.Any(pair => TokenWindows.GetValueOrDefault(pair.Key) != pair.Value);
            TokenWindows = windows;
            if (settings.OtherAccounts.Count == 0 && snapshot != null)
                update |= ApplySnapshot(snapshot, now);
            return update;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return false; }
        catch (Exception ex)
        {
            Log.Info($"Codex local token counts unavailable ({ex.GetType().Name})");
            return false;
        }
    }

    public string QuotaStatus { get; private set; } = " · Loading";
    public Task? Running;
    public Task ManualWarmup { get; private set; } = Task.CompletedTask;
    public bool Busy => Refreshing || Warming;
    public bool Warming => runner.Warming;
    public bool CanWarmUp => Availability == WarmupStatus.Ready;
    public bool Refreshing;
    public long Due { get => quota.Due; private set => quota.Due = value; }
    public event Action? WarmupChanged
    {
        add => runner.Changed += value;
        remove => runner.Changed -= value;
    }
    public bool WarmupSaveFailed => runner.WarmupSaveFailed;

    bool SaveRun(Settings settings, WarmupRun run) => State.Save(settings, account, run);

    public void StartManualWarmup(Settings settings, CancellationToken token, WarmupOptions options)
    {
        if (CanWarmUp)
            ManualWarmup = WarmUpNow(settings, token, SaveRun, options);
    }

    public async Task WarmUpNow(Settings settings, CancellationToken token, Func<Settings, WarmupRun, bool> save, WarmupOptions options)
    {
        if (Provider is not IWarmupProvider warmup) return;
        await SendWarmup(warmup, settings, save, token, options);
    }

    internal Task<bool> SendWarmup(IWarmupProvider warmup, Settings settings, Func<Settings, WarmupRun, bool> save,
        CancellationToken token, WarmupOptions? options = null) =>
        runner.SendWarmup(this, warmup, settings, save, token, options);

    public async Task Refresh(Settings settings, CancellationToken token, Action quotaReady)
    {
        using var scope = new Log.Scope(LogCategory);
        var started = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var runsAtStart = runner.ManualRuns;
        try
        {
            Refreshing = true;
            Pool[] pools;
            WarmupRun[]? history = null;
            try
            {
                pools = await Task.Run(() => Provider.ReadAsync(token), token);
                CliDetected = true;
                if (Provider is CodexProvider { AccountKey: string key } && key != account)
                    history = await Task.Run(() => State.Warmups(key), token);
            }
            finally { Refreshing = false; }
            token.ThrowIfCancellationRequested();
            // A manual warm-up can finish while the older quota query is still in flight.
            var manualStarted = runner.ManualRuns != runsAtStart;
            if (Provider is CodexProvider codex)
            {
                if (Warming && account != codex.AccountKey)
                {
                    quota.IsStale = true;
                    Due = 0;
                    return;
                }
                UseAccount(settings, codex.AccountKey, history);
            }
            var followUp = manualStarted && !Warming ? Due : 0;
            UpdatePools(pools, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            if (followUp > 0) Due = Math.Min(Due, followUp);
            QuotaStatus = "";
            foreach (var pool in pools)
                Log.Info($"{Provider.Name} pool={pool.Id} remaining={pool.Remaining}% reset={pool.Reset} frozenSeconds={pool.FrozenSeconds}");
            if (!AccountKnown)
            {
                QuotaStatus = " · Account unavailable";
                return;
            }
            var changed = State.Observe(settings, Provider.Name, pools, started);
            Refreshing = true;
            try
            {
                // Keep token rows in the auto-sized overlay until their replacements are ready.
                quotaReady();
                if (Provider is CodexProvider)
                    await ReadTokens(settings, token);
                if (Provider is AntigravityProvider agy)
                {
                    var weekly = AntigravityProvider.WeeklyPool(pools, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                    if (weekly?.Reset is long end)
                    {
                        try
                        {
                            var usage = await Task.Run(() => agy.Tokens.History(end, token).WeeklyTokens(end), token);
                            TokenWindows = new() { [weekly.Id] = usage };
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException) { Log.Error("AGY local usage", ex); }
                    }
                    else TokenWindows = [];
                }
            }
            finally { Refreshing = false; }
            var saved = State.Save(settings);
            if (!saved) QuotaStatus = " · Save failed";
            else if (changed.Count > 0)
            {
                try { WindowsPlatform.Notify(settings, Provider.DisplayName, changed); }
                catch (Exception ex) { Log.Error($"{Provider.Name} notification", ex); QuotaStatus = " · Notification failed"; }
            }
            if (!manualStarted && saved && Provider is IWarmupProvider warmup)
                await SendWarmup(warmup, settings, SaveRun, token);
        }
        catch (Exception ex)
        {
            CliDetected = ex is not CliNotFoundException;
            if (CliDetected) Log.Error($"{Provider.Name} refresh cancelled={token.IsCancellationRequested}", ex);
            quota.IsStale = true;
            if (runner.ManualRuns == runsAtStart) Due = QuotaTracker.NextRefreshAt(Pools, started);
            QuotaStatus = Pools.Length > 0 ? " · Stale data" : ex switch
            {
                CliNotFoundException => " · CLI not found",
                OperationCanceledException => " · Timed out",
                _ => " · Query failed. Check sign-in."
            };
        }
    }
}
