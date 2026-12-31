internal sealed class FakeSingleStoreClient : ISingleStoreClient
{
    public long OwnConnectionId { get; set; } = 1;
    public List<ProcessListEntry> Processlist { get; set; } = new();
    // What the second list of a poll shows, if that differs.
    public List<ProcessListEntry>? SecondProcesslist { get; set; }
    public int ProcesslistCalls { get; private set; }
    public Dictionary<long, string?> Statements { get; } = new();
    public List<long[]> StatementsCalls { get; } = new();
    public List<long> Killed { get; } = new();
    public Func<long, Task>? OnKill { get; set; }
    public Func<Task>? OnGetProcessList { get; set; }
    public Func<Task>? OnGetStatements { get; set; }

    public Task<long> GetOwnConnectionIdAsync(CancellationToken cancellationToken)
        => Task.FromResult(OwnConnectionId);

    public async Task<IReadOnlyList<ProcessListEntry>> GetProcessListAsync(CancellationToken cancellationToken)
    {
        if (OnGetProcessList != null)
        {
            await OnGetProcessList().ConfigureAwait(false);
        }
        return ++ProcesslistCalls == 2 && SecondProcesslist != null ? SecondProcesslist : Processlist;
    }

    public async Task<IReadOnlyDictionary<long, string?>> GetStatementsAsync(IEnumerable<long> ids, CancellationToken cancellationToken)
    {
        StatementsCalls.Add(ids.ToArray());
        if (OnGetStatements != null)
        {
            await OnGetStatements().ConfigureAwait(false);
        }
        return Statements;
    }

    public async Task KillQueryAsync(long processId, CancellationToken cancellationToken)
    {
        if (OnKill != null)
        {
            await OnKill(processId).ConfigureAwait(false);
        }
        Killed.Add(processId);
    }

    public Task CloseAsync() => Task.CompletedTask;
}
