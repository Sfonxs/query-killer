using System.Buffers.Binary;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

public enum Stall
{
    Nowhere,
    Login,
    SessionSetup,
    ConnectionIdLookup,
    ProcessList,
}

/// <summary>
/// Just enough of a SingleStore server for the killer to log in over TLS and poll, that can stop answering at a
/// chosen point while it keeps the connection open. The SingleStore dev image has no TLS, and a server that hangs
/// after the TLS handshake is what the connector's own connect timeout doesn't cover.
/// </summary>
internal sealed class FakeTlsSingleStore : IAsyncDisposable
{
    private const int LongLong = 8;
    private const int VarString = 253;

    private static readonly byte[] Ok = [0, 0, 0, 2, 0, 0, 0];
    private static readonly byte[] EndOfRows = [0xfe, 0, 0, 2, 0];
    private static readonly X509Certificate2 Certificate = CreateCertificate();

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stopping = new();
    private TaskCompletionSource _stallOver = new();
    private int _accepted;
    private int _open;

    public FakeTlsSingleStore()
    {
        _listener.Start();
        _ = AcceptAsync();
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    /// <summary>Where connections stop getting answers. Takes effect on the next request that gets there.</summary>
    public volatile Stall StallAt;

    /// <summary>How long every answer after the TLS handshake takes.</summary>
    public TimeSpan AnswerDelay { get; init; }

    /// <summary>Released every time a connection gets stuck at the stall.</summary>
    public SemaphoreSlim Stalled { get; } = new(0);

    public int AcceptedConnections => Volatile.Read(ref _accepted);

    public int OpenConnections => Volatile.Read(ref _open);

    /// <summary>Answer everything again, the requests that were left waiting included.</summary>
    public void Recover()
    {
        StallAt = Stall.Nowhere;
        Interlocked.Exchange(ref _stallOver, new TaskCompletionSource()).SetResult();
    }

    public ValueTask DisposeAsync()
    {
        _stopping.Cancel();
        _listener.Dispose();
        return ValueTask.CompletedTask;
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (true)
            {
                var client = await _listener.AcceptTcpClientAsync(_stopping.Token);
                _ = ServeAsync(client, Interlocked.Increment(ref _accepted));
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
        {
            // Disposed.
        }
    }

    private async Task ServeAsync(TcpClient client, int connectionId)
    {
        Interlocked.Increment(ref _open);
        try
        {
            using (client)
            {
                var plain = new PacketStream(client.GetStream());
                await plain.WriteAsync(Handshake(connectionId));
                await plain.ReadAsync(_stopping.Token); // the client asks for TLS

                await using var tls = new SslStream(client.GetStream());
                await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = Certificate }, _stopping.Token);
                await ServeAsync(new PacketStream(tls) { Sequence = plain.Sequence }, connectionId);
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or SocketException)
        {
            // The client went away, or the test is over.
        }
        finally
        {
            Interlocked.Decrement(ref _open);
        }
    }

    private async Task ServeAsync(PacketStream stream, int connectionId)
    {
        await stream.ReadAsync(_stopping.Token);
        await Task.Delay(AnswerDelay, _stopping.Token);
        await AnswerAsync(Stall.Login, stream, [Ok]);

        while (true)
        {
            stream.Sequence = 0;
            var request = await stream.ReadAsync(_stopping.Token);
            if (request[0] == 1) return; // quit
            await Task.Delay(AnswerDelay, _stopping.Token);

            var sql = Encoding.UTF8.GetString(request.AsSpan(1));
            if (sql.Contains("@@memsql_version"))
            {
                await AnswerAsync(Stall.SessionSetup, stream, Rows(
                    [("CONNECTION_ID()", LongLong), ("VERSION()", VarString), ("@@memsql_version", VarString), ("@@aggregator_id", LongLong)],
                    [connectionId.ToString(), "5.7.32", "8.9.10", "1"]));
            }
            else if (sql == "SELECT CONNECTION_ID()")
            {
                await AnswerAsync(Stall.ConnectionIdLookup, stream, Rows([("CONNECTION_ID()", LongLong)], [connectionId.ToString()]));
            }
            else if (sql == "SHOW PROCESSLIST")
            {
                await AnswerAsync(Stall.ProcessList, stream, Rows(
                    [("Id", LongLong), ("User", VarString), ("Host", VarString), ("db", VarString), ("Command", VarString), ("Time", LongLong), ("State", VarString), ("Info", VarString)],
                    [connectionId.ToString(), "killer", "localhost", "", "Query", "0", "", sql]));
            }
            else
            {
                await stream.WriteAsync(Ok);
            }
        }
    }

    private async Task AnswerAsync(Stall point, PacketStream stream, byte[][] packets)
    {
        var stallOver = _stallOver.Task;
        if (StallAt == point)
        {
            Stalled.Release();
            // Notice it when the client closes the connection meanwhile, as a server's socket would.
            var clientLeft = stream.ReadAheadAsync(_stopping.Token);
            await await Task.WhenAny(stallOver, clientLeft).WaitAsync(_stopping.Token);
        }
        foreach (var packet in packets) await stream.WriteAsync(packet);
    }

    private static byte[] Handshake(int connectionId)
    {
        // Protocol 4.1, native password and TLS; the client then sends its login over TLS.
        const uint capabilities = 0x1 | 0x2 | 0x4 | 0x8 | 0x200 | 0x800 | 0x2000 | 0x8000 | 0x20000 | 0x80000;
        var packet = new MemoryStream();
        packet.WriteByte(10);
        packet.Write("5.7.32\0"u8);
        packet.Write(BitConverter.GetBytes(connectionId));
        packet.Write("12345678\0"u8);
        packet.Write(BitConverter.GetBytes((ushort)(capabilities & 0xffff)));
        packet.Write([0x21, 2, 0]);
        packet.Write(BitConverter.GetBytes((ushort)(capabilities >> 16)));
        packet.WriteByte(21);
        packet.Write(new byte[10]);
        packet.Write("901234567890\0mysql_native_password\0"u8);
        return packet.ToArray();
    }

    private static byte[][] Rows((string Name, int Type)[] columns, string[] row) =>
    [
        [(byte)columns.Length],
        .. columns.Select(Column),
        EndOfRows,
        row.SelectMany(Text).ToArray(),
        EndOfRows,
    ];

    private static byte[] Column((string Name, int Type) column) =>
    [
        .. Text("def"), .. Text(""), .. Text(""), .. Text(""), .. Text(column.Name), .. Text(column.Name),
        12, 0x21, 0, 0, 4, 0, 0, (byte)column.Type, 0, 0, 0, 0, 0,
    ];

    private static byte[] Text(string value) => [(byte)value.Length, .. Encoding.UTF8.GetBytes(value)];

    private static X509Certificate2 CreateCertificate()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=fake", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }

    /// <summary>MySQL packets: three bytes length, one byte sequence number, payload.</summary>
    private sealed class PacketStream(Stream stream)
    {
        public byte Sequence { get; set; }

        private Task<(byte Sequence, byte[] Payload)>? _ahead;

        public Task ReadAheadAsync(CancellationToken cancellationToken) => _ahead ??= ReadPacketAsync(cancellationToken);

        public async Task<byte[]> ReadAsync(CancellationToken cancellationToken)
        {
            var read = _ahead ?? ReadPacketAsync(cancellationToken);
            _ahead = null;
            var (sequence, payload) = await read;
            Sequence = (byte)(sequence + 1);
            return payload;
        }

        private async Task<(byte, byte[])> ReadPacketAsync(CancellationToken cancellationToken)
        {
            var header = new byte[4];
            await stream.ReadExactlyAsync(header, cancellationToken);
            var payload = new byte[header[0] | header[1] << 8 | header[2] << 16];
            await stream.ReadExactlyAsync(payload, cancellationToken);
            return (header[3], payload);
        }

        public async Task WriteAsync(byte[] payload)
        {
            var packet = new byte[payload.Length + 4];
            BinaryPrimitives.WriteInt32LittleEndian(packet, payload.Length);
            packet[3] = Sequence++;
            payload.CopyTo(packet, 4);
            await stream.WriteAsync(packet);
        }
    }
}
