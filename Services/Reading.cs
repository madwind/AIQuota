namespace AIQuota;

sealed class Reading(IQuotaProvider provider, string? historyKey = null)
{
    public IQuotaProvider Provider { get; } = provider;
    public Log.Category LogCategory => Provider is CodexProvider ? Log.Category.Codex : Log.Category.System;
    public Pool[] Pools { get; private set; } = [];
    readonly CodexTokens tokens = new();
    public string SessionHome => tokens.Home;
    Pool[]? localPools;
    public ResetNotice[] ResetNotices { get; set; } = [];
    public Pool[] DisplayPools => localPools ?? Pools;
    public Dictionary<string, TokenWindow> TokenWindows { get; private set; } = [];
    long observedAt;
    Pool[] candidates = [];
    public bool IsStale { get; private set; }
    public bool WarmupBlocked => Provider is AntigravityProvider ? Pools.Any(p => p.Remaining <= 0) :
        Provider is CodexProvider && CodexProvider.Exhausted(Pools);
    string? account = historyKey;
    public bool AccountKnown => Provider is not CodexProvider || account != null;
    public bool QuotaUnavailable => Provider is CodexProvider or AntigravityProvider &&
        (IsStale || !AccountKnown || DateTimeOffset.UtcNow.ToUnixTimeSeconds() - observedAt > 90 ||
         (Provider is CodexProvider ? CodexProvider.Primary(Pools) == null : Pools.Length == 0));
    internal WarmupRun[] WarmupHistory { get; private set; } = historyKey == null ? [] : State.Warmups(historyKey);
    internal void UseAccount(Settings settings, string? key, WarmupRun[]? history = null)
    {
        if (key != account)
        {
            localPools = null;
            Pools = [];
            candidates = [];
            TokenWindows = [];
            WarmupHistory = history ?? [];
        }
        account = key;
        if (key != null) settings.SelectAccount(key);
    }
    public bool SuggestWarmup(Settings settings) => NeedsWarmup(settings) && !((IWarmupProvider)Provider).Profile.Read(settings).Enabled;
    public bool NeedsWarmup(Settings settings) => Provider is IWarmupProvider warmup && CanWarmUp &&
        candidates.Length > 0 && warmup.Pending(settings, candidates, observedAt);

    static long NextRefresh(Pool[] pools, long now)
    {
        var due = now + 60;
        foreach (var pool in pools)
            if (pool.Reset is long reset && reset > now && reset < due)
                due = reset;
        return due;
    }

    internal void UpdatePools(Pool[] pools, long now)
    {
        localPools = null;
        Due = NextRefresh(pools, now);
        List<Pool> sliding = [];
        if (Provider is IWarmupProvider)
        {
            for (var i = 0; i < pools.Length; i++)
            {
                var pool = pools[i] = pools[i] with { FrozenSeconds = null, ResetPending = false };
                if (pool.Remaining != 100 || pool.Reset is not long end || end <= now) continue;
                var previous = Pools.FirstOrDefault(p => p.Id == pool.Id && p.WindowMinutes == pool.WindowMinutes);
                var left = end - now;
                var elapsed = now - observedAt;
                // Compare raw deadlines before rounding the displayed duration for CLI latency.
                if (previous is { Remaining: 100, Reset: long prior } && prior > now)
                {
                    if (end == prior) continue;
                    if (elapsed >= 10 && end > prior && Math.Abs((end - prior) - elapsed) <= 5)
                        sliding.Add(pool);
                    else if (left < prior - observedAt) continue;
                }
                else
                {
                    // Only the first full reading in this window schedules a fast recheck.
                    pool = pool with { ResetPending = true };
                    Due = Math.Min(Due, now + 10);
                }
                if (pool.WindowMinutes is > 0 and int minutes && Math.Abs(left - minutes * 60L) <= 5)
                    left = minutes * 60L;
                pools[i] = pool with { FrozenSeconds = left };
            }
        }
        candidates = sliding.ToArray();
        Pools = pools;
        IsStale = false;
        observedAt = now;
    }

    internal bool ApplySnapshot(LocalSnapshot snapshot, long now)
    {
        // A session log does not identify the signed-in account. Keep CLI data authoritative.
        var time = snapshot.Time.ToUnixTimeSeconds();
        if (!AccountKnown || IsStale || time <= observedAt || time > now || time < now - 60) return false;
        var display = DisplayPools.ToArray();
        for (var i = 0; i < display.Length; i++)
        {
            var pool = display[i];
            var limit = pool.Id.StartsWith("codex/primary/", StringComparison.Ordinal) ? snapshot.Primary :
                pool.Id.StartsWith("codex/secondary/", StringComparison.Ordinal) ? snapshot.Secondary : null;
            if (limit == null || limit.Minutes != pool.WindowMinutes || limit.Reset <= now) continue;
            if (pool.Reset is not long reset || Math.Abs(limit.Reset - reset) > 5 ||
                pool.FrozenSeconds != null || limit.Remaining > display[i].Remaining)
            {
                var oldDue = Due;
                Due = Math.Min(Due, now);
                return Due != oldDue;
            }
            display[i] = pool with { Remaining = limit.Remaining };
        }
        if (display.SequenceEqual(DisplayPools)) return false;
        localPools = display;
        return true;
    }

    public UsageSource CreateUsageSource()
    {
        if (Provider is AntigravityProvider agy)
            return new(Provider.DisplayName, CanRebuild: false, HasFiveHours: false, TracksQuota: false,
                "Weeks are estimated from the latest Antigravity reset.",
                (token, _, _) =>
                {
                    var end = Pools.FirstOrDefault(p => p.WindowMinutes == 10080)?.Reset;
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

    public string Status { get; private set; } = " · Loading";
    public Task? Running;
    public Task ManualWarmup { get; private set; } = Task.CompletedTask;
    public bool Busy => Refreshing || Warming;
    int warming;
    public bool Warming => Volatile.Read(ref warming) != 0;
    public bool CanWarmUp => Provider is IWarmupProvider && !Warming && !WarmupBlocked && !QuotaUnavailable;
    public bool Refreshing;
    int manualRuns;
    public long Due;
    public event Action? WarmupChanged;
    public string? WarmupProgress { get; private set; }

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

    internal async Task<bool> SendWarmup(IWarmupProvider warmup, Settings settings, Func<Settings, WarmupRun, bool> save,
        CancellationToken token, WarmupOptions? options = null)
    {
        // Both entry points must acquire the slot before changing the reservation or history.
        if (!CanWarmUp || token.IsCancellationRequested) return false;
        if (options == null && (!warmup.Profile.Read(settings).Enabled || !NeedsWarmup(settings))) return false;
        if (Interlocked.CompareExchange(ref warming, 1, 0) != 0) return false;
        try
        {
            if (options != null)
            {
                manualRuns++;
                Status = "";
            }
            return await ExecuteWarmup(warmup, settings, save, token, options);
        }
        finally
        {
            WarmupProgress = null;
            Volatile.Write(ref warming, 0);
            WarmupChanged?.Invoke();
        }
    }

    async Task<bool> ExecuteWarmup(IWarmupProvider warmup, Settings settings, Func<Settings, WarmupRun, bool> save,
        CancellationToken token, WarmupOptions? options)
    {
        using var scope = new Log.Scope(Log.Category.Warmup);
        var automatic = options == null;
        var mode = automatic ? "Automatic" : "Manual";
        var time = DateTimeOffset.UtcNow;
        WarmupReservation? reservation = null;
        var previous = Status;
        var dispatched = false;
        var originalHistory = WarmupHistory;
        var earlier = originalHistory.Take(WarmupLog.Limit - 1).ToArray();
        WarmupRun Record(string result, string? logged = null)
        {
            var run = new WarmupRun(time, options, result, automatic);
            WarmupHistory = [run, .. earlier];
            Log.Warmup($"{mode} warm-up finished: {logged ?? result}");
            return logged == null ? run : run with { Result = logged };
        }
        void Progress(string message)
        {
            WarmupHistory = [new(time, options, message, automatic), .. earlier];
            WarmupProgress = options is null ? $"{mode} · {message}" :
                $"{mode} · {options.Model} · {options.Effort} · {message}";
            WarmupChanged?.Invoke();
        }
        void Finish(string result, string? logged = null)
        {
            if (!dispatched) reservation?.Rollback?.Invoke();
            else
            {
                reservation?.Confirm?.Invoke();
                Due = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 10;
            }
            var run = Record(result, logged);
            Status = logged != null ? previous : previous + " · " + result;
            if (!save(settings, run)) Status += " · Save failed";
        }
        Status = " · Warming up…";
        try
        {
            if (options == null)
            {
                var (_, model, effort) = warmup.Profile.Read(settings);
                if (model == null) effort = null;
                Progress("Loading models…");
                options = await Task.Run(() => warmup.AutomaticOptions(model, effort, token), token);
            }
            token.ThrowIfCancellationRequested();
            if (warmup is CodexProvider)
            {
                Progress("Verifying account…");
                var current = await CodexProvider.CurrentAccount(token);
                if (current == null || current != account || QuotaUnavailable || WarmupBlocked)
                {
                    IsStale = true;
                    Due = 0;
                    Finish("Skipped · Refresh required");
                    return false;
                }
                CodexProvider.ValidateOptions(options);
            }
            token.ThrowIfCancellationRequested();
            reservation = warmup.Reserve(settings, automatic ? candidates : Pools, observedAt, automatic);
            if (reservation == null)
            {
                Status = previous;
                WarmupHistory = originalHistory;
                return false;
            }
            // Keep a recovery entry on disk if the process exits before a reply arrives.
            if (!save(settings, new(time, options, "Unconfirmed", automatic)))
            {
                reservation.Rollback?.Invoke();
                Record("Skipped · Save failed");
                Status = " · Save failed, warm-up skipped";
                return false;
            }
            Log.Warmup($"{mode} warm-up sending model={options.Model} effort={options.Effort}");
            Progress("Sending…");
            token.ThrowIfCancellationRequested();
            var reply = await Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                dispatched = true;
                return warmup.WarmupAsync(token, options);
            }, token);
            if (reply.Summary is { } summary) Finish(summary);
            else Finish(WarmupLog.Exchange(reply.Text, usage: reply.Usage),
                WarmupLog.Exchange(reply.Text, forLog: true, usage: reply.Usage));
            return true;
        }
        catch (Exception ex)
        {
            Log.Error($"{mode} warm-up", ex);
            if (ex is FileNotFoundException or WarmupStartException) dispatched = false;
            Finish(dispatched ? "Unconfirmed" :
                ex is WarmupSelectionUnavailableException ? "Skipped · Selection unavailable" :
                ex is OperationCanceledException ? "Cancelled" :
                options == null ? "Model lookup failed" : "Failed before sending");
            return false;
        }
    }

    public async Task Refresh(Settings settings, CancellationToken token, Action quotaReady)
    {
        using var scope = new Log.Scope(LogCategory);
        var started = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var runsAtStart = manualRuns;
        try
        {
            Refreshing = true;
            Pool[] pools;
            WarmupRun[]? history = null;
            try
            {
                pools = await Task.Run(() => Provider.ReadAsync(token), token);
                if (Provider is CodexProvider { AccountKey: string key } && key != account)
                    history = await Task.Run(() => State.Warmups(key), token);
            }
            finally { Refreshing = false; }
            token.ThrowIfCancellationRequested();
            // A manual warm-up can finish while the older quota query is still in flight.
            var manualStarted = manualRuns != runsAtStart;
            if (Provider is CodexProvider codex)
            {
                if (Warming && account != codex.AccountKey)
                {
                    IsStale = true;
                    Due = 0;
                    return;
                }
                UseAccount(settings, codex.AccountKey, history);
            }
            var followUp = manualStarted && !Warming ? Due : 0;
            UpdatePools(pools, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            if (followUp > 0) Due = Math.Min(Due, followUp);
            if (!manualStarted) Status = "";
            foreach (var pool in pools)
                Log.Info($"{Provider.Name} pool={pool.Id} remaining={pool.Remaining}% reset={pool.Reset} frozenSeconds={pool.FrozenSeconds}");
            if (!AccountKnown)
            {
                Status = " · Account unavailable";
                return;
            }
            var changed = State.Observe(settings, Provider.Name, pools, started);
            Refreshing = true;
            TokenWindows = [];
            try
            {
                quotaReady();
                if (Provider is CodexProvider)
                    await ReadTokens(settings, token);
                if (Provider is AntigravityProvider agy)
                {
                    var weekly = pools.Where(p => p.WindowMinutes == 10080).ToArray();
                    if (weekly.Length == 1 && weekly[0].Reset is long end && end > started && end <= started + 604805)
                    {
                        try
                        {
                            var usage = await Task.Run(() => agy.Tokens.History(end, token).WeeklyTokens(end), token);
                            TokenWindows[weekly[0].Id] = usage;
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException) { Log.Error("AGY local usage", ex); }
                    }
                }
            }
            finally { Refreshing = false; }
            var saved = State.Save(settings);
            if (!saved) Status = " · Save failed";
            else if (changed.Count > 0)
            {
                try { WindowsPlatform.Notify(settings, Provider.DisplayName, changed); }
                catch (Exception ex) { Log.Error($"{Provider.Name} notification", ex); Status = " · Notification failed"; }
            }
            if (!manualStarted && saved && Provider is IWarmupProvider warmup)
                await SendWarmup(warmup, settings, SaveRun, token);
        }
        catch (Exception ex)
        {
            Log.Error($"{Provider.Name} refresh cancelled={token.IsCancellationRequested}", ex);
            IsStale = true;
            if (manualRuns != runsAtStart) return;
            Due = NextRefresh(Pools, started);
            Status = Pools.Length > 0 ? " · Stale data" : ex switch
            {
                FileNotFoundException => " · CLI not found",
                OperationCanceledException => " · Timed out",
                _ => " · Query failed. Check sign-in."
            };
        }
    }
}
