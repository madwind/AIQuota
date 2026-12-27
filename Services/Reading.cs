namespace AIQuota;

sealed class Reading(IQuotaProvider provider)
{
    public IQuotaProvider Provider { get; } = provider;
    public Pool[] Pools { get; private set; } = [];
    long observedAt;
    public bool IsStale { get; private set; }
    public bool WarmupBlocked => Provider is CodexProvider && CodexProvider.Exhausted(Pools);
    public bool SuggestWarmup(Settings settings) => !settings.CodexWarmup && NeedsWarmup(settings);
    public bool NeedsWarmup(Settings settings) => Provider is CodexProvider && !IsStale &&
        settings.WarmupUntil <= observedAt &&
        CodexProvider.WarmupDeadline(Pools, observedAt) != null;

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

    public string Status { get; private set; } = " · Loading";
    public Task? Running;
    public bool Busy;
    public long Due;
    public event Action? WarmupChanged;
    public string? WarmupProgress { get; private set; }

    public async Task WarmUpNow(Settings settings, CancellationToken token, Func<Settings, bool> save, WarmupOptions options)
    {
        if (Provider is not IWarmupProvider warmup || WarmupBlocked) return;
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var end = Pools.FirstOrDefault(p => p.Id.StartsWith("codex/primary/", StringComparison.Ordinal))?.Reset;
        // Avoid an automatic request immediately after a manual one, even on timeout.
        settings.WarmupUntil = Math.Max(settings.WarmupUntil, Math.Max(now + 60, end ?? 0));
        Status = "";
        await SendWarmup(warmup, settings, save, token, options);
    }

    internal async Task<bool> SendWarmup(IWarmupProvider warmup, Settings settings, Func<Settings, bool> save,
        CancellationToken token, WarmupOptions? options = null)
    {
        var automatic = options == null;
        var mode = automatic ? "Automatic" : "Manual";
        var time = DateTimeOffset.UtcNow;
        bool Record(string result)
        {
            var run = new WarmupRun(time, options, result);
            if (automatic) settings.LastAutomatic = run;
            else settings.LastManual = run;
            return save(settings);
        }
        var previous = Status;
        Status = " · Warming up…";
        try
        {
            if (options == null)
            {
                WarmupProgress = "Automatic · Loading models…";
                WarmupChanged?.Invoke();
                options = await Task.Run(() => warmup.AutomaticOptions(settings.AutomaticModel, settings.AutomaticEffort, token), token);
            }
            token.ThrowIfCancellationRequested();
            // Save the reservation before sending. A timed-out request may still use quota.
            if (!Record("Unconfirmed") && automatic)
            {
                settings.LastAutomatic = new(time, options, "Skipped · Save failed");
                Status = " · Save failed, warm-up skipped";
                return false;
            }
            WarmupProgress = $"{mode} · {options.Model} · {options.Effort} · Sending…";
            WarmupChanged?.Invoke();
            await Task.Run(() => warmup.WarmupAsync(token, options), token);
            Status = previous + $" · Warmed up · {options.Model} · {options.Effort}";
            if (!Record("Completed")) Status += " · Save failed";
            Due = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 10;
            return true;
        }
        catch (Exception ex)
        {
            Status = previous + (ex is FileNotFoundException ? " · CLI not found" : " · Warm-up failed");
            var result = ex is WarmupSelectionUnavailableException ? "Skipped · Selection unavailable" :
                options == null ? "Model lookup failed" : ex is OperationCanceledException ? "Unconfirmed" : "Failed";
            if (!Record(result))
                Status += " · Save failed";
            return false;
        }
        finally
        {
            WarmupProgress = null;
            WarmupChanged?.Invoke();
        }
    }

    public async Task Refresh(Settings settings, CancellationToken token)
    {
        var started = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        try
        {
            var pools = await Task.Run(() => Provider.ReadAsync(token), token);
            token.ThrowIfCancellationRequested();
            UpdatePools(pools, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            Status = "";
            var changed = State.Observe(settings, Provider.Name, pools, started);
            if (!State.Save(settings)) Status = " · Save failed";
            else if (changed.Count > 0)
            {
                try { WindowsPlatform.Notify(settings, Provider.Name, changed); }
                catch (Exception) { Status = " · Notification failed"; }
            }
            if (Provider is IWarmupProvider warmup &&
                warmup.ReserveWarmup(settings, pools, DateTimeOffset.UtcNow.ToUnixTimeSeconds()))
            {
                if (await SendWarmup(warmup, settings, State.Save, token)) return;
            }
        }
        catch (Exception ex)
        {
            IsStale = true;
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
