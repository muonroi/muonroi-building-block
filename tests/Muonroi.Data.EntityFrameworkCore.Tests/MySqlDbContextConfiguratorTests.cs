using System.Net;
using System.Net.Sockets;
using System.Text;
using Muonroi.Data.EntityFrameworkCore.MySql;

namespace Muonroi.Data.EntityFrameworkCore.Tests;

internal sealed class FakeMySqlHandshakeServer : IDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _acceptLoop;

    public int Port { get; }

    public FakeMySqlHandshakeServer(string serverVersion = "8.0.35")
    {
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _acceptLoop = Task.Run(() => AcceptLoopAsync(serverVersion, _cts.Token));
    }

    public string ConnectionString =>
        $"Server=127.0.0.1;Port={Port};User ID=root;Password=;Database=test;SslMode=None;Pooling=false;";

    private async Task AcceptLoopAsync(string serverVersion, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (SocketException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }

            _ = Task.Run(() => HandleClientAsync(client, serverVersion, ct), ct);
        }
    }

    private static async Task HandleClientAsync(TcpClient client, string serverVersion, CancellationToken ct)
    {
        using (client)
        {
            try
            {
                NetworkStream stream = client.GetStream();

                // 1. Send MySQL v10 initial handshake greeting (sequence = 0)
                byte[] greeting = BuildHandshakePacket(serverVersion);
                await stream.WriteAsync(greeting, ct).ConfigureAwait(false);
                await stream.FlushAsync(ct).ConfigureAwait(false);

                // 2. Read client HandshakeResponse41 packet
                byte[] header = new byte[4];
                int read = await ReadExactAsync(stream, header, ct).ConfigureAwait(false);
                if (read < 4)
                {
                    return;
                }

                int payloadLen = header[0] | (header[1] << 8) | (header[2] << 16);
                byte clientSeq = header[3];
                if (payloadLen > 0 && payloadLen < 65536)
                {
                    byte[] payload = new byte[payloadLen];
                    await ReadExactAsync(stream, payload, ct).ConfigureAwait(false);
                }

                // 3. Send MySQL OK packet (sequence = clientSeq + 1)
                byte[] okPacket =
                [
                    0x07, 0x00, 0x00, (byte)(clientSeq + 1),
                    0x00, // OK header
                    0x00, // affected rows
                    0x00, // last insert id
                    0x02, 0x00, // SERVER_STATUS_AUTOCOMMIT
                    0x00, 0x00 // warnings
                ];
                await stream.WriteAsync(okPacket, ct).ConfigureAwait(false);
                await stream.FlushAsync(ct).ConfigureAwait(false);

                // 4. Handle any follow-up commands (e.g. SET NAMES / COM_QUIT)
                while (!ct.IsCancellationRequested)
                {
                    int cmdHeaderRead = await ReadExactAsync(stream, header, ct).ConfigureAwait(false);
                    if (cmdHeaderRead < 4)
                    {
                        break;
                    }

                    int cmdLen = header[0] | (header[1] << 8) | (header[2] << 16);
                    byte cmdSeq = header[3];
                    byte[] cmdPayload = new byte[cmdLen];
                    if (cmdLen > 0)
                    {
                        await ReadExactAsync(stream, cmdPayload, ct).ConfigureAwait(false);
                    }

                    if (cmdLen > 0 && cmdPayload[0] == 0x01) // COM_QUIT
                    {
                        break;
                    }

                    byte[] cmdOk =
                    [
                        0x07, 0x00, 0x00, (byte)(cmdSeq + 1),
                        0x00, 0x00, 0x00, 0x02, 0x00, 0x00, 0x00
                    ];
                    await stream.WriteAsync(cmdOk, ct).ConfigureAwait(false);
                    await stream.FlushAsync(ct).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
            {
                // Expected when client disconnects or server shuts down
                System.Diagnostics.Debug.WriteLine($"[FakeMySqlHandshakeServer] client closed: {ex.Message}");
            }
        }
    }

    private static async Task<int> ReadExactAsync(NetworkStream stream, byte[] buffer, CancellationToken ct)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), ct).ConfigureAwait(false);
            if (n == 0)
            {
                return offset;
            }

            offset += n;
        }

        return offset;
    }

    private static byte[] BuildHandshakePacket(string serverVersion)
    {
        using MemoryStream ms = new();
        // Protocol version 10
        ms.WriteByte(0x0a);
        // Server version (null-terminated ASCII)
        ms.Write(Encoding.ASCII.GetBytes(serverVersion));
        ms.WriteByte(0x00);
        // Connection id (4 bytes LE)
        ms.Write([0x01, 0x00, 0x00, 0x00]);
        // Auth plugin data part 1 (8 bytes)
        ms.Write([0x31, 0x32, 0x33, 0x34, 0x35, 0x36, 0x37, 0x38]);
        // Filler
        ms.WriteByte(0x00);
        // Capability flags lower 2 bytes: LONG_PASSWORD | FOUND_ROWS | LONG_FLAG | CONNECT_WITH_DB | PROTOCOL_41 | TRANSACTIONS | SECURE_CONNECTION (0xa20f)
        ms.Write([0x0f, 0xa2]);
        // Character set: utf8mb4_general_ci (45)
        ms.WriteByte(0x2d);
        // Status flags (2 bytes): SERVER_STATUS_AUTOCOMMIT
        ms.Write([0x02, 0x00]);
        // Capability flags upper 2 bytes: CLIENT_PLUGIN_AUTH (0x0008)
        ms.Write([0x08, 0x00]);
        // Length of auth-plugin-data (21 = 8 + 13)
        ms.WriteByte(21);
        // Reserved (10 zero bytes)
        ms.Write(new byte[10]);
        // Auth plugin data part 2 (12 bytes + null terminator)
        ms.Write([0x39, 0x30, 0x31, 0x32, 0x33, 0x34, 0x35, 0x36, 0x37, 0x38, 0x39, 0x30, 0x00]);
        // Auth plugin name (null-terminated)
        ms.Write(Encoding.ASCII.GetBytes("mysql_native_password"));
        ms.WriteByte(0x00);

        byte[] payload = ms.ToArray();
        byte[] packet = new byte[4 + payload.Length];
        packet[0] = (byte)(payload.Length & 0xff);
        packet[1] = (byte)((payload.Length >> 8) & 0xff);
        packet[2] = (byte)((payload.Length >> 16) & 0xff);
        packet[3] = 0x00; // sequence 0
        Buffer.BlockCopy(payload, 0, packet, 4, payload.Length);
        return packet;
    }

    public void Dispose()
    {
        _cts.Cancel();
        _listener.Stop();
        try
        {
            _acceptLoop.Wait(TimeSpan.FromSeconds(1));
        }
        catch (AggregateException ex)
        {
            System.Diagnostics.Debug.WriteLine($"[FakeMySqlHandshakeServer] dispose wait: {ex.Message}");
        }

        _cts.Dispose();
    }
}

public class MySqlDbContextConfiguratorTests
{
    private sealed class TestMySqlDbContext(
        DbContextOptions<TestMySqlDbContext> options,
        IMediator mediator)
        : MDbContext(options, mediator, new TestLicenseGuard(), null, new MDateTimeService())
    {
    }

    [Fact]
    public void Configure_Configures_MySql_Options_Using_AutoDetected_ServerVersion()
    {
        using FakeMySqlHandshakeServer server = new("8.0.35");
        MySqlDbContextConfigurator<TestMySqlDbContext> configurator = new();
        DbContextOptionsBuilder<TestMySqlDbContext> builder = new();

        configurator.Configure(builder, server.ConnectionString);

        builder.IsConfigured.Should().BeTrue();
        builder.Options.Extensions.Should().Contain(e => e.GetType().Name.Contains("MySql", StringComparison.OrdinalIgnoreCase));
    }
}
