namespace AIQuota;

interface IQuotaProvider
{
    string Name { get; }
    Task<Pool[]> ReadAsync(CancellationToken token);
}
