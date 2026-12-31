using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Prometheus;
using SingleStoreConnector;

[Collection(SingleStoreCollection.Name)]
public class SingleStoreClientTests
{
    private readonly SingleStoreTestFixture _fixture;

    public SingleStoreClientTests(SingleStoreTestFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task Connection_String_Turns_Off_What_The_Killer_Does_Not_Use()
    {
        await using var client = NewClient(3306);

        var connectionString = new SingleStoreConnectionStringBuilder(client.BuildConnectionString());

        // On by default since SingleStoreConnector 1.4: one more SET SESSION statement on every connect.
        Assert.False(connectionString.EnableExtendedDataTypes);
        Assert.False(connectionString.Pooling);
        // On by default: a second connection to kill our own command when it times out.
        Assert.Equal(-1, connectionString.CancellationTimeout);
        Assert.Equal(30u, connectionString.Keepalive);
    }

    [Theory]
    [InlineData("None", SingleStoreSslMode.None)]
    [InlineData("Preferred", SingleStoreSslMode.Preferred)]
    [InlineData("Required", SingleStoreSslMode.Required)]
    [InlineData("VerifyCA", SingleStoreSslMode.VerifyCA)]
    [InlineData("verifyca", SingleStoreSslMode.VerifyCA)]
    [InlineData("VerifyFull", SingleStoreSslMode.VerifyFull)]
    public async Task Connection_String_Keeps_The_Configured_Ssl_Mode(string configured, SingleStoreSslMode expected)
    {
        await using var client = new SingleStoreClient(
            NullLogger<SingleStoreClient>.Instance, Options.Create(new SingleStoreOptions { SslMode = configured }));

        Assert.Equal(expected, new SingleStoreConnectionStringBuilder(client.BuildConnectionString()).SslMode);
    }

    [Fact]
    public async Task Connecting_Sends_No_Set_Session_Statement()
    {
        await using var proxy = new TcpProxy(_fixture.Host, _fixture.Port);
        await using var client = NewClient(proxy.Port);

        await client.GetProcessListAsync(TestContext.Current.CancellationToken);

        Assert.Contains("SHOW PROCESSLIST", proxy.Sent);
        Assert.DoesNotContain("SET SESSION", proxy.Sent, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Statements_Are_Only_Fetched_Of_The_Given_Ids_And_Up_To_100000_Characters()
    {
        await using var proxy = new TcpProxy(_fixture.Host, _fixture.Port);
        await using var client = NewClient(proxy.Port);
        await using var other = new SingleStoreConnection(_fixture.BuildConnectionString(_fixture.AdminUser, _fixture.AdminPassword));
        await other.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = other.CreateCommand();
        command.CommandText = "SELECT CONNECTION_ID()";
        var id = Convert.ToInt64(await command.ExecuteScalarAsync(TestContext.Current.CancellationToken));
        var statement = $"SELECT SLEEP(3) AS n /* {new string('x', 1_000_000)} */";
        command.CommandText = statement;
        var running = command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        await Task.Delay(1000, TestContext.Current.CancellationToken);

        var others = await client.GetStatementsAsync([999_999_998, 999_999_999], TestContext.Current.CancellationToken);
        var given = await client.GetStatementsAsync([id, 999_999_999], TestContext.Current.CancellationToken);

        Assert.Empty(others);
        Assert.Contains("WHERE ID IN (999999998,999999999)", proxy.Sent);
        // MariaDB cuts it at 64 KB by itself.
        Assert.Equal(statement[..(_fixture.IsMariaDb ? 65_535 : 100_000)], Assert.Single(given).Value);
        Assert.Equal(id, given.Keys.Single());
        await running;
    }

    [Fact]
    public async Task Hanging_Database_Fails_Fetching_Statements_Instead_Of_Blocking_It()
    {
        await using var proxy = new TcpProxy(_fixture.Host, _fixture.Port);
        await using var client = NewClient(proxy.Port);
        await client.GetStatementsAsync([1], TestContext.Current.CancellationToken);

        proxy.Freeze();
        var statements = client.GetStatementsAsync([1], TestContext.Current.CancellationToken);
        await Task.WhenAny(statements, Task.Delay(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken));
        Assert.True(statements.IsFaulted);

        proxy.Unfreeze();
        await client.GetStatementsAsync([1], TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Killing_A_Query_That_Is_Already_Gone_Is_Not_An_Error()
    {
        await using var client = NewClient(_fixture.Port, _fixture.Host);
        var connectionId = await client.GetOwnConnectionIdAsync(TestContext.Current.CancellationToken);

        await client.KillQueryAsync(999_999_999, TestContext.Current.CancellationToken);

        // Any other error than "unknown thread id" would have thrown and reset the connection.
        Assert.Equal(connectionId, await client.GetOwnConnectionIdAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Database_Outage_Is_Metered_Logged_Once_And_Recovered_From()
    {
        await using var proxy = new TcpProxy(_fixture.Host, _fixture.Port);
        await using var client = NewClient(proxy.Port);
        var logger = new RecordingLogger<QueryKillerService>();
        var metrics = new QueryKillerMetrics(Metrics.WithCustomRegistry(Metrics.NewCustomRegistry()));
        var service = new QueryKillerService(logger, client, Options.Create(new KillerOptions()), metrics);

        await service.RunOnceAsync(TestContext.Current.CancellationToken);
        var firstConnectionId = await client.GetOwnConnectionIdAsync(TestContext.Current.CancellationToken);
        Assert.Equal(1, metrics.Polls.WithLabels("success").Value);

        // Server gone: the open connection breaks, then new ones are refused.
        proxy.GoDown();
        await service.RunOnceAsync(TestContext.Current.CancellationToken);
        await service.RunOnceAsync(TestContext.Current.CancellationToken);
        await service.RunOnceAsync(TestContext.Current.CancellationToken);
        Assert.Equal(3, metrics.Polls.WithLabels("error").Value);
        Assert.Equal(3, metrics.DbConnectionErrors.Value);
        Assert.Single(logger.Entries, e => e.Level == LogLevel.Error);

        // Back: the next poll reconnects by itself.
        proxy.GoUp();
        await service.RunOnceAsync(TestContext.Current.CancellationToken);
        Assert.Equal(2, metrics.Polls.WithLabels("success").Value);
        Assert.Equal(3, metrics.DbConnectionErrors.Value);
        Assert.Contains(logger.Entries, e => e.Message == "SingleStore connection recovered after 3 consecutive failures.");
        Assert.NotEqual(firstConnectionId, await client.GetOwnConnectionIdAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Hanging_Database_Fails_The_Poll_Instead_Of_Blocking_It()
    {
        await using var proxy = new TcpProxy(_fixture.Host, _fixture.Port);
        await using var client = NewClient(proxy.Port);
        var metrics = new QueryKillerMetrics(Metrics.WithCustomRegistry(Metrics.NewCustomRegistry()));
        var service = new QueryKillerService(
            NullLogger<QueryKillerService>.Instance, client, Options.Create(new KillerOptions()), metrics);

        await service.RunOnceAsync(TestContext.Current.CancellationToken);

        proxy.Freeze();
        await service.RunOnceAsync(TestContext.Current.CancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
        Assert.Equal(1, metrics.DbConnectionErrors.Value);

        proxy.Unfreeze();
        await service.RunOnceAsync(TestContext.Current.CancellationToken);
        Assert.Equal(2, metrics.Polls.WithLabels("success").Value);
    }

    private SingleStoreClient NewClient(int port, string host = "127.0.0.1") => new(
        NullLogger<SingleStoreClient>.Instance,
        Options.Create(new SingleStoreOptions
        {
            Host = host,
            Port = port,
            User = _fixture.AdminUser,
            Password = _fixture.AdminPassword,
            SslMode = "None",
            AllowPublicKeyRetrieval = true,
            ConnectTimeoutSeconds = 2,
            CommandTimeoutSeconds = 2,
        }));
}
