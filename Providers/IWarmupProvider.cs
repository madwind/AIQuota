namespace AIQuota;

sealed class WarmupSelectionUnavailableException : Exception { }

interface IWarmupProvider
{
    bool ReserveWarmup(Settings settings, Pool[] pools, long now);
    Task<WarmupOptions> AutomaticOptions(string? model, string? effort, CancellationToken token);
    Task<string> WarmupAsync(CancellationToken token, WarmupOptions options);
}
