using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Prometheus;

public class QueryKillerServiceTests
{
    private static (QueryKillerService Service, FakeSingleStoreClient Client, CollectorRegistry Registry, QueryKillerMetrics Metrics) Build(
        KillerOptions? options = null)
    {
        var client = new FakeSingleStoreClient { OwnConnectionId = 999 };
        var registry = Metrics.NewCustomRegistry();
        var factory = Metrics.WithCustomRegistry(registry);
        var metrics = new QueryKillerMetrics(factory);
        var killerOptions = Options.Create(options ?? new KillerOptions());
        var service = new QueryKillerService(NullLogger<QueryKillerService>.Instance, client, killerOptions, metrics);
        return (service, client, registry, metrics);
    }

    private static ProcessListEntry MakeEntry(
        long id,
        string user,
        string command = "Query",
        long time = 0,
        string? info = "SELECT 1",
        string? db = "demo",
        string host = "10.0.0.1:1000")
        => new(id, user, host, db, command, time, null, info);

    [Fact]
    public async Task User_Not_In_Map_Is_Never_Killed()
    {
        var (service, client, _, _) = Build(new KillerOptions
        {
            UserTimeouts = new Dictionary<string, int> { { "alice", 5 } }
        });

        client.Processlist.Add(MakeEntry(1, "bob", time: 999));

        await service.RunOnceAsync(CancellationToken.None);

        Assert.Empty(client.Killed);
    }

    [Fact]
    public async Task User_That_Differs_Only_In_Case_Is_Never_Killed()
    {
        var (service, client, registry, _) = Build(new KillerOptions
        {
            UserTimeouts = new Dictionary<string, int> { { "alice", 5 } }
        });

        client.Processlist.Add(MakeEntry(1, "Alice", time: 999));
        client.Processlist.Add(MakeEntry(2, "ALICE", time: 999));

        await service.RunOnceAsync(CancellationToken.None);

        Assert.Empty(client.Killed);
        var rendered = await Render(registry);
        Assert.Contains("query_killer_eligible_queries{user=\"alice\"} 0", rendered);
        Assert.DoesNotContain("user=\"Alice\"", rendered);
    }

    [Fact]
    public async Task Sleep_Command_Is_Ignored()
    {
        var (service, client, _, _) = Build(new KillerOptions
        {
            UserTimeouts = new Dictionary<string, int> { { "alice", 5 } }
        });

        client.Processlist.Add(MakeEntry(1, "alice", command: "Sleep", time: 999, info: null));

        await service.RunOnceAsync(CancellationToken.None);

        Assert.Empty(client.Killed);
    }

    [Fact]
    public async Task Time_Under_Threshold_Is_Not_Killed()
    {
        var (service, client, _, _) = Build(new KillerOptions
        {
            UserTimeouts = new Dictionary<string, int> { { "alice", 60 } }
        });

        client.Processlist.Add(MakeEntry(1, "alice", time: 30));

        await service.RunOnceAsync(CancellationToken.None);

        Assert.Empty(client.Killed);
    }

    [Fact]
    public async Task Time_Over_Threshold_Is_Killed()
    {
        var (service, client, _, _) = Build(new KillerOptions
        {
            UserTimeouts = new Dictionary<string, int> { { "alice", 60 } }
        });

        client.Processlist.Add(MakeEntry(42, "alice", time: 120));

        await service.RunOnceAsync(CancellationToken.None);

        Assert.Equal(new[] { 42L }, client.Killed.ToArray());
    }

    [Theory]
    [InlineData(59, false)]
    [InlineData(60, true)]
    public async Task Timeout_Is_Exact_To_The_Second(long time, bool killed)
    {
        var (service, client, _, _) = Build(new KillerOptions
        {
            UserTimeouts = new Dictionary<string, int> { { "alice", 60 } }
        });

        client.Processlist.Add(MakeEntry(42, "alice", time: time));

        await service.RunOnceAsync(CancellationToken.None);

        Assert.Equal(killed ? [42L] : [], client.Killed);
    }

    [Fact]
    public async Task Self_Connection_Is_Never_Killed()
    {
        var (service, client, _, _) = Build(new KillerOptions
        {
            UserTimeouts = new Dictionary<string, int> { { "alice", 1 } }
        });

        client.OwnConnectionId = 7;
        client.Processlist.Add(MakeEntry(7, "alice", time: 999));

        await service.RunOnceAsync(CancellationToken.None);

        Assert.Empty(client.Killed);
    }

    [Fact]
    public async Task Non_Select_Statement_Is_Not_Killed()
    {
        var (service, client, _, _) = Build(new KillerOptions
        {
            UserTimeouts = new Dictionary<string, int> { { "alice", 1 } }
        });

        client.Processlist.Add(MakeEntry(1, "alice", time: 999, info: "INSERT INTO t VALUES (1)"));
        client.Processlist.Add(MakeEntry(2, "alice", time: 999, info: "UPDATE t SET x=1"));
        client.Processlist.Add(MakeEntry(3, "alice", time: 999, info: "DELETE FROM t"));
        client.Processlist.Add(MakeEntry(4, "alice", time: 999, info: "SHOW PROCESSLIST"));

        await service.RunOnceAsync(CancellationToken.None);

        Assert.Empty(client.Killed);
    }

    [Fact]
    public async Task DryRun_Logs_But_Does_Not_Kill()
    {
        var (service, client, registry, _) = Build(new KillerOptions
        {
            DryRun = true,
            UserTimeouts = new Dictionary<string, int> { { "alice", 1 } }
        });

        client.Processlist.Add(MakeEntry(42, "alice", time: 999));

        await service.RunOnceAsync(CancellationToken.None);

        Assert.Empty(client.Killed);

        var rendered = await Render(registry);
        Assert.Contains("query_killer_kills_total{user=\"alice\",dry_run=\"true\"} 1", rendered);
    }

    [Fact]
    public async Task Kill_Failure_Increments_Failure_Metric()
    {
        var (service, client, registry, _) = Build(new KillerOptions
        {
            UserTimeouts = new Dictionary<string, int> { { "alice", 1 } }
        });

        client.Processlist.Add(MakeEntry(42, "alice", time: 999));
        client.OnKill = _ => throw new InvalidOperationException("nope");

        await service.RunOnceAsync(CancellationToken.None);

        var rendered = await Render(registry);
        Assert.Contains("query_killer_kill_failures_total{user=\"alice\"} 1", rendered);
        Assert.DoesNotContain("query_killer_kills_total{user=\"alice\",dry_run=\"false\"} 1", rendered);
    }

    [Fact]
    public async Task Connection_Error_Increments_Connection_Error_Metric()
    {
        var (service, client, registry, _) = Build(new KillerOptions
        {
            UserTimeouts = new Dictionary<string, int> { { "alice", 1 } }
        });

        client.OnGetProcessList = () => throw new InvalidOperationException("db down");

        await service.RunOnceAsync(CancellationToken.None);

        var rendered = await Render(registry);
        Assert.Contains("query_killer_db_connection_errors_total 1", rendered);
        Assert.Contains("query_killer_polls_total{result=\"error\"} 1", rendered);
    }

    [Fact]
    public async Task Eligible_Queries_Gauge_Tracks_Active_Selects_Per_User()
    {
        var (service, client, registry, _) = Build(new KillerOptions
        {
            UserTimeouts = new Dictionary<string, int> { { "alice", 60 } }
        });

        client.Processlist.Add(MakeEntry(1, "alice", time: 5));
        client.Processlist.Add(MakeEntry(2, "alice", time: 10));
        client.Processlist.Add(MakeEntry(3, "bob", time: 999));

        await service.RunOnceAsync(CancellationToken.None);

        Assert.Empty(client.Killed);
        var rendered = await Render(registry);
        Assert.Contains("query_killer_eligible_queries{user=\"alice\"} 2", rendered);
    }

    private static async Task<string> Render(CollectorRegistry registry)
    {
        using var ms = new MemoryStream();
        await registry.CollectAndExportAsTextAsync(ms);
        ms.Position = 0;
        using var reader = new StreamReader(ms);
        return await reader.ReadToEndAsync();
    }
}
