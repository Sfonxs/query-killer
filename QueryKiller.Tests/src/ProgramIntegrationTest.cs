using System.Net;
using Microsoft.Extensions.DependencyInjection;
using SingleStoreConnector;

[Collection(SingleStoreCollection.Name)]
public class ProgramIntegrationTest
{
    private readonly SingleStoreTestFixture _fixture;

    public ProgramIntegrationTest(SingleStoreTestFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task Long_Running_Query_From_Configured_User_Is_Killed()
    {
        await using var factory = NewFactory(dryRun: false, userTimeouts: new()
        {
            { SingleStoreTestFixture.VictimUser, 1 },
        });
        var client = factory.CreateClient();

        // Start a long-running query as the victim user; do not await it.
        await using var victimConnection = new SingleStoreConnection(
            _fixture.BuildConnectionString(SingleStoreTestFixture.VictimUser, SingleStoreTestFixture.VictimPassword));
        await victimConnection.OpenAsync(TestContext.Current.CancellationToken);
        await using var sleepCommand = victimConnection.CreateCommand();
        sleepCommand.CommandText = "SELECT SLEEP(30)";

        var sleepTask = sleepCommand.ExecuteScalarAsync(TestContext.Current.CancellationToken);

        await WaitUntilQueryRunningAsync(SingleStoreTestFixture.VictimUser);

        await RunOnceAsync(factory);

        // SingleStore's KILL QUERY raises "Query execution was interrupted" on the victim
        // connection. (MySQL's KILL QUERY would instead let SELECT SLEEP() return 1.)
        // Accept either signal as evidence of a successful kill.
        await AssertQueryKilledAsync(sleepTask, TimeSpan.FromSeconds(10));

        var metrics = await GetMetricsAsync(client);
        Assert.Contains($"query_killer_kills_total{{user=\"{SingleStoreTestFixture.VictimUser}\",dry_run=\"false\"}} 1", metrics);
    }

    // Longer than the 100 bytes SHOW PROCESSLIST shows.
    private const string LongComment = "/* SLEEP xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx */";
    private const string LongWith = "WITH x AS (SELECT SLEEP(@seconds) AS slept " + LongComment + ") ";

    [Theory]
    [InlineData("(SELECT SLEEP(@seconds))", false)]
    [InlineData(LongComment + " SELECT SLEEP(@seconds)", false)]
    [InlineData(LongWith + "SELECT slept FROM x", false)]
    [InlineData("SELECT SLEEP(@seconds)", true)]
    [InlineData(LongWith + "SELECT slept FROM x", true)]
    public async Task Long_Running_Read_Is_Killed(string sql, bool prepare)
    {
        await using var factory = NewFactory(dryRun: false, userTimeouts: new()
        {
            { SingleStoreTestFixture.VictimUser, 1 },
        });
        await using var connection = await OpenVictimConnectionAsync();
        await using var command = await NewCommandAsync(connection, sql, seconds: 30, prepare);

        var query = command.ExecuteScalarAsync(TestContext.Current.CancellationToken);
        await WaitUntilQueryRunningAsync(SingleStoreTestFixture.VictimUser);
        await RunOnceAsync(factory);

        await AssertQueryKilledAsync(query, TimeSpan.FromSeconds(10));
    }

    // Not worth reading other people's 100 MB statements for.
    [Theory]
    [InlineData("\U0001F600", 100)]
    [InlineData("x", 100_000)]
    public async Task Long_Running_Read_Whose_Keyword_Is_Out_Of_Sight_Is_Not_Killed(string character, int count)
    {
        Assert.SkipWhen(_fixture.IsMariaDb && count == 100, "Only SingleStore ends the text at an emoji.");

        await using var factory = NewFactory(dryRun: false, userTimeouts: new()
        {
            { SingleStoreTestFixture.VictimUser, 1 },
        });
        await using var connection = await OpenVictimConnectionAsync();
        var sql = $"/* SLEEP {string.Concat(Enumerable.Repeat(character, count))} */ SELECT SLEEP(@seconds)";
        await using var command = await NewCommandAsync(connection, sql, seconds: 4, prepare: false);

        var query = command.ExecuteScalarAsync(TestContext.Current.CancellationToken);
        await WaitUntilQueryRunningAsync(SingleStoreTestFixture.VictimUser);
        await RunOnceAsync(factory);

        Assert.Equal(0, Convert.ToInt32(await query));
    }

    // The table holds 1 and 2 before each of these.
    [Theory]
    [InlineData(LongWith + "INSERT INTO " + SingleStoreTestFixture.WritableTable + " SELECT 3 + slept FROM x", false, "1,2,3")]
    [InlineData(LongWith + "DELETE FROM " + SingleStoreTestFixture.WritableTable + " WHERE n > 1 + (SELECT slept FROM x)", false, "1")]
    [InlineData("INSERT INTO " + SingleStoreTestFixture.WritableTable + " " + LongWith + "SELECT 3 + slept FROM x", false, "1,2,3")]
    [InlineData("INSERT INTO " + SingleStoreTestFixture.WritableTable + " SELECT 3 + SLEEP(@seconds)", true, "1,2,3")]
    public async Task Long_Running_Write_Is_Not_Killed(string sql, bool prepare, string expected)
    {
        Assert.SkipWhen(_fixture.IsMariaDb && sql.StartsWith("WITH"), "MariaDB 11.8 has no WITH ... INSERT or DELETE.");

        await using var factory = NewFactory(dryRun: false, userTimeouts: new()
        {
            { SingleStoreTestFixture.VictimUser, 1 },
        });
        await using var connection = await OpenVictimConnectionAsync();
        await using var reset = connection.CreateCommand();
        reset.CommandText = $"DELETE FROM {SingleStoreTestFixture.WritableTable}; INSERT INTO {SingleStoreTestFixture.WritableTable} VALUES (1), (2)";
        await reset.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        await using var command = await NewCommandAsync(connection, sql, seconds: 4, prepare);

        var write = command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        await WaitUntilQueryRunningAsync(SingleStoreTestFixture.VictimUser);
        await RunOnceAsync(factory);
        Assert.False(write.IsCompleted);

        await write;
        await using var result = connection.CreateCommand();
        result.CommandText = $"SELECT GROUP_CONCAT(n ORDER BY n) FROM {SingleStoreTestFixture.WritableTable}";
        Assert.Equal(expected, await result.ExecuteScalarAsync(TestContext.Current.CancellationToken));
    }

    private async Task<SingleStoreConnection> OpenVictimConnectionAsync()
    {
        var connection = new SingleStoreConnection(
            _fixture.BuildConnectionString(SingleStoreTestFixture.VictimUser, SingleStoreTestFixture.VictimPassword));
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        return connection;
    }

    private static async Task<SingleStoreCommand> NewCommandAsync(SingleStoreConnection connection, string sql, int seconds, bool prepare)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("@seconds", seconds);
        if (prepare) await command.PrepareAsync(TestContext.Current.CancellationToken);
        return command;
    }

    private static async Task AssertQueryKilledAsync(Task<object?> sleepTask, TimeSpan timeout)
    {
        try
        {
            var result = await AwaitWithTimeoutAsync(sleepTask, timeout);
            // MySQL semantics: SLEEP returns 1 when interrupted.
            Assert.Equal(1, Convert.ToInt32(result));
        }
        catch (SingleStoreException ex) when (ex.Message.Contains("interrupted", StringComparison.OrdinalIgnoreCase))
        {
            // SingleStore semantics: server raises "Query execution was interrupted".
        }
    }

    [Fact]
    public async Task Long_Running_Query_From_Unconfigured_User_Is_Not_Killed()
    {
        await using var factory = NewFactory(dryRun: false, userTimeouts: new()
        {
            { SingleStoreTestFixture.VictimUser, 1 },
            // safe_user intentionally not present
        });

        await using var safeConnection = new SingleStoreConnection(
            _fixture.BuildConnectionString(SingleStoreTestFixture.SafeUser, SingleStoreTestFixture.SafePassword));
        await safeConnection.OpenAsync(TestContext.Current.CancellationToken);
        await using var sleepCommand = safeConnection.CreateCommand();
        sleepCommand.CommandText = "SELECT SLEEP(3)";

        var sleepTask = sleepCommand.ExecuteScalarAsync(TestContext.Current.CancellationToken);

        await WaitUntilQueryRunningAsync(SingleStoreTestFixture.SafeUser);

        await RunOnceAsync(factory);

        var sleepResult = await AwaitWithTimeoutAsync(sleepTask, TimeSpan.FromSeconds(10));
        // SLEEP() returns 0 on normal completion (not interrupted).
        Assert.Equal(0, Convert.ToInt32(sleepResult));
    }

    [Fact]
    public async Task User_That_Differs_Only_In_Case_Is_Not_Killed()
    {
        await using var factory = NewFactory(dryRun: false, userTimeouts: new()
        {
            { SingleStoreTestFixture.VictimUser.ToUpperInvariant(), 1 },
        });
        var client = factory.CreateClient();

        await using var victimConnection = new SingleStoreConnection(
            _fixture.BuildConnectionString(SingleStoreTestFixture.VictimUser, SingleStoreTestFixture.VictimPassword));
        await victimConnection.OpenAsync(TestContext.Current.CancellationToken);
        await using var sleepCommand = victimConnection.CreateCommand();
        sleepCommand.CommandText = "SELECT SLEEP(3)";

        var sleepTask = sleepCommand.ExecuteScalarAsync(TestContext.Current.CancellationToken);

        await WaitUntilQueryRunningAsync(SingleStoreTestFixture.VictimUser);

        await RunOnceAsync(factory);

        var sleepResult = await AwaitWithTimeoutAsync(sleepTask, TimeSpan.FromSeconds(10));
        Assert.Equal(0, Convert.ToInt32(sleepResult));

        var metrics = await GetMetricsAsync(client);
        Assert.DoesNotContain("query_killer_kills_total{", metrics);
    }

    [Fact]
    public async Task DryRun_Increments_Metric_But_Leaves_Query_Alone()
    {
        await using var factory = NewFactory(dryRun: true, userTimeouts: new()
        {
            { SingleStoreTestFixture.VictimUser, 1 },
        });
        var client = factory.CreateClient();

        await using var victimConnection = new SingleStoreConnection(
            _fixture.BuildConnectionString(SingleStoreTestFixture.VictimUser, SingleStoreTestFixture.VictimPassword));
        await victimConnection.OpenAsync(TestContext.Current.CancellationToken);
        await using var sleepCommand = victimConnection.CreateCommand();
        sleepCommand.CommandText = "SELECT SLEEP(3)";

        var sleepTask = sleepCommand.ExecuteScalarAsync(TestContext.Current.CancellationToken);

        await WaitUntilQueryRunningAsync(SingleStoreTestFixture.VictimUser);

        await RunOnceAsync(factory);

        var sleepResult = await AwaitWithTimeoutAsync(sleepTask, TimeSpan.FromSeconds(10));
        // Not killed in DryRun => SLEEP completes normally and returns 0.
        Assert.Equal(0, Convert.ToInt32(sleepResult));

        var metrics = await GetMetricsAsync(client);
        Assert.Contains($"query_killer_kills_total{{user=\"{SingleStoreTestFixture.VictimUser}\",dry_run=\"true\"}} 1", metrics);
    }

    [Fact]
    public async Task Health_Endpoint_Returns_Ok()
    {
        await using var factory = NewFactory(dryRun: false, userTimeouts: new());
        var client = factory.CreateClient();

        var response = await client.GetAsync("/", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("ok", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    private CustomWebApplicationFactory NewFactory(bool dryRun, Dictionary<string, int> userTimeouts)
    {
        return new CustomWebApplicationFactory
        {
            Host = _fixture.Host,
            Port = _fixture.Port,
            User = _fixture.AdminUser,
            Password = _fixture.AdminPassword,
            DryRun = dryRun,
            UserTimeouts = userTimeouts,
        };
    }

    private static async Task RunOnceAsync(CustomWebApplicationFactory factory)
    {
        using var scope = factory.Services.CreateScope();
        var killer = scope.ServiceProvider.GetRequiredService<IQueryKillerService>();
        await killer.RunOnceAsync(CancellationToken.None);
    }

    private async Task WaitUntilQueryRunningAsync(string user, long minTimeSeconds = 2, TimeSpan? timeout = null)
    {
        timeout ??= TimeSpan.FromSeconds(15);
        var deadline = DateTime.UtcNow + timeout.Value;

        await using var connection = new SingleStoreConnection(
            _fixture.BuildConnectionString(_fixture.AdminUser, _fixture.AdminPassword));
        await connection.OpenAsync();

        while (DateTime.UtcNow < deadline)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "SHOW PROCESSLIST";
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                var rowUser = Convert.ToString(reader["User"]) ?? string.Empty;
                var info = reader["Info"] == DBNull.Value ? null : Convert.ToString(reader["Info"]);
                var time = reader["Time"] == DBNull.Value ? 0 : Convert.ToInt64(reader["Time"]);
                if (rowUser == user
                    && (info?.Contains("SLEEP", StringComparison.OrdinalIgnoreCase) ?? false)
                    && time >= minTimeSeconds)
                {
                    return;
                }
            }

            await Task.Delay(200);
        }

        throw new TimeoutException($"Did not see a running SLEEP query from user '{user}' with Time >= {minTimeSeconds}s within {timeout}.");
    }

    private static async Task<object?> AwaitWithTimeoutAsync(Task<object?> task, TimeSpan timeout)
    {
        var winner = await Task.WhenAny(task, Task.Delay(timeout));
        if (winner != task)
        {
            throw new TimeoutException($"Query did not complete within {timeout}.");
        }
        return await task;
    }

    private static async Task<string> GetMetricsAsync(HttpClient client)
    {
        var response = await client.GetAsync("/metrics");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsStringAsync();
    }
}
