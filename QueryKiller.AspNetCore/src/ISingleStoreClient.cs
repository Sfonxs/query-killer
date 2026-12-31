public interface ISingleStoreClient
{
    Task<long> GetOwnConnectionIdAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<ProcessListEntry>> GetProcessListAsync(CancellationToken cancellationToken);

    // What these connections run now, of which GetProcessListAsync only gives the first 100 bytes: up to 100,000
    // characters of it. SingleStore also ends it at the first emoji.
    Task<IReadOnlyDictionary<long, string?>> GetStatementsAsync(IEnumerable<long> ids, CancellationToken cancellationToken);
    Task KillQueryAsync(long processId, CancellationToken cancellationToken);

    // Close the underlying connection (if any) eagerly. Called by the hosted service on shutdown
    // so the disconnect is observed before the DI container tears down the singleton.
    Task CloseAsync();
}
