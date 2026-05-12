using MySqlConnector;
using Testcontainers.MySql;

/// <summary>
/// Boots a MySQL container that we use as a stand-in for SingleStore. SingleStore is
/// wire-compatible with the MySQL protocol, and our app uses MySqlConnector
/// (which has first-class SingleStore support contributed via mysql-net/MySqlConnector#968),
/// so SHOW PROCESSLIST, KILL QUERY, SLEEP() and user/grant DDL work identically here.
/// </summary>
public class SingleStoreTestFixture : IAsyncLifetime
{
    public const string RootUser = "root";
    public const string RootPassword = "test-root-password";
    public const string VictimUser = "killable_user";
    public const string VictimPassword = "victim-pw";
    public const string SafeUser = "safe_user";
    public const string SafePassword = "safe-pw";

    public MySqlContainer Container { get; } = new MySqlBuilder("mysql:8.0")
        .WithUsername(RootUser)
        .WithPassword(RootPassword)
        .WithReuse(true)
        .Build();

    public string Host => Container.Hostname;
    public int Port => Container.GetMappedPublicPort(MySqlBuilder.MySqlPort);

    public async Task InitializeAsync()
    {
        await Container.StartAsync();
        await CreateUsersAsync();
    }

    public Task DisposeAsync() => Container.DisposeAsync().AsTask();

    private async Task CreateUsersAsync()
    {
        var builder = new MySqlConnectionStringBuilder
        {
            Server = Host,
            Port = (uint)Port,
            UserID = RootUser,
            Password = RootPassword,
            Pooling = false,
            AllowPublicKeyRetrieval = true,
            SslMode = MySqlSslMode.None,
        };

        await using var connection = new MySqlConnection(builder.ConnectionString);
        await connection.OpenAsync();

        await ExecuteAsync(connection, $"DROP USER IF EXISTS '{VictimUser}'@'%'");
        await ExecuteAsync(connection, $"DROP USER IF EXISTS '{SafeUser}'@'%'");
        await ExecuteAsync(connection, $"CREATE USER '{VictimUser}'@'%' IDENTIFIED BY '{VictimPassword}'");
        await ExecuteAsync(connection, $"CREATE USER '{SafeUser}'@'%' IDENTIFIED BY '{SafePassword}'");
        await ExecuteAsync(connection, $"GRANT SELECT ON *.* TO '{VictimUser}'@'%'");
        await ExecuteAsync(connection, $"GRANT SELECT ON *.* TO '{SafeUser}'@'%'");
        await ExecuteAsync(connection, "FLUSH PRIVILEGES");
    }

    public string BuildConnectionString(string user, string password)
    {
        var builder = new MySqlConnectionStringBuilder
        {
            Server = Host,
            Port = (uint)Port,
            UserID = user,
            Password = password,
            Pooling = false,
            AllowPublicKeyRetrieval = true,
            SslMode = MySqlSslMode.None,
        };
        return builder.ConnectionString;
    }

    private static async Task ExecuteAsync(MySqlConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }
}
