internal sealed class FakeSingleStoreClient : ISingleStoreClient
{
    public long OwnConnectionId { get; set; } = 1;
    public List<ProcessListEntry> Processlist { get; set; } = new();
    public List<long> Killed { get; } = new();
    public Func<long, Task>? OnKill { get; set; }
    public Func<Task>? OnGetProcessList { get; set; }

    public Task<long> GetOwnConnectionIdAsync(CancellationToken cancellationToken)
        => Task.FromResult(OwnConnectionId);

    public async Task<IReadOnlyList<ProcessListEntry>> GetProcessListAsync(CancellationToken cancellationToken)
    {
        if (OnGetProcessList != null)
        {
            await OnGetProcessList().ConfigureAwait(false);
        }
        return Processlist;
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
