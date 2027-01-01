using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AIQuota;

sealed record ResetNotice(DateTimeOffset? TargetTime, bool IsEstimated, bool Credit = false,
    DateTimeOffset? ValidUntil = null, bool Expired = false,
    DateTimeOffset? EstimatedStart = null, DateTimeOffset? EstimatedEnd = null,
    ResetObservation? Observed = null, string Round = "")
{
    public DateTimeOffset? TimeAt(long now)
    {
        if (!IsEstimated) return TargetTime;
        if (EstimatedStart?.ToUnixTimeSeconds() > now) return EstimatedStart;
        return EstimatedEnd ?? TargetTime;
    }

    public DateTimeOffset Until
    {
        get
        {
            var limit = ValidUntil ?? DateTimeOffset.MaxValue;
            return (EstimatedEnd ?? TargetTime) is { } t && t < limit.AddHours(-1) ? t.AddHours(1) : limit;
        }
    }
}

sealed class ResetAlerts
{
    readonly record struct Status(DateTimeOffset? Time, bool Estimated, bool Expired,
        DateTimeOffset? Start, DateTimeOffset? End, ResetObservation? Observed);

    readonly Dictionary<(string Round, bool Credit), Status> previous = [];
    bool initialized;

    public IEnumerable<(string Title, ResetNotice Notice)> Changes(ResetNotice[] notices, DateTimeOffset now)
    {
        var seconds = now.ToUnixTimeSeconds();
        foreach (var notice in notices)
        {
            if (notice.Until <= now) continue;
            var key = (notice.Round, notice.Credit);
            var time = notice.TimeAt(seconds);
            var status = new Status(time, notice.IsEstimated, notice.Expired || time?.ToUnixTimeSeconds() <= seconds,
                notice.EstimatedStart, notice.EstimatedEnd, notice.Observed);
            var known = previous.TryGetValue(key, out var old);
            if (known && old == status) continue;
            previous[key] = status;
            if (!initialized) continue;
            var title = notice switch
            {
                { Credit: true } => "Public reset credit rollout",
                { Observed: not null } => "Global reset observed",
                _ when status.Expired => "Global reset notice expired",
                _ when !known => "Global reset announced",
                _ when old.Estimated && !status.Estimated => "Global reset time confirmed",
                _ => "Global reset time updated"
            };
            yield return (title, notice);
        }
        initialized = true;
    }
}

sealed record ResetSchedule(string? Precision, DateTimeOffset? From, DateTimeOffset? Through);
sealed record ResetObservation(DateTimeOffset? From, DateTimeOffset? Through);
sealed record ResetReceipt(ResetObservation? Observed, DateTimeOffset? VerifiedAt);
sealed record ResetPresentation(string? Phase, bool? Expired, bool? TimeInferred, bool? FormUnclear,
    string? RoundId, ResetReceipt? Receipt);

sealed record ResetEvent(string Id, string Type, DateTimeOffset UpdatedAt, string Url,
    ResetSchedule? Schedule, ResetPresentation? Presentation)
{
    public string Round => string.IsNullOrWhiteSpace(Presentation?.RoundId) ? Id : Presentation.RoundId;
    public DateTimeOffset? ConfirmedTime => Schedule?.Precision == "exact" && Presentation?.TimeInferred == false
        ? Schedule.Through ?? Schedule.From : null;
    public DateTimeOffset? UnconfirmedTime => ConfirmedTime != null ? null : Schedule?.Precision switch
    {
        "exact" or "approximate" => Schedule.Through ?? Schedule.From,
        "deadline" or "date" or "window" => Schedule.Through,
        _ => null
    };
    public bool Issued => Presentation?.Phase is "received" or "completed" ||
        Presentation?.Receipt?.Observed is { From: not null } or { Through: not null };
}

sealed record ResetSnapshot(string Revision, DateTimeOffset CheckedAt, DateTimeOffset HistoryFrom, ResetEvent[] Events);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(ResetSnapshot))]
partial class ResetJson : JsonSerializerContext;

sealed class CodexResets
{
    static readonly HttpClient Client = new(new HttpClientHandler { AutomaticDecompression = DecompressionMethods.GZip })
    {
        BaseAddress = new("https://aihot.news/api/v1/codex-resets/"),
        Timeout = TimeSpan.FromSeconds(10),
        MaxResponseContentBufferSize = 4 * 1024 * 1024
    };

    readonly HttpClient http;
    readonly HashSet<string> issued = [];
    internal ResetSnapshot? Snapshot { get; private set; }
    public ResetNotice[] Notices { get; private set; } = [];

    public CodexResets(HttpClient? client = null) => http = client ?? Client;

    public async Task Refresh(CancellationToken token)
    {
        string? revision = null;
        if (Snapshot != null)
        {
            using var status = JsonDocument.Parse(await http.GetByteArrayAsync("status", token));
            if (!status.RootElement.TryGetProperty("revision", out var value) ||
                string.IsNullOrWhiteSpace(revision = value.GetString()))
                throw new JsonException("Missing AIHOT revision");
            if (revision == Snapshot.Revision) return;
        }

        var data = await http.GetByteArrayAsync("recent", token);
        var next = JsonSerializer.Deserialize(data, ResetJson.Default.ResetSnapshot);
        var now = DateTimeOffset.UtcNow;
        if (next == null || string.IsNullOrWhiteSpace(next.Revision) || next.Events == null ||
            next.HistoryFrom == default || next.HistoryFrom > next.CheckedAt ||
            next.CheckedAt < now.AddDays(-1) || next.CheckedAt > now.AddMinutes(5) ||
            next.CheckedAt < Snapshot?.CheckedAt || next.Events.Any(e => e == null ||
                string.IsNullOrWhiteSpace(e.Id) || string.IsNullOrWhiteSpace(e.Type) ||
                string.IsNullOrWhiteSpace(e.Url) || e.UpdatedAt == default || e.UpdatedAt > now.AddMinutes(5)))
            throw new JsonException("Invalid or stale AIHOT snapshot");
        if (revision != null && revision != next.Revision) return;

        var notices = new List<ResetNotice>();
        var events = next.Events.OrderByDescending(e => e.UpdatedAt).DistinctBy(e => e.Id);
        foreach (var group in events.GroupBy(e => (e.Type, e.Round)))
        {
            var latest = group.First();
            if (group.Key.Type == "reset_credit")
            {
                var credit = group.FirstOrDefault(e => e.Presentation?.FormUnclear != true && e.Issued);
                if (credit == null) continue;
                // Seed the first snapshot silently, including older batches in the same round.
                var seen = issued.Contains(group.Key.Round) || group.Any(e => issued.Contains(e.Id));
                issued.Add(group.Key.Round);
                foreach (var e in group) issued.Add(e.Id);
                if (!seen && Snapshot != null && credit.UpdatedAt > Snapshot.CheckedAt &&
                    credit.UpdatedAt >= next.HistoryFrom && credit.UpdatedAt > now.AddDays(-1))
                    notices.Add(new(null, true, true, now.AddHours(1), Round: group.Key.Round));
                continue;
            }

            if (group.Key.Type != "direct_reset" || latest.UpdatedAt < next.HistoryFrom) continue;

            // A receipt can arrive without a schedule, or while the feed still says in_progress.
            var receipt = group.Select(e => e.Presentation?.Receipt)
                .FirstOrDefault(r => r?.Observed is { From: not null } or { Through: not null });
            if (receipt?.Observed is { } observed && (observed.Through ?? observed.From) is { } last &&
                last <= now && (observed.From == null || observed.From <= last))
            {
                var reported = receipt.VerifiedAt is { } verified && verified >= last && verified <= now
                    ? verified : last;
                if (reported > now.AddHours(-1))
                    notices.Add(new(null, false, ValidUntil: reported.AddHours(1), Observed: observed, Round: group.Key.Round));
                continue;
            }
            if (latest.Presentation?.FormUnclear == true ||
                latest.Presentation?.Phase is not ("announced" or "in_progress" or "mostly") ||
                group.Any(e => e.Presentation?.Phase is "received" or "completed")) continue;

            var schedule = latest.Schedule;
            var start = schedule?.Precision is "date" or "window" or "approximate" ? schedule.From : null;
            var end = schedule?.Precision is "date" or "window" or "approximate" or "deadline" ? schedule.Through : null;
            var target = latest.ConfirmedTime ?? start ?? end ?? latest.UnconfirmedTime;
            var expired = latest.Presentation.Expired == true;
            var validUntil = (latest.UpdatedAt < next.CheckedAt ? latest.UpdatedAt : next.CheckedAt).AddDays(1);
            // A full-day window can outlast the usual 24-hour notice lifetime.
            if (!expired && start < validUntil && end > validUntil)
                validUntil = end.Value.AddHours(1);
            if (expired && (target == null || target > now)) validUntil = latest.UpdatedAt.AddHours(1);
            var notice = new ResetNotice(target, latest.ConfirmedTime == null, false, validUntil, expired, start, end,
                Round: group.Key.Round);
            if (notice.Until > now) notices.Add(notice);
        }
        Snapshot = next;
        Notices = notices.ToArray();
    }
}
