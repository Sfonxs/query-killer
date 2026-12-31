using System.Diagnostics;
using System.Runtime.CompilerServices;
using SingleStoreConnector;

// One fixture for every test class that needs SingleStore, and those classes never run at the same time:
// they share its users and look at the same process list.
[CollectionDefinition(Name)]
public class SingleStoreCollection : ICollectionFixture<SingleStoreTestFixture>
{
    public const string Name = "SingleStore";
}

/// <summary>
/// Reuses (or boots) the `singlestore` container defined in the project's docker-compose.yml.
/// Rationale: the SingleStore dev image is multi-GB and slow to initialize, so we never tear it
/// down between test runs. If a container named "singlestore" is already running on the host
/// we connect to its mapped port; otherwise we run `docker compose up -d singlestore` once.
///
/// Override discovery with env vars when needed:
///   SINGLESTORE_TEST_HOST  (default: localhost)
///   SINGLESTORE_TEST_PORT  (default: discovered from running container, fallback 3306)
///   SINGLESTORE_TEST_USER  (default: root)
///   SINGLESTORE_TEST_PASS  (default: root)
/// </summary>
public class SingleStoreTestFixture : IAsyncLifetime
{
    public const string RootUser = "root";
    public const string RootPassword = "root";
    public const string VictimUser = "killable_user";
    public const string VictimPassword = "victim-pw";
    public const string SafeUser = "safe_user";
    public const string SafePassword = "safe-pw";

    public const string WritableTable = "query_killer_tests.numbers";

    private const string ContainerName = "singlestore";
    private const int InternalPort = 3306;

    public string Host { get; private set; } = "localhost";
    public int Port { get; private set; } = InternalPort;
    public string AdminUser { get; private set; } = RootUser;
    public string AdminPassword { get; private set; } = RootPassword;
    public bool IsMariaDb { get; private set; }

    public async ValueTask InitializeAsync()
    {
        ResolveEndpoint();
        await WaitUntilReadyAsync();
        await CreateUsersAsync();
    }

    // Heavy image: never tear it down. Subsequent test runs reuse the same container.
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private void ResolveEndpoint()
    {
        AdminUser = Environment.GetEnvironmentVariable("SINGLESTORE_TEST_USER") ?? RootUser;
        AdminPassword = Environment.GetEnvironmentVariable("SINGLESTORE_TEST_PASS") ?? RootPassword;

        var envHost = Environment.GetEnvironmentVariable("SINGLESTORE_TEST_HOST");
        var envPort = Environment.GetEnvironmentVariable("SINGLESTORE_TEST_PORT");
        if (!string.IsNullOrWhiteSpace(envHost) && int.TryParse(envPort, out var explicitPort))
        {
            Host = envHost;
            Port = explicitPort;
            return;
        }

        if (TryGetMappedHostPort(ContainerName, InternalPort, out var existingPort))
        {
            Port = existingPort;
            return;
        }

        var composeFile = LocateComposeFile();
        Console.WriteLine($"[SingleStoreTestFixture] No '{ContainerName}' container running; starting via {composeFile} ...");
        RunOrThrow("docker", $"compose -f \"{composeFile}\" up -d {ContainerName}");

        if (!TryGetMappedHostPort(ContainerName, InternalPort, out var startedPort))
        {
            throw new InvalidOperationException(
                $"`docker compose up -d {ContainerName}` succeeded but the container is not running. " +
                "Inspect with `docker compose logs singlestore`.");
        }
        Port = startedPort;
    }

    private async Task WaitUntilReadyAsync()
    {
        // The dev image opens port 3306 well before the SQL engine finishes booting
        // and applies ROOT_PASSWORD, so we retry the SELECT 1 probe up to ~120s.
        var deadline = DateTime.UtcNow.AddSeconds(120);
        Exception? lastError = null;

        while (DateTime.UtcNow < deadline)
        {
            try
            {
                await using var connection = new SingleStoreConnection(BuildConnectionString(AdminUser, AdminPassword));
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = "SELECT 1";
                await command.ExecuteScalarAsync();
                return;
            }
            catch (Exception ex)
            {
                lastError = ex;
                await Task.Delay(1000);
            }
        }

        throw new TimeoutException(
            $"SingleStore at {Host}:{Port} did not become ready within 120s. Last error: {lastError?.Message}");
    }

    private async Task CreateUsersAsync()
    {
        await using var connection = new SingleStoreConnection(BuildConnectionString(AdminUser, AdminPassword));
        await connection.OpenAsync();
        IsMariaDb = connection.ServerVersion.Contains("MariaDB");

        await ExecuteAsync(connection, "CREATE DATABASE IF NOT EXISTS query_killer_tests");
        await ExecuteAsync(connection, $"CREATE TABLE IF NOT EXISTS {WritableTable} (n INT)");
        await ExecuteAsync(connection, $"DROP USER IF EXISTS '{VictimUser}'@'%'");
        await ExecuteAsync(connection, $"DROP USER IF EXISTS '{SafeUser}'@'%'");
        await ExecuteAsync(connection, $"CREATE USER '{VictimUser}'@'%' IDENTIFIED BY '{VictimPassword}'");
        await ExecuteAsync(connection, $"CREATE USER '{SafeUser}'@'%' IDENTIFIED BY '{SafePassword}'");
        await ExecuteAsync(connection, $"GRANT SELECT ON *.* TO '{VictimUser}'@'%'");
        await ExecuteAsync(connection, $"GRANT SELECT ON *.* TO '{SafeUser}'@'%'");
        await ExecuteAsync(connection, $"GRANT INSERT, DELETE ON query_killer_tests.* TO '{VictimUser}'@'%'");
    }

    public string BuildConnectionString(string user, string password)
    {
        return new SingleStoreConnectionStringBuilder
        {
            Server = Host,
            Port = (uint)Port,
            UserID = user,
            Password = password,
            Pooling = false,
            AllowPublicKeyRetrieval = true,
            SslMode = SingleStoreSslMode.None,
        }.ConnectionString;
    }

    private static async Task ExecuteAsync(SingleStoreConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private static bool TryGetMappedHostPort(string containerName, int containerPort, out int hostPort)
    {
        hostPort = 0;
        var id = Run("docker", $"ps --filter name=^{containerName}$ --filter status=running --format \"{{{{.ID}}}}\"")?.Trim();
        if (string.IsNullOrEmpty(id)) return false;
        var firstId = id.Split('\n', StringSplitOptions.RemoveEmptyEntries).First().Trim();

        var portOutput = Run("docker", $"port {firstId} {containerPort}/tcp")?.Trim();
        if (string.IsNullOrEmpty(portOutput)) return false;

        // Output: "0.0.0.0:25602\n[::]:25602" — take the first IPv4 mapping.
        foreach (var line in portOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith("[")) continue;
            var lastColon = trimmed.LastIndexOf(':');
            if (lastColon >= 0 && int.TryParse(trimmed[(lastColon + 1)..], out var p))
            {
                hostPort = p;
                return true;
            }
        }
        return false;
    }

    private static string LocateComposeFile([CallerFilePath] string fixtureFilePath = "")
    {
        var dir = new FileInfo(fixtureFilePath).Directory;
        while (dir != null)
        {
            var candidate = Path.Combine(dir.FullName, "docker-compose.yml");
            if (File.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        throw new FileNotFoundException(
            "docker-compose.yml not found in any parent directory of the test fixture source file.");
    }

    private static void RunOrThrow(string file, string args)
    {
        var (exit, stdout, stderr) = RunFull(file, args);
        if (exit != 0)
        {
            throw new InvalidOperationException(
                $"`{file} {args}` failed (exit {exit}).\nSTDOUT:\n{stdout}\nSTDERR:\n{stderr}");
        }
    }

    private static string? Run(string file, string args)
    {
        var (exit, stdout, _) = RunFull(file, args);
        return exit == 0 ? stdout : null;
    }

    private static (int exitCode, string stdout, string stderr) RunFull(string file, string args)
    {
        var psi = new ProcessStartInfo(file, args)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        using var proc = Process.Start(psi)
            ?? throw new InvalidOperationException($"Failed to start process: {file} {args}");
        var stdout = proc.StandardOutput.ReadToEnd();
        var stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        return (proc.ExitCode, stdout, stderr);
    }
}
