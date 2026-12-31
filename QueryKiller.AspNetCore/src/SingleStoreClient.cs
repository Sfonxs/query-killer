using System.Data;
using System.Diagnostics;
using Microsoft.Extensions.Options;
using SingleStoreConnector;

internal sealed class SingleStoreClient : ISingleStoreClient, IAsyncDisposable
{
    // SingleStore reports unknown thread / process ids via MySQL error code 1094 ("Unknown thread id").
    private const int UnknownThreadIdErrorCode = 1094;

    // How many connects that hang may stay open at the usual pace, see DisposeWhenConnectedAsync.
    private const int MaxHangingConnects = 5;

    private readonly ILogger<SingleStoreClient> _logger;
    private readonly SingleStoreOptions _options;
    // Single lock serializes both connection lifecycle AND command execution so we never run two
    // commands concurrently on the shared connection (SingleStoreConnection is not thread-safe).
    private readonly SemaphoreSlim _lock = new(1, 1);
    private SingleStoreConnection? _connection;
    private long? _ownConnectionId;
    private int _hangingConnects;
    private long _lastConnectTimestamp;
    private bool _disposed;

    // Limit for a whole connect, the CONNECTION_ID lookup included. The connector's own ConnectionTimeout doesn't apply
    // any more once TLS is up: a server that hangs then would block us for ever. After TLS a connect needs four answers
    // (login, SET NAMES, server details, CONNECTION_ID). Each may take as long as a command, so that a server that is
    // slow but works, when long queries most need killing, doesn't make us start over for ever.
    internal TimeSpan ConnectDeadline { get; init; }

    // With MaxHangingConnects open, only try a new one this often.
    internal TimeSpan HangingConnectRetryInterval { get; init; } = TimeSpan.FromMinutes(1);

    public SingleStoreClient(ILogger<SingleStoreClient> logger, IOptions<SingleStoreOptions> options)
    {
        _logger = logger;
        _options = options.Value;
        ConnectDeadline = TimeSpan.FromSeconds(_options.ConnectTimeoutSeconds + 4L * _options.CommandTimeoutSeconds);
    }

    internal string BuildConnectionString()
    {
        var builder = new SingleStoreConnectionStringBuilder
        {
            Server = _options.Host,
            Port = (uint)_options.Port,
            UserID = _options.User,
            Password = _options.Password,
            ConnectionTimeout = (uint)_options.ConnectTimeoutSeconds,
            DefaultCommandTimeout = (uint)_options.CommandTimeoutSeconds,
            AllowPublicKeyRetrieval = _options.AllowPublicKeyRetrieval,
            Pooling = false,
            // On by default since SingleStoreConnector 1.4, which then runs an extra SET SESSION statement
            // on every connect. We only read SHOW PROCESSLIST, so we don't need the VECTOR and BSON types.
            EnableExtendedDataTypes = false,
            // Close the socket when a command times out. By default the connector first opens a second connection to
            // send KILL QUERY for it, which has no time limit over TLS and is of no use: we drop the connection anyway.
            CancellationTimeout = -1,
            // Notice that the server's host is gone, so a connect that hangs on it ends too: within a minute on an idle
            // connection, after TCP's own limit of roughly 15 minutes when something we sent wasn't acknowledged.
            Keepalive = 30,
        };

        if (!string.IsNullOrWhiteSpace(_options.Database))
        {
            builder.Database = _options.Database;
        }

        if (Enum.TryParse<SingleStoreSslMode>(_options.SslMode, ignoreCase: true, out var sslMode))
        {
            builder.SslMode = sslMode;
        }

        return builder.ConnectionString;
    }

    // Caller MUST hold _lock.
    private async Task<SingleStoreConnection> EnsureConnectionLockedAsync(CancellationToken cancellationToken)
    {
        if (_connection != null && _connection.State == ConnectionState.Open)
        {
            return _connection;
        }

        await ResetConnectionLockedAsync().ConfigureAwait(false);

        var hangingConnects = Volatile.Read(ref _hangingConnects);
        if (hangingConnects >= MaxHangingConnects && Stopwatch.GetElapsedTime(_lastConnectTimestamp) < HangingConnectRetryInterval)
        {
            throw new TimeoutException($"{hangingConnects} earlier connects to SingleStore still hang, not trying another one yet.");
        }

        _lastConnectTimestamp = Stopwatch.GetTimestamp();
        var connect = ConnectAsync();
        try
        {
            (_connection, _ownConnectionId) = await connect.WaitAsync(ConnectDeadline, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _ = DisposeWhenConnectedAsync(connect);
            if (ex is TimeoutException && !connect.IsCompleted)
            {
                throw new TimeoutException($"Connecting to SingleStore took longer than {ConnectDeadline}.", ex);
            }
            throw;
        }

        _logger.LogInformation("Connected to SingleStore at {Host}:{Port} as {User}, ConnectionId={ConnectionId}",
            _options.Host, _options.Port, _options.User, _ownConnectionId);
        return _connection;
    }

    private async Task<(SingleStoreConnection Connection, long Id)> ConnectAsync()
    {
        var connection = new SingleStoreConnection(BuildConnectionString());
        try
        {
            await connection.OpenAsync().ConfigureAwait(false);

            await using var idCommand = connection.CreateCommand();
            idCommand.CommandText = "SELECT CONNECTION_ID()";
            var result = await idCommand.ExecuteScalarAsync().ConfigureAwait(false);
            return (connection, Convert.ToInt64(result));
        }
        catch
        {
            // Anything after a successful OpenAsync (e.g. CONNECTION_ID lookup) failing would
            // otherwise leak this connection because it never gets stored in _connection.
            try { await connection.DisposeAsync().ConfigureAwait(false); } catch { /* swallow */ }
            throw;
        }
    }

    // The connector gives us no way to close the socket of a connect that hangs: disposing the connection does nothing
    // until the connect ends. So clean up when it does: the server answers, closes the connection or turns out to be gone.
    private async Task DisposeWhenConnectedAsync(Task<(SingleStoreConnection Connection, long Id)> connect)
    {
        Interlocked.Increment(ref _hangingConnects);
        try
        {
            var (connection, _) = await connect.ConfigureAwait(false);
            await connection.DisposeAsync().ConfigureAwait(false);
        }
        catch
        {
            /* swallow */
        }
        finally
        {
            Interlocked.Decrement(ref _hangingConnects);
        }
    }

    public async Task<long> GetOwnConnectionIdAsync(CancellationToken cancellationToken)
    {
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await EnsureConnectionLockedAsync(cancellationToken).ConfigureAwait(false);
            return _ownConnectionId ?? throw new InvalidOperationException("Connection ID not initialized.");
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<IReadOnlyList<ProcessListEntry>> GetProcessListAsync(CancellationToken cancellationToken)
    {
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var connection = await EnsureConnectionLockedAsync(cancellationToken).ConfigureAwait(false);

            var read = ReadProcessListAsync(connection);
            await WaitForCommandLockedAsync(read, cancellationToken).ConfigureAwait(false);
            return await read.ConfigureAwait(false);
        }
        finally
        {
            _lock.Release();
        }
    }

    private static async Task<IReadOnlyList<ProcessListEntry>> ReadProcessListAsync(SingleStoreConnection connection)
    {
        var entries = new List<ProcessListEntry>();
        await using var command = connection.CreateCommand();
        command.CommandText = "SHOW PROCESSLIST";

        await using var reader = await command.ExecuteReaderAsync().ConfigureAwait(false);
        while (await reader.ReadAsync().ConfigureAwait(false))
        {
            entries.Add(new ProcessListEntry(
                Id: ReadInt64(reader, "Id"),
                User: ReadString(reader, "User") ?? string.Empty,
                Host: ReadString(reader, "Host") ?? string.Empty,
                Db: ReadString(reader, "db"),
                Command: ReadString(reader, "Command") ?? string.Empty,
                TimeSeconds: ReadInt64(reader, "Time"),
                State: ReadString(reader, "State"),
                Info: ReadString(reader, "Info")
            ));
        }

        return entries;
    }

    public async Task<IReadOnlyDictionary<long, string?>> GetStatementsAsync(IEnumerable<long> ids, CancellationToken cancellationToken)
    {
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var connection = await EnsureConnectionLockedAsync(cancellationToken).ConfigureAwait(false);

            var read = ReadStatementsAsync(connection, ids);
            await WaitForCommandLockedAsync(read, cancellationToken).ConfigureAwait(false);
            return await read.ConfigureAwait(false);
        }
        finally
        {
            _lock.Release();
        }
    }

    private static async Task<IReadOnlyDictionary<long, string?>> ReadStatementsAsync(SingleStoreConnection connection, IEnumerable<long> ids)
    {
        var statements = new Dictionary<long, string?>();
        await using var command = connection.CreateCommand();
        // Not SHOW FULL PROCESSLIST: the connector would read everyone's statements, of up to 100 MB each, into memory.
        command.CommandText = $"SELECT ID, LEFT(INFO, 100000) AS Info FROM information_schema.PROCESSLIST WHERE ID IN ({string.Join(',', ids)})";

        await using var reader = await command.ExecuteReaderAsync().ConfigureAwait(false);
        while (await reader.ReadAsync().ConfigureAwait(false))
        {
            statements[ReadInt64(reader, "ID")] = ReadString(reader, "Info");
        }

        return statements;
    }

    public async Task KillQueryAsync(long processId, CancellationToken cancellationToken)
    {
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var connection = await EnsureConnectionLockedAsync(cancellationToken).ConfigureAwait(false);
            await WaitForCommandLockedAsync(SendKillAsync(connection, processId), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task SendKillAsync(SingleStoreConnection connection, long processId)
    {
        await using var command = connection.CreateCommand();
        // KILL QUERY only stops the running query but leaves the client's connection alive.
        // The id is appended numerically; SingleStore does not support parameter binding for KILL.
        command.CommandText = $"KILL QUERY {processId}";

        try
        {
            await command.ExecuteNonQueryAsync().ConfigureAwait(false);
        }
        catch (SingleStoreException ex) when (ex.Number == UnknownThreadIdErrorCode)
        {
            // The query already finished. Treat as a non-fatal race.
            _logger.LogDebug("KILL QUERY {ProcessId} reported unknown thread id (already gone).", processId);
        }
    }

    // Caller MUST hold _lock. Commands don't get the cancellation token themselves: the connector would answer a
    // cancellation by opening a second connection to send KILL QUERY, and block the shutdown if that one hangs.
    private async Task WaitForCommandLockedAsync(Task command, CancellationToken cancellationToken)
    {
        try
        {
            await command.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await ResetConnectionLockedAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async Task CloseAsync()
    {
        await _lock.WaitAsync().ConfigureAwait(false);
        try
        {
            await ResetConnectionLockedAsync().ConfigureAwait(false);
        }
        finally
        {
            _lock.Release();
        }
    }

    // Caller MUST hold _lock.
    private async Task ResetConnectionLockedAsync()
    {
        if (_connection != null)
        {
            // Normally immediate. If it isn't, it goes on in the background.
            try { await _connection.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); } catch { /* swallow */ }
            _connection = null;
            _ownConnectionId = null;
        }
    }

    private static long ReadInt64(IDataRecord reader, string column)
    {
        var ordinal = reader.GetOrdinal(column);
        if (reader.IsDBNull(ordinal)) return 0;
        return Convert.ToInt64(reader.GetValue(ordinal));
    }

    private static string? ReadString(IDataRecord reader, string column)
    {
        var ordinal = reader.GetOrdinal(column);
        if (reader.IsDBNull(ordinal)) return null;
        return Convert.ToString(reader.GetValue(ordinal));
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await ResetConnectionLockedAsync().ConfigureAwait(false);
        _lock.Dispose();
    }
}
