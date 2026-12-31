namespace AIQuota;

static class QuotaRules
{
    public const int FiveHoursMinutes = 5 * 60;
    public const int WeeklyMinutes = 7 * 24 * 60;
    public const long WeeklySeconds = WeeklyMinutes * 60L;
    public const int ResetToleranceSeconds = 5;

    public static bool WithinTolerance(long a, long b) => Math.Abs(a - b) <= ResetToleranceSeconds;
}
