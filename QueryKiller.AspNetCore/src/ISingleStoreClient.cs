public interface ISingleStoreClient
{
    Task<long> GetOwnConnectionIdAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<ProcessListEntry>> GetProcessListAsync(CancellationToken cancellationToken);
    Task KillQueryAsync(long processId, CancellationToken cancellationToken);
}
