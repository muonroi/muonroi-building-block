using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Muonroi.Integration.Connectors.Database;
using Muonroi.Integration.Connectors.Email;
using Muonroi.Integration.Connectors.Redis;
using Muonroi.Integration.Connectors.Registration;
using Muonroi.Integration.Connectors.Slack;

namespace Muonroi.Integration.Connectors.Tests;

public class ConnectorRegistryAndRegistrationTests
{
    [Fact]
    public void DefaultConnectorRegistry_ResolveAndListAvailable_WorksCaseInsensitively()
    {
        HttpConnector http = new(new FakeHttpClientFactory(new HttpClient(new FakeHttpMessageHandler(new HttpResponseMessage(HttpStatusCode.OK)))), NullLogger<HttpConnector>.Instance);
        SmtpConnector smtp = new();
        DefaultConnectorRegistry registry = new([http, smtp]);

        registry.Resolve("http").Should().BeSameAs(http);
        registry.Resolve("HTTP").Should().BeSameAs(http);
        registry.Resolve("Email").Should().BeSameAs(smtp);
        registry.Resolve("unknown-type").Should().BeNull();

        IReadOnlyList<ConnectorMetadata> available = registry.ListAvailable();
        available.Should().HaveCount(2);
        available.Select(m => m.Type).Should().BeEquivalentTo(["http", "email"]);
    }

    [Fact]
    public void AddMBuiltInConnectors_RegistersAllBuiltInAndPresetConnectorsAndRegistry()
    {
        ServiceCollection services = new();
        services.AddLogging();
        IServiceCollection returned = services.AddMBuiltInConnectors();

        returned.Should().BeSameAs(services);

        using ServiceProvider provider = services.BuildServiceProvider();

        IConnectorRegistry registry = provider.GetRequiredService<IConnectorRegistry>();
        registry.Should().BeOfType<DefaultConnectorRegistry>();

        HttpConnector concreteHttp = provider.GetRequiredService<HttpConnector>();
        concreteHttp.Should().NotBeNull();

        IHttpClientFactory clientFactory = provider.GetRequiredService<IHttpClientFactory>();
        using HttpClient client = clientFactory.CreateClient("MuonroiConnector");
        client.Should().NotBeNull();

        IReadOnlyList<ConnectorMetadata> metadata = registry.ListAvailable();
        metadata.Select(m => m.Type).Should().BeEquivalentTo([
            "http",
            "email",
            "slack",
            "sql",
            "redis",
            "jira-cloud",
            "confluence-cloud",
            "generic-rest",
            "jira-server",
            "confluence-server",
            "azure-devops",
            "notion",
            "github"
        ]);

        registry.Resolve("http").Should().BeOfType<HttpConnector>();
        registry.Resolve("email").Should().BeOfType<SmtpConnector>();
        registry.Resolve("slack").Should().BeOfType<SlackWebhookConnector>();
        registry.Resolve("sql").Should().BeOfType<SqlQueryConnector>();
        registry.Resolve("redis").Should().BeOfType<RedisConnector>();
        registry.Resolve("jira-cloud").Should().BeOfType<JiraCloudPresetConnector>();
        registry.Resolve("confluence-cloud").Should().BeOfType<ConfluencePresetConnector>();
        registry.Resolve("generic-rest").Should().BeOfType<GenericRestPresetConnector>();
        registry.Resolve("jira-server").Should().BeOfType<JiraServerPresetConnector>();
        registry.Resolve("confluence-server").Should().BeOfType<ConfluenceServerPresetConnector>();
        registry.Resolve("azure-devops").Should().BeOfType<AzureDevOpsPresetConnector>();
        registry.Resolve("notion").Should().BeOfType<NotionPresetConnector>();
        registry.Resolve("github").Should().BeOfType<GitHubPresetConnector>();
    }
}
