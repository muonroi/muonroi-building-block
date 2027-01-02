using System.Net.Sockets;
using Muonroi.Core.Abstractions.Exceptions;
using Muonroi.Integration.Connectors.Email;

namespace Muonroi.Integration.Connectors.Tests;

public class SmtpConnectorTests
{
    private static ConnectorContext CreateContext(string configJson, Dictionary<string, string>? credentials = null)
    {
        return new ConnectorContext
        {
            Config = JsonDocument.Parse(configJson),
            InputFacts = new FactBag(),
            Credentials = credentials ?? new Dictionary<string, string>(),
            TenantId = "t1",
            CorrelationId = "c1"
        };
    }

    [Fact]
    public void Metadata_And_ConfigSchema_ArePopulated()
    {
        SmtpConnector connector = new();

        ConnectorMetadata meta = connector.Metadata;
        meta.Type.Should().Be("email");
        meta.DisplayName.Should().Be("Email (SMTP)");
        meta.Category.Should().Be("Communication");
        meta.IconSvg.Should().NotBeNullOrWhiteSpace();
        meta.Description.Should().NotBeNullOrWhiteSpace();
        meta.RequiresCredentials.Should().BeTrue();

        JsonElement schema = connector.GetConfigSchema();
        schema.GetProperty("type").GetString().Should().Be("object");
        schema.GetProperty("properties").TryGetProperty("to", out _).Should().BeTrue();
        schema.GetProperty("properties").TryGetProperty("from", out _).Should().BeTrue();
        schema.GetProperty("properties").TryGetProperty("subject", out _).Should().BeTrue();
        schema.GetProperty("properties").TryGetProperty("body", out _).Should().BeTrue();
        schema.GetProperty("properties").TryGetProperty("isHtml", out _).Should().BeTrue();
    }

    [Fact]
    public async Task ExecuteAsync_NullTo_ThrowsMArgumentException()
    {
        SmtpConnector connector = new();

        Func<Task> act = () => connector.ExecuteAsync(
            CreateContext("""{"to":null}"""),
            CancellationToken.None);

        await act.Should().ThrowAsync<MArgumentException>();
    }

    [Fact]
    public async Task ExecuteAsync_PlainTextWithoutAuth_SendsEmailSuccessfully()
    {
        await using FakeSmtpServer server = new();
        SmtpConnector connector = new();

        ConnectorContext ctx = CreateContext(
            """{"to":"recipient@example.com"}""",
            new Dictionary<string, string>
            {
                ["smtpHost"] = "127.0.0.1",
                ["smtpPort"] = server.Port.ToString()
            });

        ConnectorResult result = await connector.ExecuteAsync(ctx, CancellationToken.None);

        result.Success.Should().BeTrue(result.ErrorMessage);
        result.OutputFacts["emailSent"].Should().Be(true);
        result.OutputFacts["emailTo"].Should().Be("recipient@example.com");
        server.Authenticated.Should().BeFalse();
        server.ReceivedData.Should().Contain("noreply@muonroi.dev");
        server.ReceivedData.Should().Contain("recipient@example.com");
    }

    [Fact]
    public async Task ExecuteAsync_HtmlWithAuthAndPassword_AuthenticatesAndSendsHtml()
    {
        await using FakeSmtpServer server = new();
        SmtpConnector connector = new();

        ConnectorContext ctx = CreateContext(
            """{"to":"to@example.com","from":"sender@example.com","subject":"Hello","body":"<p>Hi</p>","isHtml":true}""",
            new Dictionary<string, string>
            {
                ["smtpHost"] = "127.0.0.1",
                ["smtpPort"] = server.Port.ToString(),
                ["smtpUsername"] = "smtp-user",
                ["smtpPassword"] = "smtp-pass"
            });

        ConnectorResult result = await connector.ExecuteAsync(ctx, CancellationToken.None);

        result.Success.Should().BeTrue(result.ErrorMessage);
        result.OutputFacts["emailSent"].Should().Be(true);
        server.Authenticated.Should().BeTrue();
        server.ReceivedData.Should().Contain("text/html");
        server.ReceivedData.Should().Contain("Subject: Hello");
        server.ReceivedData.Should().Contain("<p>Hi</p>");
    }

    [Fact]
    public async Task ExecuteAsync_WithNullOptionalFieldsAndAuthWithoutPassword_SendsSuccessfully()
    {
        await using FakeSmtpServer server = new();
        SmtpConnector connector = new();

        ConnectorContext ctx = CreateContext(
            """{"to":"to@example.com","from":null,"subject":null,"body":null,"isHtml":false}""",
            new Dictionary<string, string>
            {
                ["smtpHost"] = "127.0.0.1",
                ["smtpPort"] = server.Port.ToString(),
                ["smtpUsername"] = "smtp-user"
            });

        ConnectorResult result = await connector.ExecuteAsync(ctx, CancellationToken.None);

        result.Success.Should().BeTrue(result.ErrorMessage);
        server.Authenticated.Should().BeTrue();
        server.ReceivedData.Should().Contain("noreply@muonroi.dev");
    }

    [Fact]
    public async Task ExecuteAsync_WhenServerRejectsOrUnreachable_ReturnsFail()
    {
        await using FakeSmtpServer rejectingServer = new(rejectData: true);
        SmtpConnector connector = new();

        ConnectorContext ctx = CreateContext(
            """{"to":"to@example.com","subject":"Fail","body":"Body"}""",
            new Dictionary<string, string>
            {
                ["smtpHost"] = "127.0.0.1",
                ["smtpPort"] = rejectingServer.Port.ToString()
            });

        ConnectorResult result = await connector.ExecuteAsync(ctx, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().StartWith("SMTP error:");
    }

    [Fact]
    public async Task TestConnectionAsync_WhenServerAvailable_ReturnsTrue()
    {
        await using FakeSmtpServer server = new();
        SmtpConnector connector = new();

        ConnectorContext ctx = CreateContext(
            "{}",
            new Dictionary<string, string>
            {
                ["smtpHost"] = "127.0.0.1",
                ["smtpPort"] = server.Port.ToString()
            });

        bool ok = await connector.TestConnectionAsync(ctx, CancellationToken.None);

        ok.Should().BeTrue();
    }

    [Fact]
    public async Task TestConnectionAsync_WhenUnreachableOrCancelled_ReturnsFalse()
    {
        SmtpConnector connector = new();
        using CancellationTokenSource cts = new();
        cts.Cancel();

        // Also exercises default host/port fallback when credentials are empty
        bool okDefault = await connector.TestConnectionAsync(CreateContext("{}"), cts.Token);
        okDefault.Should().BeFalse();

        // Also exercises non-numeric port fallback
        ConnectorContext invalidPortCtx = CreateContext(
            "{}",
            new Dictionary<string, string>
            {
                ["smtpHost"] = "127.0.0.1",
                ["smtpPort"] = "not-a-port"
            });
        bool okInvalidPort = await connector.TestConnectionAsync(invalidPortCtx, cts.Token);
        okInvalidPort.Should().BeFalse();

        // Also exercises ExecuteAsync with non-numeric port and default host via cancelled token
        ConnectorResult failExec = await connector.ExecuteAsync(
            CreateContext("""{"to":"a@b.com"}"""),
            cts.Token);
        failExec.Success.Should().BeFalse();
        failExec.ErrorMessage.Should().StartWith("SMTP error:");
    }

    /// <summary>
    /// Minimal in-process loopback SMTP server on 127.0.0.1:0 for deterministic unit testing.
    /// </summary>
    private sealed class FakeSmtpServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _acceptLoop;
        private readonly bool _rejectData;

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
        public bool Authenticated { get; private set; }
        public string ReceivedData { get; private set; } = string.Empty;

        public FakeSmtpServer(bool rejectData = false)
        {
            _rejectData = rejectData;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            _acceptLoop = Task.Run(AcceptLoopAsync);
        }

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_cts.Token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }

                await HandleClientAsync(client);
            }
        }

        private async Task HandleClientAsync(TcpClient client)
        {
            try
            {
                using (client)
                using (NetworkStream stream = client.GetStream())
                using (StreamReader reader = new(stream, Encoding.ASCII, leaveOpen: true))
                using (StreamWriter writer = new(stream, Encoding.ASCII, leaveOpen: true) { NewLine = "\r\n", AutoFlush = true })
                {
                    await writer.WriteLineAsync("220 localhost ESMTP Fake");

                    while (!_cts.IsCancellationRequested)
                    {
                        string? line = await reader.ReadLineAsync(_cts.Token);
                        if (line is null)
                        {
                            break;
                        }

                        if (line.StartsWith("EHLO", StringComparison.OrdinalIgnoreCase))
                        {
                            await writer.WriteLineAsync("250-localhost");
                            await writer.WriteLineAsync("250 AUTH PLAIN");
                        }
                        else if (line.StartsWith("HELO", StringComparison.OrdinalIgnoreCase))
                        {
                            await writer.WriteLineAsync("250 localhost");
                        }
                        else if (line.StartsWith("AUTH", StringComparison.OrdinalIgnoreCase))
                        {
                            Authenticated = true;
                            await writer.WriteLineAsync("235 2.7.0 Authentication successful");
                        }
                        else if (line.StartsWith("MAIL FROM", StringComparison.OrdinalIgnoreCase) ||
                                 line.StartsWith("RCPT TO", StringComparison.OrdinalIgnoreCase))
                        {
                            await writer.WriteLineAsync("250 OK");
                        }
                        else if (line.Equals("DATA", StringComparison.OrdinalIgnoreCase))
                        {
                            if (_rejectData)
                            {
                                await writer.WriteLineAsync("550 Rejected by test server");
                                continue;
                            }

                            await writer.WriteLineAsync("354 Start mail input; end with <CRLF>.<CRLF>");
                            StringBuilder data = new();
                            while (true)
                            {
                                string? dataLine = await reader.ReadLineAsync(_cts.Token);
                                if (dataLine is null || dataLine == ".")
                                {
                                    break;
                                }

                                data.AppendLine(dataLine);
                            }

                            ReceivedData = data.ToString();
                            await writer.WriteLineAsync("250 OK");
                        }
                        else if (line.Equals("QUIT", StringComparison.OrdinalIgnoreCase))
                        {
                            await writer.WriteLineAsync("221 Bye");
                            break;
                        }
                        else
                        {
                            await writer.WriteLineAsync("250 OK");
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (_cts.IsCancellationRequested)
            {
                // Expected during DisposeAsync teardown when client disconnects without QUIT after 550 rejection.
            }
            catch (IOException) when (_cts.IsCancellationRequested)
            {
                // Expected during DisposeAsync teardown when loopback socket closes mid-read.
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _cts.CancelAsync();
            _listener.Stop();
            await _acceptLoop;
            _cts.Dispose();
        }
    }
}
