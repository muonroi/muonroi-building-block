namespace Muonroi.Integration.Connectors.Tests;

public class PresetConnectorsComprehensiveTests
{
    private sealed class FactoryHttpMessageHandler(Func<HttpResponseMessage> responseFactory) : HttpMessageHandler
    {
        public Uri? LastRequestUri { get; private set; }
        public HttpMethod? LastMethod { get; private set; }
        public string? LastRequestBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            LastRequestUri = request.RequestUri;
            LastMethod = request.Method;
            if (request.Content is not null)
            {
                LastRequestBody = await request.Content.ReadAsStringAsync(cancellationToken);
            }

            return responseFactory();
        }
    }

    private sealed class PerCallHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private static (HttpConnector inner, FactoryHttpMessageHandler handler) MakeInner(
        HttpStatusCode statusCode,
        string content = "{}")
    {
        FactoryHttpMessageHandler handler = new(() => new HttpResponseMessage(statusCode)
        {
            Content = new StringContent(content, Encoding.UTF8, "application/json")
        });
        PerCallHttpClientFactory factory = new(handler);
        return (new HttpConnector(factory, NullLogger<HttpConnector>.Instance), handler);
    }

    private static ConnectorContext MakeContext(string? url = "https://8.8.8.8/api")
    {
        string json = url is null ? "{}" : $$"""{"url":"{{url}}","method":"GET"}""";
        return new ConnectorContext
        {
            Config = JsonDocument.Parse(json),
            InputFacts = new FactBag(),
            Credentials = new Dictionary<string, string> { ["authorization"] = "Bearer token" },
            TenantId = "t1",
            CorrelationId = "c1"
        };
    }

    // ---------------------------------------------------------------------------
    // Metadata + Delegation (ExecuteAsync, TestConnectionAsync, GetConfigSchema)
    // for all 8 preset connectors
    // ---------------------------------------------------------------------------

    [Fact]
    public async Task AllPresets_MetadataAndDelegationMethods_WorkCorrectly()
    {
        (HttpConnector inner, _) = MakeInner(HttpStatusCode.OK, """{"ok":true}""");

        IServiceTaskConnector[] presets =
        [
            new GenericRestPresetConnector(inner),
            new JiraCloudPresetConnector(inner, NullLogger<JiraCloudPresetConnector>.Instance),
            new JiraServerPresetConnector(inner, NullLogger<JiraServerPresetConnector>.Instance),
            new ConfluencePresetConnector(inner, NullLogger<ConfluencePresetConnector>.Instance),
            new ConfluenceServerPresetConnector(inner, NullLogger<ConfluenceServerPresetConnector>.Instance),
            new AzureDevOpsPresetConnector(inner, NullLogger<AzureDevOpsPresetConnector>.Instance),
            new GitHubPresetConnector(inner, NullLogger<GitHubPresetConnector>.Instance),
            new NotionPresetConnector(inner, NullLogger<NotionPresetConnector>.Instance)
        ];

        string[] expectedTypes =
        [
            "generic-rest",
            "jira-cloud",
            "jira-server",
            "confluence-cloud",
            "confluence-server",
            "azure-devops",
            "github",
            "notion"
        ];

        ConnectorContext ctx = MakeContext("https://8.8.8.8/test");

        for (int i = 0; i < presets.Length; i++)
        {
            IServiceTaskConnector preset = presets[i];
            ConnectorMetadata meta = preset.Metadata;
            meta.Type.Should().Be(expectedTypes[i]);
            meta.DisplayName.Should().NotBeNullOrWhiteSpace();
            meta.Category.Should().NotBeNullOrWhiteSpace();
            meta.IconSvg.Should().NotBeNullOrWhiteSpace();
            meta.Description.Should().NotBeNullOrWhiteSpace();
            meta.FieldSchema.Should().NotBeEmpty();

            if (i > 0)
            {
                meta.RequiresCredentials.Should().BeTrue();
                meta.CredentialFields.Should().NotBeEmpty();
                meta.AuthBuilder.Should().NotBeNullOrWhiteSpace();
            }
            else
            {
                meta.RequiresCredentials.Should().BeFalse();
                meta.Format.Should().Be("json-path");
            }

            JsonElement schema = preset.GetConfigSchema();
            schema.GetProperty("type").GetString().Should().Be("object");

            ConnectorResult execResult = await preset.ExecuteAsync(ctx, CancellationToken.None);
            execResult.Success.Should().BeTrue();

            bool testOk = await preset.TestConnectionAsync(ctx, CancellationToken.None);
            testOk.Should().BeTrue();
        }
    }

    // ---------------------------------------------------------------------------
    // JiraCloudPresetConnector edge cases
    // ---------------------------------------------------------------------------

    [Fact]
    public async Task JiraCloud_ListDocuments_CoversMissingUrl_Cursor_Pagination_MissingFields_NullDoc_AndCatch()
    {
        // 1. Missing URL -> null
        (HttpConnector inner0, _) = MakeInner(HttpStatusCode.OK);
        JiraCloudPresetConnector p0 = new(inner0);
        (await p0.ListDocumentsAsync(MakeContext(null), new ConnectorBrowseQuery(null, null, null, null), CancellationToken.None))
            .Should().BeNull();

        // 2. Root URL without /rest/api/3/issue suffix + cursor + pagination (total > startAt + count) + sparse issue items
        string json = """
            {
              "issues": [
                { "fields": {} },
                { "key": "NOFIELDS" },
                { "key": "SPARSE", "fields": { "updated": "not-a-date", "creator": {}, "project": {} } },
                { "key": "FULL", "fields": { "summary": "S", "updated": "2026-01-02T03:04:05+00:00", "creator": { "displayName": "A" }, "project": { "name": "P" } } }
              ],
              "total": 100
            }
            """;
        (HttpConnector inner1, FactoryHttpMessageHandler h1) = MakeInner(HttpStatusCode.OK, json);
        JiraCloudPresetConnector p1 = new(inner1);
        ConnectorBrowseResult? r1 = await p1.ListDocumentsAsync(
            MakeContext("https://8.8.8.8/"),
            new ConnectorBrowseQuery(SearchText: "q\"1", Scope: "PRJ", TypeFilter: null, Cursor: "10", PageSize: 20),
            CancellationToken.None);

        r1.Should().NotBeNull();
        r1!.Items.Should().HaveCount(3);
        r1.Items[0].Title.Should().Be("NOFIELDS");
        r1.Items[1].LastModified.Should().BeNull();
        r1.Items[1].Author.Should().BeNull();
        r1.Items[1].Breadcrumb.Should().BeNull();
        r1.NextCursor.Should().Be("13");
        h1.LastRequestUri!.ToString().Should().Contain("startAt=10");

        // 3. Invalid cursor + missing issues + missing total
        (HttpConnector inner2, _) = MakeInner(HttpStatusCode.OK, """{}""");
        JiraCloudPresetConnector p2 = new(inner2);
        ConnectorBrowseResult? r2 = await p2.ListDocumentsAsync(
            MakeContext("https://8.8.8.8/rest/api/3/issue"),
            new ConnectorBrowseQuery(null, null, null, Cursor: "abc"),
            CancellationToken.None);
        r2!.Items.Should().BeEmpty();
        r2.NextCursor.Should().BeNull();

        // 4. Non-permission failure (500 -> doc is null)
        (HttpConnector inner3, _) = MakeInner(HttpStatusCode.InternalServerError, "err");
        JiraCloudPresetConnector p3 = new(inner3);
        ConnectorBrowseResult? r3 = await p3.ListDocumentsAsync(
            MakeContext("https://8.8.8.8"),
            new ConnectorBrowseQuery(null, null, null, null),
            CancellationToken.None);
        r3!.IsPermissionDenied.Should().BeFalse();
        r3.Items.Should().BeEmpty();

        // 5. JSON mapping exception ("issues": 123) — with logger AND without logger
        (HttpConnector inner4, _) = MakeInner(HttpStatusCode.OK, """{"issues":123}""");
        JiraCloudPresetConnector p4WithLog = new(inner4, NullLogger<JiraCloudPresetConnector>.Instance);
        ConnectorBrowseResult? r4 = await p4WithLog.ListDocumentsAsync(
            MakeContext("https://8.8.8.8"),
            new ConnectorBrowseQuery(null, null, null, null),
            CancellationToken.None);
        r4!.Items.Should().BeEmpty();

        (HttpConnector inner5, _) = MakeInner(HttpStatusCode.OK, """{"issues":123}""");
        JiraCloudPresetConnector p5NoLog = new(inner5);
        ConnectorBrowseResult? r5 = await p5NoLog.ListDocumentsAsync(
            MakeContext("https://8.8.8.8"),
            new ConnectorBrowseQuery(null, null, null, null),
            CancellationToken.None);
        r5!.Items.Should().BeEmpty();
    }

    // ---------------------------------------------------------------------------
    // JiraServerPresetConnector edge cases (FetchDocument, ListDocuments, ListScopes)
    // ---------------------------------------------------------------------------

    [Fact]
    public async Task JiraServer_FetchDocument_CoversAllBranchesAndCatch()
    {
        // 1. Missing URL -> null
        (HttpConnector inner0, _) = MakeInner(HttpStatusCode.OK);
        JiraServerPresetConnector p0 = new(inner0);
        (await p0.FetchDocumentAsync(MakeContext(null), "KEY-1", CancellationToken.None)).Should().BeNull();

        // 2. Description only (root URL without suffix)
        (HttpConnector inner1, _) = MakeInner(HttpStatusCode.OK, """{"fields":{"summary":"","description":"Only desc"}}""");
        JiraServerPresetConnector p1 = new(inner1);
        ConnectorDocumentContent? r1 = await p1.FetchDocumentAsync(MakeContext("https://8.8.8.8"), "KEY-1", CancellationToken.None);
        r1!.Body.Should().Be("Only desc");

        // 3. Neither summary nor description (and missing fields)
        (HttpConnector inner2, _) = MakeInner(HttpStatusCode.OK, """{"key":"K"}""");
        JiraServerPresetConnector p2 = new(inner2);
        ConnectorDocumentContent? r2 = await p2.FetchDocumentAsync(MakeContext("https://8.8.8.8"), "KEY-1", CancellationToken.None);
        r2!.Body.Should().BeEmpty();

        // 4. Non-string summary/description
        (HttpConnector inner3, _) = MakeInner(HttpStatusCode.OK, """{"fields":{"summary":123,"description":true}}""");
        JiraServerPresetConnector p3 = new(inner3);
        ConnectorDocumentContent? r3 = await p3.FetchDocumentAsync(MakeContext("https://8.8.8.8"), "KEY-1", CancellationToken.None);
        r3!.Body.Should().BeEmpty();

        // 5. 500 -> doc is null
        (HttpConnector inner4, _) = MakeInner(HttpStatusCode.InternalServerError, "err");
        JiraServerPresetConnector p4 = new(inner4);
        ConnectorDocumentContent? r4 = await p4.FetchDocumentAsync(MakeContext("https://8.8.8.8"), "KEY-1", CancellationToken.None);
        r4!.Body.Should().BeEmpty();

        // 6. Catch block (root is array `[]`, so TryGetProperty throws InvalidOperationException) with & without logger
        (HttpConnector inner5, _) = MakeInner(HttpStatusCode.OK, "[]");
        JiraServerPresetConnector p5 = new(inner5, NullLogger<JiraServerPresetConnector>.Instance);
        ConnectorDocumentContent? r5 = await p5.FetchDocumentAsync(MakeContext("https://8.8.8.8"), "KEY-1", CancellationToken.None);
        r5!.Body.Should().BeEmpty();

        (HttpConnector inner6, _) = MakeInner(HttpStatusCode.OK, "[]");
        JiraServerPresetConnector p6 = new(inner6);
        ConnectorDocumentContent? r6 = await p6.FetchDocumentAsync(MakeContext("https://8.8.8.8"), "KEY-1", CancellationToken.None);
        r6!.Body.Should().BeEmpty();
    }

    [Fact]
    public async Task JiraServer_ListDocuments_CoversMissingUrl_Cursor_Pagination_SparseFields_NullDoc_AndCatch()
    {
        (HttpConnector inner0, _) = MakeInner(HttpStatusCode.OK);
        JiraServerPresetConnector p0 = new(inner0);
        (await p0.ListDocumentsAsync(MakeContext(null), new ConnectorBrowseQuery(null, null, null, null), CancellationToken.None))
            .Should().BeNull();

        string json = """
            {
              "issues": [
                { "fields": {} },
                { "key": "NOFIELDS" },
                { "key": "SPARSE", "fields": { "updated": "bad", "creator": {}, "project": {} } }
              ],
              "total": 50
            }
            """;
        (HttpConnector inner1, FactoryHttpMessageHandler h1) = MakeInner(HttpStatusCode.OK, json);
        JiraServerPresetConnector p1 = new(inner1);
        ConnectorBrowseResult? r1 = await p1.ListDocumentsAsync(
            MakeContext("https://8.8.8.8"),
            new ConnectorBrowseQuery(SearchText: "a\"b", Scope: "P\"1", TypeFilter: null, Cursor: "5"),
            CancellationToken.None);
        r1!.Items.Should().HaveCount(2);
        r1.NextCursor.Should().Be("7");
        h1.LastRequestUri!.ToString().Should().Contain("startAt=5");

        // Missing issues + non-int cursor
        (HttpConnector inner2, _) = MakeInner(HttpStatusCode.OK, "{}");
        JiraServerPresetConnector p2 = new(inner2);
        ConnectorBrowseResult? r2 = await p2.ListDocumentsAsync(
            MakeContext("https://8.8.8.8/rest/api/2/issue"),
            new ConnectorBrowseQuery(null, null, null, Cursor: "xyz"),
            CancellationToken.None);
        r2!.Items.Should().BeEmpty();
        r2.NextCursor.Should().BeNull();

        // 500 -> doc null
        (HttpConnector inner3, _) = MakeInner(HttpStatusCode.InternalServerError, "err");
        JiraServerPresetConnector p3 = new(inner3);
        ConnectorBrowseResult? r3 = await p3.ListDocumentsAsync(
            MakeContext("https://8.8.8.8"),
            new ConnectorBrowseQuery(null, null, null, null),
            CancellationToken.None);
        r3!.IsPermissionDenied.Should().BeFalse();

        // Catch with & without logger
        (HttpConnector inner4, _) = MakeInner(HttpStatusCode.OK, """{"issues":123}""");
        JiraServerPresetConnector p4 = new(inner4, NullLogger<JiraServerPresetConnector>.Instance);
        (await p4.ListDocumentsAsync(MakeContext("https://8.8.8.8"), new ConnectorBrowseQuery(null, null, null, null), CancellationToken.None))!
            .Items.Should().BeEmpty();

        (HttpConnector inner5, _) = MakeInner(HttpStatusCode.OK, """{"issues":123}""");
        JiraServerPresetConnector p5 = new(inner5);
        (await p5.ListDocumentsAsync(MakeContext("https://8.8.8.8"), new ConnectorBrowseQuery(null, null, null, null), CancellationToken.None))!
            .Items.Should().BeEmpty();
    }

    [Fact]
    public async Task JiraServer_ListScopes_CoversAllBranches()
    {
        // Missing URL -> null
        (HttpConnector inner0, _) = MakeInner(HttpStatusCode.OK);
        JiraServerPresetConnector p0 = new(inner0);
        (await p0.ListScopesAsync(MakeContext(null), CancellationToken.None)).Should().BeNull();

        // Valid array with missing/blank key, missing name, named projects -> sorted
        string json = """
            [
              { "name": "NoKey" },
              { "key": "  ", "name": "BlankKey" },
              { "key": "ZKEY", "name": "Zeta" },
              { "key": "AKEY" },
              { "key": "BKEY", "name": "Beta" }
            ]
            """;
        (HttpConnector inner1, _) = MakeInner(HttpStatusCode.OK, json);
        JiraServerPresetConnector p1 = new(inner1);
        IReadOnlyList<ConnectorScope>? scopes = await p1.ListScopesAsync(
            MakeContext("https://8.8.8.8/rest/api/2/issue"),
            CancellationToken.None);
        scopes.Should().HaveCount(3);
        scopes![0].Should().Be(new ConnectorScope("AKEY", "AKEY"));
        scopes[1].Should().Be(new ConnectorScope("BKEY", "Beta (BKEY)"));
        scopes[2].Should().Be(new ConnectorScope("ZKEY", "Zeta (ZKEY)"));

        // 403 -> empty
        (HttpConnector inner2, _) = MakeInner(HttpStatusCode.Forbidden, "{}");
        JiraServerPresetConnector p2 = new(inner2);
        (await p2.ListScopesAsync(MakeContext("https://8.8.8.8"), CancellationToken.None)).Should().BeEmpty();

        // 500 (doc null) -> empty
        (HttpConnector inner3, _) = MakeInner(HttpStatusCode.InternalServerError, "err");
        JiraServerPresetConnector p3 = new(inner3);
        (await p3.ListScopesAsync(MakeContext("https://8.8.8.8"), CancellationToken.None)).Should().BeEmpty();

        // Catch (root is object, not array) with & without logger
        (HttpConnector inner4, _) = MakeInner(HttpStatusCode.OK, "{}");
        JiraServerPresetConnector p4 = new(inner4, NullLogger<JiraServerPresetConnector>.Instance);
        (await p4.ListScopesAsync(MakeContext("https://8.8.8.8"), CancellationToken.None)).Should().BeEmpty();

        (HttpConnector inner5, _) = MakeInner(HttpStatusCode.OK, "{}");
        JiraServerPresetConnector p5 = new(inner5);
        (await p5.ListScopesAsync(MakeContext("https://8.8.8.8"), CancellationToken.None)).Should().BeEmpty();
    }

    // ---------------------------------------------------------------------------
    // ConfluencePresetConnector (Cloud) edge cases
    // ---------------------------------------------------------------------------

    [Fact]
    public async Task ConfluenceCloud_ListDocuments_CoversAllBranches()
    {
        // 1. Missing URL -> null
        (HttpConnector inner0, _) = MakeInner(HttpStatusCode.OK);
        ConfluencePresetConnector p0 = new(inner0);
        (await p0.ListDocumentsAsync(MakeContext(null), new ConnectorBrowseQuery(null, null, null, null), CancellationToken.None))
            .Should().BeNull();

        // 2. Root URL without /wiki/ + SearchText + valid Cursor + _links.next + sparse results
        string json = """
            {
              "results": [
                { "title": "NoId" },
                { "id": "p1", "space": {} },
                { "id": "p2", "title": "Page 2", "space": { "key": "ENG" } }
              ],
              "_links": { "next": "/wiki/rest/api/content?start=20" }
            }
            """;
        (HttpConnector inner1, FactoryHttpMessageHandler h1) = MakeInner(HttpStatusCode.OK, json);
        ConfluencePresetConnector p1 = new(inner1);
        ConnectorBrowseResult? r1 = await p1.ListDocumentsAsync(
            MakeContext("https://8.8.8.8"),
            new ConnectorBrowseQuery(SearchText: "Spec", Scope: "ENG", TypeFilter: null, Cursor: "10"),
            CancellationToken.None);
        r1!.Items.Should().HaveCount(2);
        r1.Items[0].Title.Should().Be("p1");
        r1.Items[0].Breadcrumb.Should().BeNull();
        r1.NextCursor.Should().Be("/wiki/rest/api/content?start=20");
        h1.LastRequestUri!.ToString().Should().Contain("title=Spec").And.Contain("start=10");

        // 3. Invalid cursor + whitespace _links.next + missing results
        (HttpConnector inner2, _) = MakeInner(HttpStatusCode.OK, """{"_links":{"next":"  "}}""");
        ConfluencePresetConnector p2 = new(inner2);
        ConnectorBrowseResult? r2 = await p2.ListDocumentsAsync(
            MakeContext("https://8.8.8.8/wiki/rest/api/content"),
            new ConnectorBrowseQuery(null, null, null, Cursor: "bad"),
            CancellationToken.None);
        r2!.Items.Should().BeEmpty();
        r2.NextCursor.Should().BeNull();

        // 4. Non-string _links.next
        (HttpConnector inner3, _) = MakeInner(HttpStatusCode.OK, """{"results":[],"_links":{"next":123}}""");
        ConfluencePresetConnector p3 = new(inner3);
        (await p3.ListDocumentsAsync(MakeContext("https://8.8.8.8"), new ConnectorBrowseQuery(null, null, null, null), CancellationToken.None))!
            .NextCursor.Should().BeNull();

        // 5. 500 -> doc null
        (HttpConnector inner4, _) = MakeInner(HttpStatusCode.InternalServerError, "err");
        ConfluencePresetConnector p4 = new(inner4);
        (await p4.ListDocumentsAsync(MakeContext("https://8.8.8.8"), new ConnectorBrowseQuery(null, null, null, null), CancellationToken.None))!
            .IsPermissionDenied.Should().BeFalse();

        // 6. Catch block with & without logger
        (HttpConnector inner5, _) = MakeInner(HttpStatusCode.OK, """{"results":42}""");
        ConfluencePresetConnector p5 = new(inner5, NullLogger<ConfluencePresetConnector>.Instance);
        (await p5.ListDocumentsAsync(MakeContext("https://8.8.8.8"), new ConnectorBrowseQuery(null, null, null, null), CancellationToken.None))!
            .Items.Should().BeEmpty();

        (HttpConnector inner6, _) = MakeInner(HttpStatusCode.OK, """{"results":42}""");
        ConfluencePresetConnector p6 = new(inner6);
        (await p6.ListDocumentsAsync(MakeContext("https://8.8.8.8"), new ConnectorBrowseQuery(null, null, null, null), CancellationToken.None))!
            .Items.Should().BeEmpty();
    }

    // ---------------------------------------------------------------------------
    // ConfluenceServerPresetConnector edge cases
    // ---------------------------------------------------------------------------

    [Fact]
    public async Task ConfluenceServer_FetchListAndScopes_CoverAllRemainingBranches()
    {
        // FetchDocument: missing body, non-string export_view & storage, 500 doc null, catch with/without logger, root url without suffix
        (HttpConnector f1Inner, _) = MakeInner(HttpStatusCode.OK, """{"id":"1"}""");
        ConfluenceServerPresetConnector f1 = new(f1Inner);
        (await f1.FetchDocumentAsync(MakeContext("https://8.8.8.8"), "1", CancellationToken.None))!.Body.Should().BeEmpty();

        (HttpConnector f2Inner, _) = MakeInner(HttpStatusCode.OK, """{"body":{"export_view":{"value":123},"storage":{"value":456}}}""");
        ConfluenceServerPresetConnector f2 = new(f2Inner);
        (await f2.FetchDocumentAsync(MakeContext("https://8.8.8.8"), "1", CancellationToken.None))!.Body.Should().BeEmpty();

        (HttpConnector f3Inner, _) = MakeInner(HttpStatusCode.OK, """{"body":{"export_view":{},"storage":{}}}""");
        ConfluenceServerPresetConnector f3 = new(f3Inner);
        (await f3.FetchDocumentAsync(MakeContext("https://8.8.8.8"), "1", CancellationToken.None))!.Body.Should().BeEmpty();

        (HttpConnector f4Inner, _) = MakeInner(HttpStatusCode.InternalServerError, "err");
        ConfluenceServerPresetConnector f4 = new(f4Inner);
        (await f4.FetchDocumentAsync(MakeContext("https://8.8.8.8"), "1", CancellationToken.None))!.Body.Should().BeEmpty();

        (HttpConnector f5Inner, _) = MakeInner(HttpStatusCode.OK, "[]");
        ConfluenceServerPresetConnector f5 = new(f5Inner, NullLogger<ConfluenceServerPresetConnector>.Instance);
        (await f5.FetchDocumentAsync(MakeContext("https://8.8.8.8"), "1", CancellationToken.None))!.Body.Should().BeEmpty();

        (HttpConnector f6Inner, _) = MakeInner(HttpStatusCode.OK, "[]");
        ConfluenceServerPresetConnector f6 = new(f6Inner);
        (await f6.FetchDocumentAsync(MakeContext("https://8.8.8.8"), "1", CancellationToken.None))!.Body.Should().BeEmpty();

        // ListDocuments: missing url, SearchText + cursor + _links.next + sparse items + 500 + catch
        (HttpConnector l0Inner, _) = MakeInner(HttpStatusCode.OK);
        (await new ConfluenceServerPresetConnector(l0Inner).ListDocumentsAsync(
            MakeContext(null), new ConnectorBrowseQuery(null, null, null, null), CancellationToken.None)).Should().BeNull();

        string listJson = """
            {
              "results": [
                { "title": "NoId" },
                { "id": "p1", "space": {} }
              ],
              "_links": { "next": "/rest/api/content?start=25" }
            }
            """;
        (HttpConnector l1Inner, FactoryHttpMessageHandler lh1) = MakeInner(HttpStatusCode.OK, listJson);
        ConnectorBrowseResult? lr1 = await new ConfluenceServerPresetConnector(l1Inner).ListDocumentsAsync(
            MakeContext("https://8.8.8.8"),
            new ConnectorBrowseQuery(SearchText: "Design", Scope: "DOC", TypeFilter: null, Cursor: "5"),
            CancellationToken.None);
        lr1!.Items.Should().HaveCount(1);
        lr1.Items[0].Title.Should().Be("p1");
        lr1.NextCursor.Should().Be("/rest/api/content?start=25");
        lh1.LastRequestUri!.ToString().Should().Contain("title=Design").And.Contain("start=5");

        // Invalid cursor, missing results, non-string next, whitespace next
        (HttpConnector l2Inner, _) = MakeInner(HttpStatusCode.OK, """{"_links":{"next":"   "}}""");
        ConnectorBrowseResult? lr2 = await new ConfluenceServerPresetConnector(l2Inner).ListDocumentsAsync(
            MakeContext("https://8.8.8.8/rest/api/content"),
            new ConnectorBrowseQuery(null, null, null, Cursor: "not-int"),
            CancellationToken.None);
        lr2!.Items.Should().BeEmpty();
        lr2.NextCursor.Should().BeNull();

        (HttpConnector l3Inner, _) = MakeInner(HttpStatusCode.OK, """{"results":[],"_links":{"next":99}}""");
        (await new ConfluenceServerPresetConnector(l3Inner).ListDocumentsAsync(
            MakeContext("https://8.8.8.8"), new ConnectorBrowseQuery(null, null, null, null), CancellationToken.None))!
            .NextCursor.Should().BeNull();

        (HttpConnector l4Inner, _) = MakeInner(HttpStatusCode.InternalServerError, "err");
        (await new ConfluenceServerPresetConnector(l4Inner).ListDocumentsAsync(
            MakeContext("https://8.8.8.8"), new ConnectorBrowseQuery(null, null, null, null), CancellationToken.None))!
            .IsPermissionDenied.Should().BeFalse();

        (HttpConnector l5Inner, _) = MakeInner(HttpStatusCode.OK, """{"results":123}""");
        (await new ConfluenceServerPresetConnector(l5Inner, NullLogger<ConfluenceServerPresetConnector>.Instance).ListDocumentsAsync(
            MakeContext("https://8.8.8.8"), new ConnectorBrowseQuery(null, null, null, null), CancellationToken.None))!
            .Items.Should().BeEmpty();

        (HttpConnector l6Inner, _) = MakeInner(HttpStatusCode.OK, """{"results":123}""");
        (await new ConfluenceServerPresetConnector(l6Inner).ListDocumentsAsync(
            MakeContext("https://8.8.8.8"), new ConnectorBrowseQuery(null, null, null, null), CancellationToken.None))!
            .Items.Should().BeEmpty();

        // ListScopes: missing key/blank key, missing name, missing results, 500, catch with & without logger
        string spacesJson = """
            {
              "results": [
                { "name": "NoKey" },
                { "key": "", "name": "EmptyKey" },
                { "key": "ONLYKEY" }
              ]
            }
            """;
        (HttpConnector s1Inner, _) = MakeInner(HttpStatusCode.OK, spacesJson);
        IReadOnlyList<ConnectorScope>? sr1 = await new ConfluenceServerPresetConnector(s1Inner)
            .ListScopesAsync(MakeContext("https://8.8.8.8"), CancellationToken.None);
        sr1.Should().ContainSingle().Which.Should().Be(new ConnectorScope("ONLYKEY", "ONLYKEY"));

        (HttpConnector s2Inner, _) = MakeInner(HttpStatusCode.OK, "{}");
        (await new ConfluenceServerPresetConnector(s2Inner).ListScopesAsync(MakeContext("https://8.8.8.8"), CancellationToken.None))
            .Should().BeEmpty();

        (HttpConnector s3Inner, _) = MakeInner(HttpStatusCode.InternalServerError, "err");
        (await new ConfluenceServerPresetConnector(s3Inner).ListScopesAsync(MakeContext("https://8.8.8.8"), CancellationToken.None))
            .Should().BeEmpty();

        (HttpConnector s4Inner, _) = MakeInner(HttpStatusCode.OK, """{"results":123}""");
        (await new ConfluenceServerPresetConnector(s4Inner, NullLogger<ConfluenceServerPresetConnector>.Instance)
            .ListScopesAsync(MakeContext("https://8.8.8.8"), CancellationToken.None)).Should().BeEmpty();

        (HttpConnector s5Inner, _) = MakeInner(HttpStatusCode.OK, """{"results":123}""");
        (await new ConfluenceServerPresetConnector(s5Inner)
            .ListScopesAsync(MakeContext("https://8.8.8.8"), CancellationToken.None)).Should().BeEmpty();
    }

    // ---------------------------------------------------------------------------
    // AzureDevOpsPresetConnector edge cases
    // ---------------------------------------------------------------------------

    [Fact]
    public async Task AzureDevOps_ListDocuments_CoversAllBranches()
    {
        // 1. Missing URL -> null
        (HttpConnector inner0, _) = MakeInner(HttpStatusCode.OK);
        (await new AzureDevOpsPresetConnector(inner0).ListDocumentsAsync(
            MakeContext(null), new ConnectorBrowseQuery(null, null, null, null), CancellationToken.None)).Should().BeNull();

        // 2. No scope + single-segment URL (no WHERE clause) + SearchText with apostrophe
        (HttpConnector inner1, FactoryHttpMessageHandler h1) = MakeInner(HttpStatusCode.OK, """{"workItems":[{"url":"u"},{"id":1.5},{"id":7}]}""");
        ConnectorBrowseResult? r1 = await new AzureDevOpsPresetConnector(inner1).ListDocumentsAsync(
            MakeContext("https://8.8.8.8/onlyorg"),
            new ConnectorBrowseQuery(SearchText: "O'Brien", Scope: null, TypeFilter: null, Cursor: null),
            CancellationToken.None);
        r1!.Items.Should().ContainSingle();
        r1.Items[0].ExternalId.Should().Be("7");
        r1.Items[0].Url.Should().BeNull();
        JsonDocument.Parse(h1.LastRequestBody!).RootElement.GetProperty("query").GetString()
            .Should().Contain("CONTAINS 'O''Brien'");

        // 3. No scope, single-segment URL, no SearchText -> no WHERE clause at all
        (HttpConnector inner2, FactoryHttpMessageHandler h2) = MakeInner(HttpStatusCode.OK, "{}");
        ConnectorBrowseResult? r2 = await new AzureDevOpsPresetConnector(inner2).ListDocumentsAsync(
            MakeContext("https://8.8.8.8/onlyorg"),
            new ConnectorBrowseQuery(SearchText: null, Scope: null, TypeFilter: null, Cursor: null),
            CancellationToken.None);
        r2!.Items.Should().BeEmpty();
        h2.LastRequestBody.Should().NotContain("WHERE");

        // 4. 500 -> doc null
        (HttpConnector inner3, _) = MakeInner(HttpStatusCode.InternalServerError, "err");
        (await new AzureDevOpsPresetConnector(inner3).ListDocumentsAsync(
            MakeContext("https://8.8.8.8/org/proj/_apis/wit/workitems"),
            new ConnectorBrowseQuery(null, null, null, null),
            CancellationToken.None))!.IsPermissionDenied.Should().BeFalse();

        // 5. Catch block with & without logger
        (HttpConnector inner4, _) = MakeInner(HttpStatusCode.OK, """{"workItems":123}""");
        (await new AzureDevOpsPresetConnector(inner4, NullLogger<AzureDevOpsPresetConnector>.Instance).ListDocumentsAsync(
            MakeContext("https://8.8.8.8/org/proj/_apis/wit/workitems"),
            new ConnectorBrowseQuery(null, null, null, null),
            CancellationToken.None))!.Items.Should().BeEmpty();

        (HttpConnector inner5, _) = MakeInner(HttpStatusCode.OK, """{"workItems":123}""");
        (await new AzureDevOpsPresetConnector(inner5).ListDocumentsAsync(
            MakeContext("https://8.8.8.8/org/proj/_apis/wit/workitems"),
            new ConnectorBrowseQuery(null, null, null, null),
            CancellationToken.None))!.Items.Should().BeEmpty();
    }

    // ---------------------------------------------------------------------------
    // GitHubPresetConnector edge cases
    // ---------------------------------------------------------------------------

    [Fact]
    public async Task GitHub_ListDocuments_CoversAllBranches()
    {
        // 1. Missing URL -> null
        (HttpConnector inner0, _) = MakeInner(HttpStatusCode.OK);
        (await new GitHubPresetConnector(inner0).ListDocumentsAsync(
            MakeContext(null), new ConnectorBrowseQuery(null, null, null, null), CancellationToken.None)).Should().BeNull();

        // 2. Scope missing AND URL does not start with /repos/{owner}/{repo} -> returns null
        (HttpConnector inner1, _) = MakeInner(HttpStatusCode.OK);
        (await new GitHubPresetConnector(inner1).ListDocumentsAsync(
            MakeContext("https://8.8.8.8/users/alice"),
            new ConnectorBrowseQuery(null, null, null, null),
            CancellationToken.None)).Should().BeNull();

        (HttpConnector inner1b, _) = MakeInner(HttpStatusCode.OK);
        (await new GitHubPresetConnector(inner1b).ListDocumentsAsync(
            MakeContext("https://8.8.8.8/repos/onlyowner"),
            new ConnectorBrowseQuery(null, null, null, null),
            CancellationToken.None)).Should().BeNull();

        // 3. Scope parsed from URL + null SearchText + valid page cursor + sparse item (missing name/html_url/repository, missing path skipped)
        string json = """
            {
              "items": [
                { "name": "no-path.md" },
                { "path": "docs/a.md", "repository": {} }
              ]
            }
            """;
        (HttpConnector inner2, FactoryHttpMessageHandler h2) = MakeInner(HttpStatusCode.OK, json);
        ConnectorBrowseResult? r2 = await new GitHubPresetConnector(inner2).ListDocumentsAsync(
            MakeContext("https://8.8.8.8/repos/myorg/myrepo/contents/README.md"),
            new ConnectorBrowseQuery(SearchText: null, Scope: null, TypeFilter: null, Cursor: "3"),
            CancellationToken.None);
        r2!.Items.Should().ContainSingle();
        r2.Items[0].Title.Should().Be("docs/a.md");
        r2.Items[0].Url.Should().BeNull();
        r2.Items[0].Breadcrumb.Should().Be("myorg/myrepo");
        h2.LastRequestUri!.ToString().Should().Contain("page=3");

        // 4. Invalid cursor + missing items
        (HttpConnector inner3, _) = MakeInner(HttpStatusCode.OK, "{}");
        ConnectorBrowseResult? r3 = await new GitHubPresetConnector(inner3).ListDocumentsAsync(
            MakeContext("https://8.8.8.8/repos/myorg/myrepo/contents/README.md"),
            new ConnectorBrowseQuery(null, "myorg/myrepo", null, Cursor: "bad"),
            CancellationToken.None);
        r3!.Items.Should().BeEmpty();

        // 5. 500 -> doc null
        (HttpConnector inner4, _) = MakeInner(HttpStatusCode.InternalServerError, "err");
        (await new GitHubPresetConnector(inner4).ListDocumentsAsync(
            MakeContext("https://8.8.8.8/repos/myorg/myrepo/contents/README.md"),
            new ConnectorBrowseQuery(null, null, null, null),
            CancellationToken.None))!.IsPermissionDenied.Should().BeFalse();

        // 6. Catch block with & without logger
        (HttpConnector inner5, _) = MakeInner(HttpStatusCode.OK, """{"items":123}""");
        (await new GitHubPresetConnector(inner5, NullLogger<GitHubPresetConnector>.Instance).ListDocumentsAsync(
            MakeContext("https://8.8.8.8/repos/myorg/myrepo/contents/README.md"),
            new ConnectorBrowseQuery(null, null, null, null),
            CancellationToken.None))!.Items.Should().BeEmpty();

        (HttpConnector inner6, _) = MakeInner(HttpStatusCode.OK, """{"items":123}""");
        (await new GitHubPresetConnector(inner6).ListDocumentsAsync(
            MakeContext("https://8.8.8.8/repos/myorg/myrepo/contents/README.md"),
            new ConnectorBrowseQuery(null, null, null, null),
            CancellationToken.None))!.Items.Should().BeEmpty();
    }

    // ---------------------------------------------------------------------------
    // NotionPresetConnector edge cases
    // ---------------------------------------------------------------------------

    [Fact]
    public async Task Notion_ListDocuments_CoversAllBranchesAndTitleExtraction()
    {
        // 1. Missing URL -> null
        (HttpConnector inner0, _) = MakeInner(HttpStatusCode.OK);
        (await new NotionPresetConnector(inner0).ListDocumentsAsync(
            MakeContext(null), new ConnectorBrowseQuery(null, null, null, null), CancellationToken.None)).Should().BeNull();

        // 2. Cursor + Name property + missing properties + non-array title + empty plain_text + missing id + url + next_cursor string
        string json = """
            {
              "results": [
                { "object": "page" },
                {
                  "id": "p-name",
                  "url": "https://notion.so/p-name",
                  "properties": {
                    "title": { "title": "not-an-array" },
                    "Name": { "title": [ { "other": 1 }, { "plain_text": "From Name" } ] }
                  }
                },
                {
                  "id": "p-empty-title",
                  "properties": {
                    "title": { "title": [ { "plain_text": "   " } ] }
                  }
                },
                {
                  "id": "p-no-props"
                }
              ],
              "next_cursor": "cursor-2"
            }
            """;
        (HttpConnector inner1, FactoryHttpMessageHandler h1) = MakeInner(HttpStatusCode.OK, json);
        ConnectorBrowseResult? r1 = await new NotionPresetConnector(inner1).ListDocumentsAsync(
            MakeContext("https://8.8.8.8/v1/pages/abc"),
            new ConnectorBrowseQuery(SearchText: "q\"test", Scope: null, TypeFilter: null, Cursor: "cursor-1"),
            CancellationToken.None);

        r1!.Items.Should().HaveCount(3);
        r1.Items[0].Title.Should().Be("From Name");
        r1.Items[0].Url.Should().Be("https://notion.so/p-name");
        r1.Items[1].Title.Should().Be("p-empty-title");
        r1.Items[2].Title.Should().Be("p-no-props");
        r1.NextCursor.Should().Be("cursor-2");
        h1.LastRequestBody.Should().Contain("start_cursor").And.Contain("cursor-1");

        // 3. Missing results & missing next_cursor
        (HttpConnector inner2, _) = MakeInner(HttpStatusCode.OK, "{}");
        ConnectorBrowseResult? r2 = await new NotionPresetConnector(inner2).ListDocumentsAsync(
            MakeContext("https://8.8.8.8/v1/pages/abc"),
            new ConnectorBrowseQuery(null, null, null, null),
            CancellationToken.None);
        r2!.Items.Should().BeEmpty();
        r2.NextCursor.Should().BeNull();

        // 4. 500 -> doc null
        (HttpConnector inner3, _) = MakeInner(HttpStatusCode.InternalServerError, "err");
        (await new NotionPresetConnector(inner3).ListDocumentsAsync(
            MakeContext("https://8.8.8.8/v1/pages/abc"),
            new ConnectorBrowseQuery(null, null, null, null),
            CancellationToken.None))!.IsPermissionDenied.Should().BeFalse();

        // 5. Catch block with & without logger
        (HttpConnector inner4, _) = MakeInner(HttpStatusCode.OK, """{"results":123}""");
        (await new NotionPresetConnector(inner4, NullLogger<NotionPresetConnector>.Instance).ListDocumentsAsync(
            MakeContext("https://8.8.8.8/v1/pages/abc"),
            new ConnectorBrowseQuery(null, null, null, null),
            CancellationToken.None))!.Items.Should().BeEmpty();

        (HttpConnector inner5, _) = MakeInner(HttpStatusCode.OK, """{"results":123}""");
        (await new NotionPresetConnector(inner5).ListDocumentsAsync(
            MakeContext("https://8.8.8.8/v1/pages/abc"),
            new ConnectorBrowseQuery(null, null, null, null),
            CancellationToken.None))!.Items.Should().BeEmpty();
    }
}
