public interface ISingleStoreClient
{
    Task<long> GetOwnConnectionIdAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<ProcessListEntry>> GetProcessListAsync(CancellationToken cancellationToken);
    Task KillQueryAsync(long processId, CancellationToken cancellationToken);

    // Close the underlying connection (if any) eagerly. Called by the hosted service on shutdown
    // so the disconnect is observed before the DI container tears down the singleton.
    Task CloseAsync();
}
