namespace AIQuota;

sealed class QuotaTracker
{
    const int RefreshSeconds = 60;
    const int RecheckSeconds = 10;
    const int SnapshotMaxAgeSeconds = 60;
    Pool[]? localPools;
    public Pool[] Pools { get; private set; } = [];
    public Pool[] DisplayPools => localPools ?? Pools;
    public Pool[] Candidates { get; private set; } = [];
    public long ObservedAt { get; private set; }
    public bool IsStale { get; set; }
    public long Due { get; set; }

    public void Clear()
    {
        localPools = null;
        Pools = [];
        Candidates = [];
        ObservedAt = 0;
    }

    public static long NextRefreshAt(Pool[] pools, long now)
    {
        var due = now + RefreshSeconds;
        foreach (var pool in pools)
            if (pool.Reset is long reset && reset > now && reset < due)
                due = reset;
        return due;
    }

    internal void UpdatePools(Pool[] pools, long now, bool supportsWarmup)
    {
        localPools = null;
        Due = NextRefreshAt(pools, now);
        List<Pool> sliding = [];
        if (supportsWarmup)
        {
            for (var i = 0; i < pools.Length; i++)
            {
                var pool = pools[i] = pools[i] with { FrozenSeconds = null, ResetPending = false };
                if (pool.Remaining != 100 || pool.Reset is not long end || end <= now) continue;
                var previous = Pools.FirstOrDefault(p => p.Id == pool.Id && p.WindowMinutes == pool.WindowMinutes);
                var left = end - now;
                var elapsed = now - ObservedAt;
                // Compare raw deadlines before rounding the displayed duration for CLI latency.
                if (previous is { Remaining: 100, Reset: long prior } && prior > now)
                {
                    if (end == prior) continue;
                    if (elapsed >= RecheckSeconds && end > prior && QuotaRules.WithinTolerance(end - prior, elapsed))
                        sliding.Add(pool);
                    else if (left < prior - ObservedAt) continue;
                }
                else
                {
                    // Only the first full reading in this window schedules a fast recheck.
                    pool = pool with { ResetPending = true };
                    Due = Math.Min(Due, now + RecheckSeconds);
                }
                if (pool.WindowMinutes is > 0 and int minutes && QuotaRules.WithinTolerance(left, minutes * 60L))
                    left = minutes * 60L;
                pools[i] = pool with { FrozenSeconds = left };
            }
        }
        Candidates = sliding.ToArray();
        Pools = pools;
        IsStale = false;
        ObservedAt = now;
    }

    internal bool ApplySnapshot(LocalSnapshot snapshot, long now, bool accountKnown)
    {
        // A session log does not identify the signed-in account. Keep CLI data authoritative.
        var time = snapshot.Time.ToUnixTimeSeconds();
        if (!accountKnown || IsStale || time <= ObservedAt || time > now || time < now - SnapshotMaxAgeSeconds) return false;
        var display = DisplayPools.ToArray();
        for (var i = 0; i < display.Length; i++)
        {
            var pool = display[i];
            var limit = CodexPools.IsPrimaryWindow(pool) ? snapshot.Primary :
                CodexPools.IsSecondaryWindow(pool) ? snapshot.Secondary : null;
            if (limit == null || limit.Minutes != pool.WindowMinutes || limit.Reset <= now) continue;
            if (pool.Reset is not long reset || !QuotaRules.WithinTolerance(limit.Reset, reset) ||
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
}
