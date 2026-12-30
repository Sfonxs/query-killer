using System.Data;
using Microsoft.Extensions.Options;
using SingleStoreConnector;

internal sealed class SingleStoreClient : ISingleStoreClient, IAsyncDisposable
{
    // SingleStore reports unknown thread / process ids via MySQL error code 1094 ("Unknown thread id").
    private const int UnknownThreadIdErrorCode = 1094;

    private readonly ILogger<SingleStoreClient> _logger;
    private readonly SingleStoreOptions _options;
    // Single lock serializes both connection lifecycle AND command execution so we never run two
    // commands concurrently on the shared connection (SingleStoreConnection is not thread-safe).
    private readonly SemaphoreSlim _lock = new(1, 1);
    private SingleStoreConnection? _connection;
    private long? _ownConnectionId;
    private bool _disposed;

    public SingleStoreClient(ILogger<SingleStoreClient> logger, IOptions<SingleStoreOptions> options)
    {
        _logger = logger;
        _options = options.Value;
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

        if (_connection != null)
        {
            try { await _connection.DisposeAsync().ConfigureAwait(false); } catch { /* swallow */ }
            _connection = null;
            _ownConnectionId = null;
        }

        var connection = new SingleStoreConnection(BuildConnectionString());
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

            await using var idCommand = connection.CreateCommand();
            idCommand.CommandText = "SELECT CONNECTION_ID()";
            var result = await idCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            _ownConnectionId = Convert.ToInt64(result);
        }
        catch
        {
            // Anything after a successful OpenAsync (e.g. CONNECTION_ID lookup) failing would
            // otherwise leak this connection because it never gets stored in _connection.
            try { await connection.DisposeAsync().ConfigureAwait(false); } catch { /* swallow */ }
            _ownConnectionId = null;
            throw;
        }

        _connection = connection;
        _logger.LogInformation("Connected to SingleStore at {Host}:{Port} as {User}, ConnectionId={ConnectionId}",
            _options.Host, _options.Port, _options.User, _ownConnectionId);
        return _connection;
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

            var entries = new List<ProcessListEntry>();
            await using var command = connection.CreateCommand();
            command.CommandText = "SHOW PROCESSLIST";

            try
            {
                await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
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
            }
            catch
            {
                await ResetConnectionLockedAsync().ConfigureAwait(false);
                throw;
            }

            return entries;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task KillQueryAsync(long processId, CancellationToken cancellationToken)
    {
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var connection = await EnsureConnectionLockedAsync(cancellationToken).ConfigureAwait(false);

            await using var command = connection.CreateCommand();
            // KILL QUERY only stops the running query but leaves the client's connection alive.
            // The id is appended numerically; SingleStore does not support parameter binding for KILL.
            command.CommandText = $"KILL QUERY {processId}";

            try
            {
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (SingleStoreException ex) when (ex.Number == UnknownThreadIdErrorCode)
            {
                // The query already finished. Treat as a non-fatal race.
                _logger.LogDebug("KILL QUERY {ProcessId} reported unknown thread id (already gone).", processId);
            }
            catch
            {
                await ResetConnectionLockedAsync().ConfigureAwait(false);
                throw;
            }
        }
        finally
        {
            _lock.Release();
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
            try { await _connection.DisposeAsync().ConfigureAwait(false); } catch { /* swallow */ }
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
        if (_connection != null)
        {
            try { await _connection.DisposeAsync().ConfigureAwait(false); } catch { /* swallow */ }
            _connection = null;
        }
        _lock.Dispose();
    }
}
