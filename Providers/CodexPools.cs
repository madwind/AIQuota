namespace AIQuota;

static class CodexPools
{
    const string PrimaryId = "codex/primary";
    const string SecondaryId = "codex/secondary";

    // Local snapshots and token history require a window-specific ID.
    public static bool IsPrimaryWindow(Pool pool) => pool.Id.StartsWith(PrimaryId + "/", StringComparison.Ordinal);
    public static bool IsSecondaryWindow(Pool pool) => pool.Id.StartsWith(SecondaryId + "/", StringComparison.Ordinal);

    public static int? TrackedMinutes(Pool pool) =>
        pool.WindowMinutes is > 0 && (IsPrimaryWindow(pool) || IsSecondaryWindow(pool)) ? pool.WindowMinutes : null;

    // Quota responses can also use legacy IDs without a window suffix.
    static bool IsPrimary(Pool pool) => pool.Id == PrimaryId || IsPrimaryWindow(pool);
    static bool IsSecondary(Pool pool) => pool.Id == SecondaryId || IsSecondaryWindow(pool);

    public static Pool? Primary(Pool[] pools) => pools.FirstOrDefault(IsPrimary);
    public static Pool? Weekly(Pool[] pools) => pools.FirstOrDefault(IsSecondary);
    public static bool Exhausted(Pool[] pools) => pools.Any(p => p.Remaining <= 0 && (IsPrimary(p) || IsSecondary(p)));
}
