using System.Net;
using Microsoft.Extensions.DependencyInjection;
using MySqlConnector;

public class ProgramIntegrationTest : IClassFixture<SingleStoreTestFixture>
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
        await using var victimConnection = new MySqlConnection(
            _fixture.BuildConnectionString(SingleStoreTestFixture.VictimUser, SingleStoreTestFixture.VictimPassword));
        await victimConnection.OpenAsync();
        await using var sleepCommand = victimConnection.CreateCommand();
        sleepCommand.CommandText = "SELECT SLEEP(30)";

        var sleepTask = sleepCommand.ExecuteScalarAsync();

        await WaitUntilQueryRunningAsync(SingleStoreTestFixture.VictimUser);

        await RunOnceAsync(factory);

        var sleepResult = await AwaitWithTimeoutAsync(sleepTask, TimeSpan.FromSeconds(10));
        // SLEEP() returns 1 when interrupted by KILL QUERY.
        Assert.Equal(1, Convert.ToInt32(sleepResult));

        var metrics = await GetMetricsAsync(client);
        Assert.Contains($"query_killer_kills_total{{user=\"{SingleStoreTestFixture.VictimUser}\",dry_run=\"false\"}} 1", metrics);
    }

    [Fact]
    public async Task Long_Running_Query_From_Unconfigured_User_Is_Not_Killed()
    {
        await using var factory = NewFactory(dryRun: false, userTimeouts: new()
        {
            { SingleStoreTestFixture.VictimUser, 1 },
            // safe_user intentionally not present
        });

        await using var safeConnection = new MySqlConnection(
            _fixture.BuildConnectionString(SingleStoreTestFixture.SafeUser, SingleStoreTestFixture.SafePassword));
        await safeConnection.OpenAsync();
        await using var sleepCommand = safeConnection.CreateCommand();
        sleepCommand.CommandText = "SELECT SLEEP(3)";

        var sleepTask = sleepCommand.ExecuteScalarAsync();

        await WaitUntilQueryRunningAsync(SingleStoreTestFixture.SafeUser);

        await RunOnceAsync(factory);

        var sleepResult = await AwaitWithTimeoutAsync(sleepTask, TimeSpan.FromSeconds(10));
        // SLEEP() returns 0 on normal completion (not interrupted).
        Assert.Equal(0, Convert.ToInt32(sleepResult));
    }

    [Fact]
    public async Task DryRun_Increments_Metric_But_Leaves_Query_Alone()
    {
        await using var factory = NewFactory(dryRun: true, userTimeouts: new()
        {
            { SingleStoreTestFixture.VictimUser, 1 },
        });
        var client = factory.CreateClient();

        await using var victimConnection = new MySqlConnection(
            _fixture.BuildConnectionString(SingleStoreTestFixture.VictimUser, SingleStoreTestFixture.VictimPassword));
        await victimConnection.OpenAsync();
        await using var sleepCommand = victimConnection.CreateCommand();
        sleepCommand.CommandText = "SELECT SLEEP(3)";

        var sleepTask = sleepCommand.ExecuteScalarAsync();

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

        var response = await client.GetAsync("/");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("ok", await response.Content.ReadAsStringAsync());
    }

    private CustomWebApplicationFactory NewFactory(bool dryRun, Dictionary<string, int> userTimeouts)
    {
        return new CustomWebApplicationFactory
        {
            Host = _fixture.Host,
            Port = _fixture.Port,
            User = SingleStoreTestFixture.RootUser,
            Password = SingleStoreTestFixture.RootPassword,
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

        await using var connection = new MySqlConnection(
            _fixture.BuildConnectionString(SingleStoreTestFixture.RootUser, SingleStoreTestFixture.RootPassword));
        await connection.OpenAsync();

        while (DateTime.UtcNow < deadline)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "SHOW PROCESSLIST";
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                var rowUser = Convert.ToString(reader["User"]) ?? string.Empty;
                var command2 = Convert.ToString(reader["Command"]) ?? string.Empty;
                var info = reader["Info"] == DBNull.Value ? null : Convert.ToString(reader["Info"]);
                var time = reader["Time"] == DBNull.Value ? 0 : Convert.ToInt64(reader["Time"]);
                if (rowUser == user
                    && command2.Equals("Query", StringComparison.OrdinalIgnoreCase)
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
