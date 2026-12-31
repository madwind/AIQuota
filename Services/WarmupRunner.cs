namespace AIQuota;

enum WarmupStatus { Unsupported, Running, Exhausted, QuotaUnavailable, Ready }

sealed class WarmupRunner(QuotaTracker quota, WarmupRun[] history)
{
    const int PostSendRefreshSeconds = 10;
    int warming;
    public bool Warming => Volatile.Read(ref warming) != 0;
    public int ManualRuns { get; private set; }
    public WarmupRun[] WarmupHistory { get; private set; } = history;
    public bool WarmupSaveFailed { get; private set; }
    public event Action? Changed;

    public void ResetHistory(WarmupRun[] runs)
    {
        WarmupHistory = runs;
        WarmupSaveFailed = false;
    }

    internal async Task<bool> SendWarmup(Reading reading, IWarmupProvider warmup, Settings settings, Func<Settings, WarmupRun, bool> save,
        CancellationToken token, WarmupOptions? options = null)
    {
        // Both entry points must acquire the slot before changing the reservation or history.
        if (!reading.CanWarmUp || token.IsCancellationRequested) return false;
        if (options == null && (!warmup.Profile.Read(settings).Enabled || !reading.NeedsWarmup(settings))) return false;
        if (Interlocked.CompareExchange(ref warming, 1, 0) != 0) return false;
        try
        {
            if (options != null) ManualRuns++;
            return await ExecuteWarmup(reading, warmup, settings, save, token, options);
        }
        finally
        {
            Volatile.Write(ref warming, 0);
            Changed?.Invoke();
        }
    }

    async Task<bool> ExecuteWarmup(Reading reading, IWarmupProvider warmup, Settings settings, Func<Settings, WarmupRun, bool> save,
        CancellationToken token, WarmupOptions? options)
    {
        using var scope = new Log.Scope(Log.Category.Warmup);
        var automatic = options == null;
        var mode = automatic ? "Automatic" : "Manual";
        var time = DateTimeOffset.UtcNow;
        WarmupReservation? reservation = null;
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
            Changed?.Invoke();
        }
        void Finish(string result, string? logged = null)
        {
            if (!dispatched) reservation?.Rollback?.Invoke();
            else
            {
                reservation?.Confirm?.Invoke();
                quota.Due = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + PostSendRefreshSeconds;
            }
            var run = Record(result, logged);
            WarmupSaveFailed = !save(settings, run);
        }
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
                if (current == null || !reading.CanDispatch(current))
                {
                    quota.IsStale = true;
                    quota.Due = 0;
                    Finish("Skipped · Refresh required");
                    return false;
                }
                CodexProvider.ValidateOptions(options);
            }
            token.ThrowIfCancellationRequested();
            reservation = warmup.Reserve(settings, automatic ? quota.Candidates : quota.Pools, quota.ObservedAt, automatic);
            if (reservation == null)
            {
                WarmupHistory = originalHistory;
                return false;
            }
            // Keep a recovery entry on disk if the process exits before a reply arrives.
            if (!save(settings, new(time, options, "Unconfirmed", automatic)))
            {
                reservation.Rollback?.Invoke();
                Record("Skipped · Save failed");
                WarmupSaveFailed = true;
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
            Finish(reply.Display, reply.Stored);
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
}
