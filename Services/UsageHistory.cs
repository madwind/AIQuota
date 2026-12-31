namespace AIQuota;

readonly record struct TokenCounts(long Total, long Input, long Cached, long Output, long Reasoning)
{
    public TokenCounts ChangeFrom(TokenCounts prior)
    {
        if (Total < prior.Total) return this;
        return new(Total - prior.Total, Math.Max(0, Input - prior.Input), Math.Max(0, Cached - prior.Cached),
            Math.Max(0, Output - prior.Output), Math.Max(0, Reasoning - prior.Reasoning));
    }

    public static TokenCounts operator +(TokenCounts a, TokenCounts b) =>
        new(a.Total + b.Total, a.Input + b.Input, a.Cached + b.Cached, a.Output + b.Output, a.Reasoning + b.Reasoning);
}

readonly record struct UsageEvent(long Time, long Ticks, long Counter, TokenCounts Delta);
enum UsagePeriod { FiveHours, Week, Day, Month }

sealed record UsageSource(string Name, bool CanRebuild, bool HasFiveHours, bool TracksQuota, string CycleNote,
    Func<CancellationToken, bool, bool, Task<UsageHistory>> Load);

record UsageRow(DateTime Start, DateTime? End, TokenCounts Tokens, decimal? Used = null, bool Early = false,
    bool Tracked = false, bool Closed = false);

// Events and snapshots are ordered by UTC time. Only calendar summaries use local dates.
sealed class UsageHistory(UsageEvent[] events, LocalSnapshot[] snapshots, TrackedWindow[]? tracked = null, long? agyWeeklyEnd = null)
{
    const long Week = QuotaRules.WeeklySeconds;

    public TokenWindow WeeklyTokens(long end)
    {
        var cursor = 0;
        var prior = CountTokens(ref cursor, end - 2 * Week, end - Week);
        var current = CountTokens(ref cursor, end - Week, end);
        return new(current.Total, prior.Total > 0 ? prior.Total : null, end - Week);
    }

    static DateTime LocalTime(long seconds) => DateTimeOffset.FromUnixTimeSeconds(seconds).LocalDateTime;

    UsageRow[] CalendarRows(UsagePeriod period)
    {
        Dictionary<DateTime, TokenCounts> totals = [];
        foreach (var e in events)
        {
            var date = LocalTime(e.Time).Date;
            var start = period == UsagePeriod.Day ? date : new DateTime(date.Year, date.Month, 1);
            totals[start] = totals.GetValueOrDefault(start) + e.Delta;
        }
        return totals.OrderByDescending(pair => pair.Key)
            .Select(pair => new UsageRow(pair.Key, null, pair.Value)).ToArray();
    }

    public UsageRow[] Rows(UsagePeriod period)
    {
        if (period is UsagePeriod.Day or UsagePeriod.Month) return CalendarRows(period);
        if (period == UsagePeriod.Week && agyWeeklyEnd is long reset)
            return events.Where(e => e.Time < reset).GroupBy(e => reset - (reset - 1 - e.Time) / Week * Week)
                .OrderByDescending(g => g.Key)
                .Select(g => new UsageRow(LocalTime(g.Key - Week), LocalTime(g.Key),
                    g.Aggregate(default(TokenCounts), (sum, e) => sum + e.Delta))).ToArray();
        var minutes = period == UsagePeriod.FiveHours ? QuotaRules.FiveHoursMinutes : QuotaRules.WeeklyMinutes;
        var length = minutes * 60L;
        var recorded = (tracked ?? []).Where(w => w.Minutes == minutes).ToArray();
        // Codex occasionally rounds the same deadline to adjacent seconds.
        var deadlines = new SortedSet<long>();
        long Canonical(long end)
        {
            var nearby = deadlines.GetViewBetween(end - QuotaRules.ResetToleranceSeconds, end + QuotaRules.ResetToleranceSeconds);
            if (nearby.Count > 0) return nearby.Min;
            deadlines.Add(end);
            return end;
        }
        var windows = snapshots.Select(s => (Time: s.Time.ToUnixTimeSeconds(),
                Limit: period == UsagePeriod.FiveHours ? s.Primary : s.Secondary))
            .Where(s => s.Limit?.Minutes == minutes && s.Limit.Reset <= s.Time + length + QuotaRules.ResetToleranceSeconds)
            .GroupBy(s => Canonical(s.Limit!.Reset))
            .Select(g => new { Start = g.Key - length, End = g.Key, First = g.First(), Last = g.Last() })
            .OrderBy(w => w.Start).ToArray();
        List<UsageRow> rows = [];
        var cursor = 0;
        for (var i = 0; i < windows.Length; i++)
        {
            var window = windows[i];
            // Keep even superseded snapshots in the timeline: their starts can
            // delimit earlier inferred windows that ended before their deadline.
            if (recorded.Any(p => QuotaRules.WithinTolerance(p.Deadline, window.End) ||
                window.Start >= p.Start - QuotaRules.ResetToleranceSeconds && window.Start < (p.Closed ?? p.Deadline))) continue;
            var next = i + 1 < windows.Length ? windows[i + 1] : null;
            // Overlapping windows can also mean an account change. Require a recovery
            // and consecutive, non-interleaved observations before flagging a possible reset.
            var early = next != null && next.Start < window.End - QuotaRules.ResetToleranceSeconds && next.Start >= window.Last.Time &&
                next.First.Time < window.End && next.First.Limit!.Remaining > window.Last.Limit!.Remaining;
            var end = Math.Min(window.End, next?.Start ?? window.End);
            if (recorded.FirstOrDefault(p => p.Start > window.Start) is { } following)
                end = Math.Min(end, following.Start);
            var counts = CountTokens(ref cursor, window.Start, end);
            if (counts.Total == 0 && window.Last.Limit!.Remaining == 100) continue;
            rows.Add(new(LocalTime(window.Start), LocalTime(end), counts, 100 - window.Last.Limit!.Remaining, early));
        }
        cursor = 0;
        foreach (var window in recorded)
        {
            var end = window.Closed ?? window.Deadline;
            var counts = CountTokens(ref cursor, window.Start, end);
            rows.Add(new(LocalTime(window.Start), LocalTime(end), counts, window.Used, window.Early, true,
                window.Closed.HasValue));
        }
        return rows.OrderByDescending(r => r.Start).ToArray();
    }

    TokenCounts CountTokens(ref int cursor, long start, long end)
    {
        while (cursor < events.Length && events[cursor].Time < start) cursor++;
        var counts = default(TokenCounts);
        while (cursor < events.Length && events[cursor].Time < end) counts += events[cursor++].Delta;
        return counts;
    }
}
