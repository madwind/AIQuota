namespace AIQuota;

sealed class Reading(IQuotaProvider provider)
{
    public IQuotaProvider Provider { get; } = provider;
    public Log.Category LogCategory => Provider is CodexProvider ? Log.Category.Codex : Log.Category.System;
    public Pool[] Pools { get; private set; } = [];
    readonly CodexTokens tokens = new();
    public string SessionHome => tokens.Home;
    Pool[]? localPools;
    public Pool[] DisplayPools => localPools ?? Pools;
    public Dictionary<string, TokenWindow> TokenWindows { get; private set; } = [];
    long observedAt;
    public bool IsStale { get; private set; }
    public bool WarmupBlocked => Provider is CodexProvider && CodexProvider.Exhausted(Pools);
    string? account;
    public bool AccountKnown => Provider is not CodexProvider || account != null;
    public bool QuotaUnavailable => Provider is CodexProvider && (IsStale || account == null ||
        CodexProvider.Primary(Pools) == null || DateTimeOffset.UtcNow.ToUnixTimeSeconds() - observedAt > 90);
    internal WarmupRun[] WarmupHistory { get; private set; } = [];
    internal void UseAccount(Settings settings, string? key, WarmupRun[]? history = null)
    {
        if (key != account)
        {
            localPools = null;
            Pools = [];
            TokenWindows = [];
            WarmupHistory = history ?? [];
        }
        account = key;
        if (key != null) settings.SelectAccount(key);
    }
    public bool SuggestWarmup(Settings settings) => !settings.CodexWarmup && NeedsWarmup(settings);
    public bool NeedsWarmup(Settings settings) => Provider is CodexProvider && !QuotaUnavailable && !Warming &&
        CodexProvider.PendingWarmup(settings, Pools, observedAt) != null;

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
        if (Provider is CodexProvider)
        {
            for (var i = 0; i < pools.Length; i++)
            {
                var pool = pools[i];
                if (pool.Remaining < 100 || pool.Reset is not long end || end <= now) continue;
                var previous = Pools.FirstOrDefault(p => p.Id == pool.Id);
                var left = end - now;
                // An unused window slides forward with each query. Allow for CLI latency.
                if (pool.WindowMinutes is int minutes && minutes > 0
                    && Math.Abs(left - minutes * 60L) <= 5)
                    left = minutes * 60L;

                var probe = true;
                if (previous?.Reset is long prior && prior > now)
                {
                    if (previous.FrozenSeconds is long frozen)
                    {
                        if (left < frozen - 3) continue;
                        probe = now - observedAt < 5;
                    }
                    else if (Math.Abs(end - prior) <= 3) continue;
                }
                pools[i] = pool with { FrozenSeconds = left };
                if (probe) Due = Math.Min(Due, now + 10);
            }
        }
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
    public bool Busy => Refreshing || Warming;
    int warming;
    public bool Warming => Volatile.Read(ref warming) != 0;
    public bool CanWarmUp => Provider is IWarmupProvider && !Warming && !WarmupBlocked && !QuotaUnavailable;
    public bool Refreshing;
    int manualRuns;
    public long Due;
    public event Action? WarmupChanged;
    public string? WarmupProgress { get; private set; }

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
        if (options == null && (!settings.CodexWarmup || warmup is CodexProvider && !NeedsWarmup(settings))) return false;
        if (Interlocked.CompareExchange(ref warming, 1, 0) != 0) return false;
        try
        {
            if (options != null)
            {
                manualRuns++;
                Status = "";
            }
            return await RunWarmup(warmup, settings, save, token, options);
        }
        finally
        {
            WarmupProgress = null;
            Volatile.Write(ref warming, 0);
            WarmupChanged?.Invoke();
        }
    }

    async Task<bool> RunWarmup(IWarmupProvider warmup, Settings settings, Func<Settings, WarmupRun, bool> save,
        CancellationToken token, WarmupOptions? options)
    {
        using var scope = new Log.Scope(Log.Category.Warmup);
        var automatic = options == null;
        var mode = automatic ? "Automatic" : "Manual";
        var time = DateTimeOffset.UtcNow;
        var previousUntil = settings.WarmupUntil;
        var previousWeekly = settings.WeeklyWarmupUntil;
        void RestoreReservation()
        {
            settings.WarmupUntil = previousUntil;
            settings.WeeklyWarmupUntil = previousWeekly;
        }
        var previous = Status;
        var dispatched = false;
        var originalHistory = WarmupHistory;
        var earlier = originalHistory.Take(WarmupLog.Limit - 1).ToArray();
        long? reset = null;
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
            if (!dispatched) RestoreReservation();
            else
            {
                if (!automatic && reset == null)
                    settings.WarmupUntil = Math.Max(settings.WarmupUntil, DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 60);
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
                var model = settings.AutomaticModel;
                var effort = model == null ? null : settings.AutomaticEffort;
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
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if (automatic)
            {
                // Use the quota snapshot time so model lookup latency cannot shift the window.
                if (!warmup.ReserveWarmup(settings, Pools, observedAt) ||
                    (warmup is CodexProvider &&
                     (settings.WarmupUntil == previousUntil || settings.WarmupUntil <= now) &&
                     (settings.WeeklyWarmupUntil == previousWeekly || settings.WeeklyWarmupUntil <= now)))
                {
                    RestoreReservation();
                    Status = previous;
                    WarmupHistory = originalHistory;
                    return false;
                }
            }
            else
            {
                reset = CodexProvider.Primary(Pools)?.Reset;
                if (reset <= now) reset = null;
                settings.WarmupUntil = Math.Max(previousUntil, reset ?? now + 60);
                if (CodexProvider.Weekly(Pools)?.Reset is long weekly && weekly > now)
                    settings.WeeklyWarmupUntil = Math.Max(previousWeekly, weekly);
            }
            // Keep a recovery entry on disk if the process exits before a reply arrives.
            if (!save(settings, new(time, options, "Unconfirmed", automatic)))
            {
                RestoreReservation();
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
            Finish(WarmupLog.Exchange(reply), WarmupLog.Exchange(reply, forLog: true));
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

    public async Task Refresh(Settings settings, CancellationToken token)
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
            if (Provider is CodexProvider)
            {
                Refreshing = true;
                TokenWindows = [];
                try { await ReadTokens(settings, token); }
                finally { Refreshing = false; }
            }
            if (!State.Save(settings)) Status = " · Save failed";
            else if (changed.Count > 0)
            {
                try { WindowsPlatform.Notify(settings, Provider.Name, changed); }
                catch (Exception ex) { Log.Error($"{Provider.Name} notification", ex); Status = " · Notification failed"; }
            }
            if (!manualStarted && Provider is IWarmupProvider warmup)
                await SendWarmup(warmup, settings, State.Save, token);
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
