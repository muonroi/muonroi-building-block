namespace Muonroi.Integration.Connectors.Tests;

public sealed class IntegrationAbstractionsModelsTests
{
    [Fact]
    public void ConnectorResilienceConfig_Defaults_MatchExpectedValues()
    {
        ConnectorResilienceConfig config = new();

        config.RetryCount.Should().Be(3);
        config.RetryDelay.Should().Be(TimeSpan.FromSeconds(1));
        config.Timeout.Should().Be(TimeSpan.FromSeconds(30));
        config.CircuitBreakerThreshold.Should().Be(0.5);
        config.CircuitBreakerSamplingDuration.Should().Be(TimeSpan.FromSeconds(30));
        config.CircuitBreakerMinimumThroughput.Should().Be(5);
        config.CircuitBreakerBreakDuration.Should().Be(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public void ConnectorResilienceConfig_InitProperties_PreserveConfiguredValues()
    {
        ConnectorResilienceConfig config = new()
        {
            RetryCount = 5,
            RetryDelay = TimeSpan.FromMilliseconds(250),
            Timeout = TimeSpan.FromSeconds(15),
            CircuitBreakerThreshold = 0.75,
            CircuitBreakerSamplingDuration = TimeSpan.FromMinutes(1),
            CircuitBreakerMinimumThroughput = 12,
            CircuitBreakerBreakDuration = TimeSpan.FromSeconds(45)
        };

        config.RetryCount.Should().Be(5);
        config.RetryDelay.Should().Be(TimeSpan.FromMilliseconds(250));
        config.Timeout.Should().Be(TimeSpan.FromSeconds(15));
        config.CircuitBreakerThreshold.Should().Be(0.75);
        config.CircuitBreakerSamplingDuration.Should().Be(TimeSpan.FromMinutes(1));
        config.CircuitBreakerMinimumThroughput.Should().Be(12);
        config.CircuitBreakerBreakDuration.Should().Be(TimeSpan.FromSeconds(45));
    }

    [Fact]
    public void ConnectorFieldDescriptor_RequiredAndOptionalProperties_WorkAsValueRecord()
    {
        ConnectorFieldDescriptor minimal = new()
        {
            Key = "baseUrl",
            Label = "Base URL",
            FieldType = "url"
        };

        minimal.Key.Should().Be("baseUrl");
        minimal.Label.Should().Be("Base URL");
        minimal.FieldType.Should().Be("url");
        minimal.Placeholder.Should().BeNull();
        minimal.Required.Should().BeFalse();
        minimal.HelpUrl.Should().BeNull();

        ConnectorFieldDescriptor full = minimal with
        {
            Placeholder = "https://example.atlassian.net",
            Required = true,
            HelpUrl = "https://id.atlassian.com/manage-profile/security/api-tokens"
        };

        full.Key.Should().Be("baseUrl");
        full.Label.Should().Be("Base URL");
        full.FieldType.Should().Be("url");
        full.Placeholder.Should().Be("https://example.atlassian.net");
        full.Required.Should().BeTrue();
        full.HelpUrl.Should().Be("https://id.atlassian.com/manage-profile/security/api-tokens");
        full.Should().NotBe(minimal);
    }

    [Fact]
    public void ConnectorMetadata_MinimalAndFullProperties_PreserveValues()
    {
        ConnectorMetadata minimal = new()
        {
            Type = "http",
            DisplayName = "HTTP Request",
            Category = "Core",
            IconSvg = "<svg />"
        };

        minimal.Type.Should().Be("http");
        minimal.DisplayName.Should().Be("HTTP Request");
        minimal.Category.Should().Be("Core");
        minimal.IconSvg.Should().Be("<svg />");
        minimal.Description.Should().BeNull();
        minimal.RequiresCredentials.Should().BeFalse();
        minimal.Format.Should().BeNull();
        minimal.FieldSchema.Should().BeNull();
        minimal.CredentialFields.Should().BeNull();
        minimal.AuthBuilder.Should().BeNull();

        ConnectorFieldDescriptor[] fieldSchema =
        [
            new ConnectorFieldDescriptor
            {
                Key = "siteUrl",
                Label = "Site URL",
                FieldType = "url",
                Placeholder = "https://acme.atlassian.net",
                Required = true
            }
        ];

        ConnectorFieldDescriptor[] credentialFields =
        [
            new ConnectorFieldDescriptor
            {
                Key = "apiToken",
                Label = "API Token",
                FieldType = "password",
                Required = true,
                HelpUrl = "https://docs.example.com/tokens"
            }
        ];

        ConnectorMetadata full = new()
        {
            Type = "jira-cloud",
            DisplayName = "Jira Cloud",
            Category = "Issue Tracking",
            IconSvg = "<svg id=\"jira\"/>",
            Description = "Connect to Jira Cloud",
            RequiresCredentials = true,
            Format = "adf",
            FieldSchema = fieldSchema,
            CredentialFields = credentialFields,
            AuthBuilder = "basic-email"
        };

        full.Type.Should().Be("jira-cloud");
        full.DisplayName.Should().Be("Jira Cloud");
        full.Category.Should().Be("Issue Tracking");
        full.IconSvg.Should().Be("<svg id=\"jira\"/>");
        full.Description.Should().Be("Connect to Jira Cloud");
        full.RequiresCredentials.Should().BeTrue();
        full.Format.Should().Be("adf");
        full.FieldSchema.Should().BeSameAs(fieldSchema);
        full.CredentialFields.Should().BeSameAs(credentialFields);
        full.AuthBuilder.Should().Be("basic-email");
    }

    [Fact]
    public void ConnectorConfigDto_DefaultsAndExplicitProperties_PreserveValues()
    {
        ConnectorConfigDto minimal = new()
        {
            ConnectorType = "jira-cloud",
            Name = "Primary Jira"
        };

        minimal.Id.Should().Be(string.Empty);
        minimal.TenantId.Should().BeNull();
        minimal.ConnectorType.Should().Be("jira-cloud");
        minimal.Name.Should().Be("Primary Jira");
        minimal.ConfigJson.Should().BeNull();
        minimal.CredentialId.Should().BeNull();
        minimal.Status.Should().Be("active");
        minimal.CreatedAt.Should().Be(default);
        minimal.UpdatedAt.Should().Be(default);
        minimal.OwnerId.Should().BeNull();

        DateTime created = new(2026, 1, 10, 8, 30, 0, DateTimeKind.Utc);
        DateTime updated = new(2026, 2, 15, 14, 45, 0, DateTimeKind.Utc);

        ConnectorConfigDto full = new()
        {
            Id = "cfg-123",
            TenantId = "tenant-a",
            ConnectorType = "confluence-server",
            Name = "Engineering Wiki",
            ConfigJson = "{\"baseUrl\":\"https://wiki.internal\"}",
            CredentialId = "cred-456",
            Status = "disabled",
            CreatedAt = created,
            UpdatedAt = updated,
            OwnerId = "user-789"
        };

        full.Id.Should().Be("cfg-123");
        full.TenantId.Should().Be("tenant-a");
        full.ConnectorType.Should().Be("confluence-server");
        full.Name.Should().Be("Engineering Wiki");
        full.ConfigJson.Should().Be("{\"baseUrl\":\"https://wiki.internal\"}");
        full.CredentialId.Should().Be("cred-456");
        full.Status.Should().Be("disabled");
        full.CreatedAt.Should().Be(created);
        full.UpdatedAt.Should().Be(updated);
        full.OwnerId.Should().Be("user-789");
    }

    [Fact]
    public void ConnectorResult_Ok_WithNullAndNonNullFacts_CoversBothBranches()
    {
        ConnectorResult okDefault = ConnectorResult.Ok();

        okDefault.Success.Should().BeTrue();
        okDefault.OutputFacts.Should().NotBeNull().And.BeEmpty();
        okDefault.ErrorMessage.Should().BeNull();
        okDefault.StatusCode.Should().BeNull();
        okDefault.Duration.Should().Be(TimeSpan.Zero);

        Dictionary<string, object?> facts = new() { ["status"] = "created", ["count"] = 2 };
        TimeSpan elapsed = TimeSpan.FromMilliseconds(142);

        ConnectorResult okWithFacts = ConnectorResult.Ok(facts, statusCode: 201, duration: elapsed);

        okWithFacts.Success.Should().BeTrue();
        okWithFacts.OutputFacts.Should().BeSameAs(facts);
        okWithFacts.ErrorMessage.Should().BeNull();
        okWithFacts.StatusCode.Should().Be(201);
        okWithFacts.Duration.Should().Be(elapsed);
    }

    [Fact]
    public void ConnectorResult_Fail_AndDefaultConstructor_PopulateProperties()
    {
        TimeSpan elapsed = TimeSpan.FromMilliseconds(55);
        ConnectorResult failed = ConnectorResult.Fail("Upstream timeout", statusCode: 504, duration: elapsed);

        failed.Success.Should().BeFalse();
        failed.OutputFacts.Should().NotBeNull().And.BeEmpty();
        failed.ErrorMessage.Should().Be("Upstream timeout");
        failed.StatusCode.Should().Be(504);
        failed.Duration.Should().Be(elapsed);

        ConnectorResult direct = new();
        direct.Success.Should().BeFalse();
        direct.OutputFacts.Should().NotBeNull().And.BeEmpty();
        direct.ErrorMessage.Should().BeNull();
        direct.StatusCode.Should().BeNull();
        direct.Duration.Should().Be(TimeSpan.Zero);
    }

    [Fact]
    public void ConnectorBrowseRecords_PreserveAllPropertiesAndDefaults()
    {
        DateTimeOffset modified = new(2026, 6, 15, 10, 0, 0, TimeSpan.Zero);
        ConnectorBrowseItem item = new(
            ExternalId: "PROJ-42",
            Title: "Implement sync",
            Type: "issue",
            LastModified: modified,
            Author: "Alice",
            Url: "https://jira.example.com/browse/PROJ-42",
            Breadcrumb: "Org › PROJ");

        item.ExternalId.Should().Be("PROJ-42");
        item.Title.Should().Be("Implement sync");
        item.Type.Should().Be("issue");
        item.LastModified.Should().Be(modified);
        item.Author.Should().Be("Alice");
        item.Url.Should().Be("https://jira.example.com/browse/PROJ-42");
        item.Breadcrumb.Should().Be("Org › PROJ");

        ConnectorBrowseQuery defaultPageQuery = new(
            SearchText: "sync",
            Scope: "PROJ",
            TypeFilter: "issue",
            Cursor: "cursor-1");

        defaultPageQuery.SearchText.Should().Be("sync");
        defaultPageQuery.Scope.Should().Be("PROJ");
        defaultPageQuery.TypeFilter.Should().Be("issue");
        defaultPageQuery.Cursor.Should().Be("cursor-1");
        defaultPageQuery.PageSize.Should().Be(20);

        ConnectorBrowseQuery customPageQuery = defaultPageQuery with { PageSize = 50, TypeFilter = "page" };
        customPageQuery.PageSize.Should().Be(50);
        customPageQuery.TypeFilter.Should().Be("page");

        ConnectorBrowseResult result = new(
            Items: [item],
            NextCursor: "cursor-2",
            IsPermissionDenied: false);

        result.Items.Should().ContainSingle().Which.Should().Be(item);
        result.NextCursor.Should().Be("cursor-2");
        result.IsPermissionDenied.Should().BeFalse();
    }

    [Fact]
    public void ConnectorContext_DocumentContent_AndScope_PreserveProperties()
    {
        using JsonDocument config = JsonDocument.Parse("{\"url\":\"https://api.example.com\"}");
        FactBag facts = new();
        Dictionary<string, string> creds = new() { ["token"] = "secret" };

        ConnectorContext context = new()
        {
            Config = config,
            InputFacts = facts,
            Credentials = creds,
            TenantId = "tenant-1",
            CorrelationId = "corr-1"
        };

        context.Config.Should().BeSameAs(config);
        context.InputFacts.Should().BeSameAs(facts);
        context.Credentials.Should().BeSameAs(creds);
        context.TenantId.Should().Be("tenant-1");
        context.CorrelationId.Should().Be("corr-1");

        ConnectorDocumentContent content = new("<p>Hello</p>", "xhtml");
        content.Body.Should().Be("<p>Hello</p>");
        content.Format.Should().Be("xhtml");

        ConnectorScope scope = new("TTOS", "Operations Scrum (TTOS)");
        scope.Id.Should().Be("TTOS");
        scope.Label.Should().Be("Operations Scrum (TTOS)");
    }
}
