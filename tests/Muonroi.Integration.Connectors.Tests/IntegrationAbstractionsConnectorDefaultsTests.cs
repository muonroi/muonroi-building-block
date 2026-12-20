namespace Muonroi.Integration.Connectors.Tests;

public sealed class IntegrationAbstractionsConnectorDefaultsTests
{
    private sealed class MinimalConnector : IServiceTaskConnector
    {
        public ConnectorMetadata Metadata { get; } = new()
        {
            Type = "minimal",
            DisplayName = "Minimal",
            Category = "Test",
            IconSvg = "<svg />"
        };

        public Task<ConnectorResult> ExecuteAsync(ConnectorContext context, CancellationToken ct)
            => Task.FromResult(ConnectorResult.Ok());

        public Task<bool> TestConnectionAsync(ConnectorContext context, CancellationToken ct)
            => Task.FromResult(true);

        public JsonElement GetConfigSchema()
        {
            using JsonDocument doc = JsonDocument.Parse("{}");
            return doc.RootElement.Clone();
        }
    }

    private static ConnectorContext CreateContext(JsonDocument config) => new()
    {
        Config = config,
        InputFacts = new FactBag(),
        Credentials = new Dictionary<string, string>(),
        TenantId = "tenant-1",
        CorrelationId = "corr-1"
    };

    [Fact]
    public async Task DefaultInterfaceMethods_WhenNotOverridden_ReturnNull()
    {
        IServiceTaskConnector connector = new MinimalConnector();
        using JsonDocument config = JsonDocument.Parse("{}");
        ConnectorContext context = CreateContext(config);
        ConnectorBrowseQuery query = new(null, null, null, null);

        ConnectorBrowseResult? browseResult = await connector.ListDocumentsAsync(context, query, CancellationToken.None);
        ConnectorDocumentContent? documentContent = await connector.FetchDocumentAsync(context, "DOC-1", CancellationToken.None);
        IReadOnlyList<ConnectorScope>? scopes = await connector.ListScopesAsync(context, CancellationToken.None);

        browseResult.Should().BeNull();
        documentContent.Should().BeNull();
        scopes.Should().BeNull();
    }
}
