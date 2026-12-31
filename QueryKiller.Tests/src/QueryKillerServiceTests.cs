using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Prometheus;

public class QueryKillerServiceTests
{
    private static (QueryKillerService Service, FakeSingleStoreClient Client, CollectorRegistry Registry, QueryKillerMetrics Metrics) Build(
        KillerOptions? options = null, ILogger<QueryKillerService>? logger = null)
    {
        var client = new FakeSingleStoreClient { OwnConnectionId = 999 };
        var registry = Metrics.NewCustomRegistry();
        var factory = Metrics.WithCustomRegistry(registry);
        var metrics = new QueryKillerMetrics(factory);
        var killerOptions = Options.Create(options ?? new KillerOptions());
        var service = new QueryKillerService(logger ?? NullLogger<QueryKillerService>.Instance, client, killerOptions, metrics);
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

    [Fact]
    public async Task Prepared_Statement_Is_Killed()
    {
        var (service, client, _, _) = Build(AliceMayTake60Seconds());

        client.Processlist.Add(MakeEntry(1, "alice", command: "Execute", time: 60));
        client.Processlist.Add(MakeEntry(2, "alice", command: "Execute", time: 60, info: "INSERT INTO t SELECT 1"));

        await service.RunOnceAsync(CancellationToken.None);

        Assert.Equal([1L], client.Killed);
    }

    [Fact]
    public async Task Nothing_More_Is_Fetched_When_The_Process_List_Shows_Enough()
    {
        var (service, client, registry, _) = Build(AliceMayTake60Seconds());

        client.Processlist.Add(MakeEntry(1, "alice", time: 60));
        client.Processlist.Add(MakeEntry(2, "alice", time: 60, info: "INSERT INTO t WITH x AS (SELECT 1) SELECT"));
        client.Processlist.Add(MakeEntry(3, "alice", time: 59, info: CutWith));
        client.Processlist.Add(MakeEntry(4, "bob", time: 999, info: CutWith));
        client.Processlist.Add(MakeEntry(5, "alice", command: "Sleep", time: 999, info: null));

        await service.RunOnceAsync(CancellationToken.None);

        Assert.Equal([1L], client.Killed);
        Assert.Empty(client.StatementsCalls);
        Assert.Equal(1, client.ProcesslistCalls);
        // Number 3 may still turn out to be a read.
        Assert.Contains("query_killer_eligible_queries{user=\"alice\"} 2", await Render(registry));
    }

    [Fact]
    public async Task Statements_Are_Fetched_Once_For_All_Unclear_Queries()
    {
        var (service, client, _, _) = Build(AliceMayTake60Seconds());

        client.Processlist.Add(MakeEntry(1, "alice", time: 60, info: CutWith));
        client.Processlist.Add(MakeEntry(2, "alice", time: 61, info: CutWith));
        client.Processlist.Add(MakeEntry(3, "alice", time: 62, command: "Execute", info: CutWith));
        client.Processlist.Add(MakeEntry(4, "alice", time: 63));
        client.Statements[1] = CutWith + ") SELECT 1";
        client.Statements[2] = CutWith + ") INSERT INTO t SELECT 1";
        client.Statements[3] = CutWith + ") SELECT 1";

        await service.RunOnceAsync(CancellationToken.None);

        Assert.Equal([1L, 2L, 3L], Assert.Single(client.StatementsCalls));
        Assert.Equal(2, client.ProcesslistCalls);
        Assert.Equal([4L, 1L, 3L], client.Killed);
    }

    [Theory]
    [InlineData(CutWith + ") INSERT INTO t SELECT 1")]
    [InlineData(CutWith)]
    [InlineData("/*! INSERT INTO t */ SELECT 1")]
    [InlineData(null)] // finished
    public async Task Unclear_Query_That_Is_No_Read_Is_Not_Killed(string? statement)
    {
        var (service, client, _, _) = Build(AliceMayTake60Seconds());

        client.Processlist.Add(MakeEntry(1, "alice", time: 60, info: CutWith));
        if (statement != null) client.Statements[1] = statement;

        await service.RunOnceAsync(CancellationToken.None);

        Assert.Empty(client.Killed);
        Assert.Single(client.StatementsCalls);
        Assert.Equal(1, client.ProcesslistCalls);
    }

    [Theory]
    [InlineData(1, "alice", "Query", 60, CutWith, true)]
    [InlineData(1, "alice", "Query", 61, CutWith, true)]
    [InlineData(2, "alice", "Query", 60, CutWith, false)]
    [InlineData(1, "bob", "Query", 60, CutWith, false)]
    [InlineData(1, "Alice", "Query", 60, CutWith, false)]
    [InlineData(1, "alice", "Sleep", 60, null, false)]
    [InlineData(1, "alice", "Sleep", 60, CutWith, false)]
    [InlineData(1, "alice", "Query", 60, "INSERT INTO t SELECT 1", false)]
    [InlineData(1, "alice", "Query", 0, CutWith, false)]
    [InlineData(1, "alice", "Query", 59, CutWith, false)]
    public async Task Unclear_Read_Is_Only_Killed_If_It_Still_Runs(
        long id, string user, string command, long time, string? info, bool killed)
    {
        var (service, client, _, _) = Build(AliceMayTake60Seconds());

        client.Processlist.Add(MakeEntry(1, "alice", time: 60, info: CutWith));
        client.Statements[1] = CutWith + ") SELECT 1";
        client.SecondProcesslist = [MakeEntry(id, user, command, time, info)];

        await service.RunOnceAsync(CancellationToken.None);

        Assert.Equal(2, client.ProcesslistCalls);
        Assert.Equal(killed ? [1L] : [], client.Killed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Failing_To_Check_Unclear_Queries_Is_A_Failed_Poll_That_Still_Kills_What_Is_Clear(bool inSecondList)
    {
        var logger = new RecordingLogger<QueryKillerService>();
        var (service, client, registry, _) = Build(AliceMayTake60Seconds(), logger);

        client.Processlist.Add(MakeEntry(1, "alice", time: 60, info: CutWith));
        client.Processlist.Add(MakeEntry(2, "alice", time: 60));
        client.Statements[1] = CutWith + ") SELECT 1";
        Task Fail() => throw new InvalidOperationException("db down");
        if (inSecondList)
        {
            client.OnGetStatements = () =>
            {
                client.OnGetProcessList = Fail;
                return Task.CompletedTask;
            };
        }
        else
        {
            client.OnGetStatements = Fail;
        }

        await service.RunOnceAsync(CancellationToken.None);
        client.OnGetProcessList = null;
        await service.RunOnceAsync(CancellationToken.None);

        Assert.Equal([2L, 2L], client.Killed);
        var rendered = await Render(registry);
        Assert.Contains("query_killer_db_connection_errors_total 2", rendered);
        Assert.Contains("query_killer_polls_total{result=\"error\"} 2", rendered);
        Assert.DoesNotContain("query_killer_polls_total{result=\"success\"}", rendered);
        // Not "recovered" and an error again on every poll.
        Assert.Single(logger.Entries, e => e.Level == LogLevel.Error);
        Assert.DoesNotContain(logger.Entries, e => e.Message.Contains("recovered"));
    }

    [Theory]
    [InlineData(false, "Killed query")]
    [InlineData(true, "[DryRun] Would kill query")]
    public async Task Unclear_Read_Is_Logged_With_What_The_Process_List_Showed(bool dryRun, string message)
    {
        var logger = new RecordingLogger<QueryKillerService>();
        var options = AliceMayTake60Seconds();
        options.DryRun = dryRun;
        var (service, client, registry, _) = Build(options, logger);

        client.Processlist.Add(MakeEntry(1, "alice", time: 60, info: CutWith));
        client.Statements[1] = CutWith + ") SELECT 'secret'";

        await service.RunOnceAsync(CancellationToken.None);

        Assert.Equal(dryRun ? [] : [1L], client.Killed);
        Assert.Contains($"query_killer_kills_total{{user=\"alice\",dry_run=\"{(dryRun ? "true" : "false")}\"}} 1", await Render(registry));
        Assert.Equal(
            $"{message} Id=1 User=alice Time=60s Db=demo Host=10.0.0.1:1000 Info=\"{CutWith}\"",
            Assert.Single(logger.Entries).Message);
    }

    // As SHOW PROCESSLIST cuts it: more brackets, and then a SELECT or an INSERT, may follow.
    private const string CutWith = "WITH x AS (SELECT 1";

    private static KillerOptions AliceMayTake60Seconds() => new()
    {
        UserTimeouts = new Dictionary<string, int> { { "alice", 60 } }
    };

    private static async Task<string> Render(CollectorRegistry registry)
    {
        using var ms = new MemoryStream();
        await registry.CollectAndExportAsTextAsync(ms);
        ms.Position = 0;
        using var reader = new StreamReader(ms);
        return await reader.ReadToEndAsync();
    }
}
