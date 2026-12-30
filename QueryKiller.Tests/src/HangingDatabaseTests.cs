using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Prometheus;

/// <summary>A server that hangs after the TLS handshake, which the connector's own connect timeout doesn't cover.</summary>
public class HangingDatabaseTests
{
    // Everything below takes at most 5 seconds; this only ends a test that would hang.
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(15);

    [Theory]
    [InlineData(Stall.Login)]
    [InlineData(Stall.SessionSetup)]
    [InlineData(Stall.ConnectionIdLookup)]
    [InlineData(Stall.ProcessList)]
    public async Task Hang_Over_Tls_Is_A_Failed_Poll_And_The_Next_One_Recovers(Stall stall)
    {
        await using var server = new FakeTlsSingleStore { StallAt = stall };
        await using var client = NewClient(server);
        var logger = new RecordingLogger<QueryKillerService>();
        var (service, metrics) = NewService(client, logger);

        await service.RunOnceAsync(TestContext.Current.CancellationToken).WaitAsync(Patience, TestContext.Current.CancellationToken);

        Assert.Equal(1, metrics.Polls.WithLabels("error").Value);
        Assert.Equal(1, metrics.DbConnectionErrors.Value);
        Assert.StartsWith("Failed to fetch SHOW PROCESSLIST", Assert.Single(logger.Entries, e => e.Level == LogLevel.Error).Message);

        server.Recover();
        await service.RunOnceAsync(TestContext.Current.CancellationToken).WaitAsync(Patience, TestContext.Current.CancellationToken);

        Assert.Equal(1, metrics.Polls.WithLabels("success").Value);
        // The connection that hung is closed, only the new one is left.
        await WaitUntilAsync(() => server.OpenConnections == 1);
        Assert.Equal(2, server.AcceptedConnections);
    }

    [Theory]
    [InlineData(Stall.Login)]
    [InlineData(Stall.SessionSetup)]
    [InlineData(Stall.ConnectionIdLookup)]
    [InlineData(Stall.ProcessList)]
    public async Task Shutdown_During_A_Hang_Is_Immediate(Stall stall)
    {
        await using var server = new FakeTlsSingleStore { StallAt = stall };
        await using var client = NewClient(server, timeoutSeconds: 30);
        var logger = new RecordingLogger<QueryKillerHostedService>();
        var services = new ServiceCollection()
            .AddSingleton<ISingleStoreClient>(client)
            .AddSingleton<IQueryKillerService>(NewService(client, NullLogger<QueryKillerService>.Instance).Service)
            .BuildServiceProvider();
        var hostedService = new QueryKillerHostedService(services, logger, Options.Create(new KillerOptions()));

        await hostedService.StartAsync(TestContext.Current.CancellationToken);
        Assert.True(await server.Stalled.WaitAsync(Patience, TestContext.Current.CancellationToken));

        // On a thread of its own: cancelling can block too.
        var stopwatch = Stopwatch.StartNew();
        await Task.Run(() => hostedService.StopAsync(CancellationToken.None), TestContext.Current.CancellationToken)
            .WaitAsync(Patience, TestContext.Current.CancellationToken);

        Assert.InRange(stopwatch.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(3));
        Assert.Contains(logger.Entries, e => e.Message == "query-killer hosted service loop has stopped.");
        Assert.DoesNotContain(logger.Entries, e => e.Level >= LogLevel.Warning);
    }

    [Fact]
    public async Task Slow_Server_Gets_The_Time_Of_A_Command_For_Every_Answer_Of_The_Connect()
    {
        // Four answers of 1 second: longer than the connect timeout, but each within the command timeout.
        await using var server = new FakeTlsSingleStore { AnswerDelay = TimeSpan.FromSeconds(1) };
        await using var client = NewClient(server, timeoutSeconds: 2);
        var (service, metrics) = NewService(client, NullLogger<QueryKillerService>.Instance);

        await service.RunOnceAsync(TestContext.Current.CancellationToken).WaitAsync(Patience, TestContext.Current.CancellationToken);

        Assert.Equal(1, metrics.Polls.WithLabels("success").Value);
        Assert.Equal(1, server.AcceptedConnections);
    }

    [Fact]
    public async Task Connects_That_Hang_Do_Not_Pile_Up()
    {
        await using var server = new FakeTlsSingleStore { StallAt = Stall.Login };
        await using var client = new SingleStoreClient(NullLogger<SingleStoreClient>.Instance, NewOptions(server))
        {
            ConnectDeadline = TimeSpan.FromMilliseconds(500),
        };
        var (service, metrics) = NewService(client, NullLogger<QueryKillerService>.Instance);

        for (var i = 0; i < 20; i++) await service.RunOnceAsync(TestContext.Current.CancellationToken);

        // Every poll fails and counts, but only the first five open a connection.
        Assert.Equal(20, metrics.DbConnectionErrors.Value);
        Assert.Equal(5, server.AcceptedConnections);

        server.Recover();
        await WaitUntilAsync(() => server.OpenConnections == 0);
        for (var i = 0; i < 100 && metrics.Polls.WithLabels("success").Value == 0; i++)
        {
            await service.RunOnceAsync(TestContext.Current.CancellationToken);
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
        Assert.Equal(1, metrics.Polls.WithLabels("success").Value);
        Assert.Equal(1, server.OpenConnections);
    }

    [Fact]
    public async Task Connects_That_Never_End_Do_Not_Stop_New_Attempts_For_Ever()
    {
        await using var server = new FakeTlsSingleStore { StallAt = Stall.Login };
        await using var client = new SingleStoreClient(NullLogger<SingleStoreClient>.Instance, NewOptions(server))
        {
            ConnectDeadline = TimeSpan.FromMilliseconds(500),
            HangingConnectRetryInterval = TimeSpan.FromSeconds(1),
        };
        var (service, metrics) = NewService(client, NullLogger<QueryKillerService>.Instance);

        for (var i = 0; i < 6; i++) await service.RunOnceAsync(TestContext.Current.CancellationToken);
        Assert.Equal(5, server.AcceptedConnections);

        // New connections are answered again, but the five that hung never are.
        server.StallAt = Stall.Nowhere;
        await Task.Delay(TimeSpan.FromSeconds(1.1), TestContext.Current.CancellationToken);
        await service.RunOnceAsync(TestContext.Current.CancellationToken);

        Assert.Equal(1, metrics.Polls.WithLabels("success").Value);
        Assert.Equal(6, server.OpenConnections);
    }

    private static SingleStoreClient NewClient(FakeTlsSingleStore server, int timeoutSeconds = 1) =>
        new(NullLogger<SingleStoreClient>.Instance, NewOptions(server, timeoutSeconds));

    private static IOptions<SingleStoreOptions> NewOptions(FakeTlsSingleStore server, int timeoutSeconds = 1) =>
        Options.Create(new SingleStoreOptions
        {
            Host = "127.0.0.1",
            Port = server.Port,
            User = "killer",
            Password = "secret",
            SslMode = "Required",
            ConnectTimeoutSeconds = timeoutSeconds,
            CommandTimeoutSeconds = timeoutSeconds,
        });

    private static (QueryKillerService Service, QueryKillerMetrics Metrics) NewService(SingleStoreClient client, ILogger<QueryKillerService> logger)
    {
        var metrics = new QueryKillerMetrics(Metrics.WithCustomRegistry(Metrics.NewCustomRegistry()));
        return (new QueryKillerService(logger, client, Options.Create(new KillerOptions()), metrics), metrics);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var stopwatch = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(stopwatch.Elapsed < Patience, "Condition not met in time.");
            await Task.Delay(20);
        }
    }
}
