using System.Net;
using System.Net.Sockets;
using System.Text;

/// <summary>
/// Sits between the killer and the database, so a test can record what the killer sends and simulate
/// an outage without touching the shared SingleStore container.
/// </summary>
internal sealed class TcpProxy : IAsyncDisposable
{
    private readonly string _targetHost;
    private readonly int _targetPort;
    private readonly object _lock = new();
    private readonly List<TcpClient> _clients = new();
    private readonly StringBuilder _sent = new();
    private TcpListener? _listener;
    private volatile bool _frozen;

    public int Port { get; private set; }

    public TcpProxy(string targetHost, int targetPort)
    {
        _targetHost = targetHost;
        _targetPort = targetPort;
        GoUp();
    }

    /// <summary>Everything the clients sent so far, one character per byte.</summary>
    public string Sent
    {
        get { lock (_lock) return _sent.ToString(); }
    }

    /// <summary>Accept connections (again), on the same port as before.</summary>
    public void GoUp()
    {
        var listener = new TcpListener(IPAddress.Loopback, Port);
        listener.Start();
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        _listener = listener;
        _ = AcceptAsync(listener);
    }

    /// <summary>Drop every connection and refuse new ones, as when the server goes away.</summary>
    public void GoDown()
    {
        _listener?.Dispose();
        _listener = null;
        lock (_lock)
        {
            _clients.ForEach(c => c.Dispose());
            _clients.Clear();
        }
    }

    /// <summary>Keep connections open but stop answering, as when the server hangs. Lasts until GoDown.</summary>
    public void Freeze() => _frozen = true;

    public void Unfreeze() => _frozen = false;

    public ValueTask DisposeAsync()
    {
        GoDown();
        return ValueTask.CompletedTask;
    }

    private async Task AcceptAsync(TcpListener listener)
    {
        try
        {
            while (true)
            {
                var client = await listener.AcceptTcpClientAsync();
                var server = new TcpClient();
                lock (_lock) _clients.AddRange([client, server]);
                await server.ConnectAsync(_targetHost, _targetPort);
                _ = PumpAsync(client, server, record: true);
                _ = PumpAsync(server, client, record: false);
            }
        }
        catch (Exception ex) when (ex is ObjectDisposedException or SocketException)
        {
            // Went down.
        }
    }

    private async Task PumpAsync(TcpClient from, TcpClient to, bool record)
    {
        var buffer = new byte[16 * 1024];
        try
        {
            int read;
            while ((read = await from.GetStream().ReadAsync(buffer)) > 0)
            {
                if (record)
                {
                    lock (_lock) _sent.Append(Encoding.Latin1.GetString(buffer, 0, read));
                }
                if (_frozen) continue;
                await to.GetStream().WriteAsync(buffer.AsMemory(0, read));
            }
        }
        catch (Exception ex) when (ex is ObjectDisposedException or IOException or InvalidOperationException)
        {
            // Connection closed.
        }
        finally
        {
            from.Dispose();
            to.Dispose();
        }
    }
}
