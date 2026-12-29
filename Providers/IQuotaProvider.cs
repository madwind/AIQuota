namespace AIQuota;

interface IQuotaProvider
{
    string Name { get; }
    string DisplayName => Name;
    string AccentColor => "#17B39B";
    Pool[] CountdownPools(Pool[] pools) => pools;
    Task<Pool[]> ReadAsync(CancellationToken token);
}
