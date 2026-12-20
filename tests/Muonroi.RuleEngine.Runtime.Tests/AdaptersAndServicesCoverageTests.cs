using Muonroi.Templating.Abstractions;

namespace Muonroi.RuleEngine.Runtime.Tests;

public class AdaptersAndServicesCoverageTests
{
    public sealed class ProjectionPoco
    {
        public string Name { get; set; } = "abc";
        public string Broken => throw new InvalidOperationException("cannot read");
    }

    private sealed class ReadOnlyOnlyStringMap : IReadOnlyDictionary<string, object?>
    {
        private readonly Dictionary<string, object?> _inner;
        public ReadOnlyOnlyStringMap(Dictionary<string, object?> inner) => _inner = inner;
        public object? this[string key] => _inner[key];
        public IEnumerable<string> Keys => _inner.Keys;
        public IEnumerable<object?> Values => _inner.Values;
        public int Count => _inner.Count;
        public bool ContainsKey(string key) => _inner.ContainsKey(key);
        public IEnumerator<KeyValuePair<string, object?>> GetEnumerator() => _inner.GetEnumerator();
        public bool TryGetValue(string key, out object? value) => _inner.TryGetValue(key, out value);
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => _inner.GetEnumerator();
    }

    public sealed class RichSchemaLeaf
    {
        public string LeafName { get; set; } = string.Empty;
        public RichSchemaLeaf? Deeper { get; set; }
    }

    public sealed class RichSchemaContext
    {
        public bool Flag { get; set; }
        public int? NullableInt { get; set; }
        public decimal Price { get; set; }
        public char Grade { get; set; }
        public Guid Id { get; set; }
        public DateTime CreatedAt { get; set; }
        public DateOnly BirthDate { get; set; }
        public TimeOnly StartTime { get; set; }
        public string[] PrimitiveTags { get; set; } = [];
        public List<RichSchemaLeaf> Items { get; set; } = [];
        public RichSchemaLeaf? Nested { get; set; }
        public string WriteOnly { set => _ = value; }
    }

    [MRuleCatalogEntry(
        DisplayName = "Rich Schema Rule",
        Category = "Billing",
        Icon = "coin",
        Tags = ["finance", "v1"],
        Description = "Validates rich schema",
        IsPaletteVisible = true)]
    public sealed class RichSchemaRule : IRule<RichSchemaContext>
    {
        public string Code => "RICH_SCHEMA_RULE";
        public int Order => 5;
        public string[] DependsOn => ["BASE_RULE"];
        public Task ExecuteAsync(RichSchemaContext context, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    // --- ReflectionContextProjector ---

    [Fact]
    public void ReflectionContextProjector_CoversNull_Dictionaries_ReadOnlyDict_And_PocoWithThrowingProp()
    {
        ReflectionContextProjector<ProjectionPoco?> pocoProjector = new();
        pocoProjector.Project(null).Should().BeEmpty();
        IReadOnlyDictionary<string, object?> projected = pocoProjector.Project(new ProjectionPoco());
        projected["Name"].Should().Be("abc");
        projected.Should().NotContainKey("Broken");

        ReflectionContextProjector<Dictionary<string, object?>> nullableDictProj = new();
        nullableDictProj.Project(new Dictionary<string, object?> { ["k"] = 1 })["k"].Should().Be(1);

        ReflectionContextProjector<Dictionary<string, object>> nonNullDictProj = new();
        nonNullDictProj.Project(new Dictionary<string, object> { ["k"] = 2 })["k"].Should().Be(2);

        ReflectionContextProjector<IReadOnlyDictionary<string, object?>> roProj = new();
        roProj.Project(new ReadOnlyOnlyStringMap(new Dictionary<string, object?> { ["rk"] = "v" }))["rk"].Should().Be("v");
    }

    // --- FeelRuleAdapter, JavaScriptRuleAdapter, LiquidRuleAdapter, SubFlowRuleAdapter ---

    [Fact]
    public async Task FeelRuleAdapter_CoversMetadata_EmptyExpr_Exception_And_JsonElementUnwrap()
    {
        IMLog<FeelRuleAdapter<Dictionary<string, object?>>> log = Substitute.For<IMLog<FeelRuleAdapter<Dictionary<string, object?>>>>();
        ReflectionContextProjector<Dictionary<string, object?>> projector = new();

        FeelRuleAdapter<Dictionary<string, object?>> emptyAdapter = new("feel-empty", "  ", null, projector, log)
        {
            Order = 3,
            DependsOn = ["dep1"]
        };
        emptyAdapter.Code.Should().Be("feel-empty");
        emptyAdapter.Order.Should().Be(3);
        emptyAdapter.DependsOn.Should().ContainSingle("dep1");
        emptyAdapter.HookPoint.Should().Be(HookPoint.BeforeRule);
        emptyAdapter.Type.Should().Be(RuleType.Validation);
        emptyAdapter.Name.Should().Be("FEEL:feel-empty");
        emptyAdapter.Dependencies.Should().BeEmpty();
        await emptyAdapter.ExecuteAsync(new Dictionary<string, object?>());

        RuleResult emptyRes = await emptyAdapter.EvaluateAsync(new Dictionary<string, object?>(), new FactBag(), CancellationToken.None);
        emptyRes.IsSuccess.Should().BeFalse();

        // Exception branch (divide by zero)
        FeelRuleAdapter<Dictionary<string, object?>> errAdapter = new("feel-err", "1 / 0 = 0", null, projector, log);
        RuleResult errRes = await errAdapter.EvaluateAsync(new Dictionary<string, object?>(), new FactBag(), CancellationToken.None);
        errRes.IsSuccess.Should().BeFalse();
        errRes.Errors[0].Should().Contain("FEEL expression error");

        // JsonElement unwrapping (null, undefined, true, false, string, int32, int64, decimal, double, array, object)
        using JsonDocument doc = JsonDocument.Parse(
            """
            {
              "flagTrue": true,
              "flagFalse": false,
              "str": "ok",
              "i32": 42,
              "i64": 9223372036854775800,
              "dec": 12.34,
              "dbl": 1e300,
              "n": null,
              "arr": [1, 2],
              "nested": { "isVgm": true }
            }
            """);
        Dictionary<string, object?> ctx = new()
        {
            ["payload"] = doc.RootElement.Clone(),
            ["undef"] = default(JsonElement)
        };
        FactBag facts = new();
        facts.Set("factJson", JsonDocument.Parse("\"fromFact\"").RootElement.Clone());

        FeelRuleAdapter<Dictionary<string, object?>> richAdapter = new(
            "feel-rich",
            "payload.nested.isVgm = true and payload.i32 = 42",
            [new FeelOutputField { Path = "outVal", ValueExpression = "payload.i32 + 1" }],
            projector,
            log);
        RuleResult okRes = await richAdapter.EvaluateAsync(ctx, facts, CancellationToken.None);
        okRes.IsSuccess.Should().BeTrue();
        facts.Get<object>("outVal").Should().NotBeNull();
    }

    [Fact]
    public async Task JavaScriptRuleAdapter_CoversMetadata_Empty_Error_IsTruthy_And_OutputFieldError()
    {
        IMLog<JavaScriptRuleAdapter<Dictionary<string, object?>>> log = Substitute.For<IMLog<JavaScriptRuleAdapter<Dictionary<string, object?>>>>();
        ReflectionContextProjector<Dictionary<string, object?>> projector = new();

        JavaScriptRuleAdapter<Dictionary<string, object?>> emptyAdapter = new("js-empty", " ", null, projector, log)
        {
            Order = 2,
            DependsOn = ["d1"]
        };
        emptyAdapter.Code.Should().Be("js-empty");
        emptyAdapter.Order.Should().Be(2);
        emptyAdapter.DependsOn.Should().ContainSingle("d1");
        emptyAdapter.HookPoint.Should().Be(HookPoint.BeforeRule);
        emptyAdapter.Type.Should().Be(RuleType.Validation);
        emptyAdapter.Name.Should().Be("JS:js-empty");
        emptyAdapter.Dependencies.Should().BeEmpty();
        await emptyAdapter.ExecuteAsync(new Dictionary<string, object?>());

        (await emptyAdapter.EvaluateAsync(new Dictionary<string, object?>(), new FactBag(), CancellationToken.None)).IsSuccess.Should().BeFalse();

        // Runtime error branch
        JavaScriptRuleAdapter<Dictionary<string, object?>> errAdapter = new("js-err", "throw new Error('boom')", null, projector, log);
        RuleResult errRes = await errAdapter.EvaluateAsync(new Dictionary<string, object?>(), new FactBag(), CancellationToken.None);
        errRes.IsSuccess.Should().BeFalse();

        // Output field that throws + output field that succeeds
        FactBag facts = new();
        facts.Set("x", 10);
        JavaScriptRuleAdapter<Dictionary<string, object?>> outAdapter = new(
            "js-out",
            "'nonempty'",
            [
                new FeelOutputField { Path = "good", ValueExpression = "x * 2" },
                new FeelOutputField { Path = "bad", ValueExpression = "throw new Error('bad')" }
            ],
            projector,
            log);
        RuleResult okRes = await outAdapter.EvaluateAsync(new Dictionary<string, object?>(), facts, CancellationToken.None);
        okRes.IsSuccess.Should().BeTrue();
        facts.Get<object>("good").Should().Be(20d);
        facts.Get<object>("bad").Should().BeNull();

        // Falsy variants: null, 0, "", false; truthy object
        foreach (string expr in new[] { "null", "0", "''", "false" })
        {
            JavaScriptRuleAdapter<Dictionary<string, object?>> falsy = new("js-f", expr, null, projector, log);
            (await falsy.EvaluateAsync(new Dictionary<string, object?>(), new FactBag(), CancellationToken.None)).IsSuccess.Should().BeFalse();
        }

        JavaScriptRuleAdapter<Dictionary<string, object?>> objTruthy = new("js-obj", "({ a: 1 })", null, projector, log);
        (await objTruthy.EvaluateAsync(new Dictionary<string, object?>(), new FactBag(), CancellationToken.None)).IsSuccess.Should().BeTrue();
    }

    [Fact]
    public async Task LiquidRuleAdapter_CoversMetadata_NoEngine_RenderError_JsonFormat_And_DefaultKey()
    {
        IMLog<LiquidRuleAdapter<Dictionary<string, object?>>> log = Substitute.For<IMLog<LiquidRuleAdapter<Dictionary<string, object?>>>>();
        ReflectionContextProjector<Dictionary<string, object?>> projector = new();
        MJsonSerializeService json = new();

        LiquidRuleAdapter<Dictionary<string, object?>> noEngine = new("liq-1", "hi", "text", "", projector, json, log, null)
        {
            Order = 4,
            DependsOn = ["a"]
        };
        noEngine.Code.Should().Be("liq-1");
        noEngine.Order.Should().Be(4);
        noEngine.DependsOn.Should().ContainSingle("a");
        noEngine.HookPoint.Should().Be(HookPoint.BeforeRule);
        noEngine.Type.Should().Be(RuleType.Business);
        noEngine.Name.Should().Be("Liquid:liq-1");
        noEngine.Dependencies.Should().BeEmpty();
        await noEngine.ExecuteAsync(new Dictionary<string, object?>());

        (await noEngine.EvaluateAsync(new Dictionary<string, object?>(), new FactBag(), CancellationToken.None)).IsSuccess.Should().BeFalse();

        // Engine throws
        ITemplateEngine throwingEngine = Substitute.For<ITemplateEngine>();
        throwingEngine.RenderAsync(Arg.Any<string>(), Arg.Any<IDictionary<string, object?>>(), Arg.Any<CancellationToken>())
            .Returns<Task<string>>(_ => throw new InvalidOperationException("render boom"));
        LiquidRuleAdapter<Dictionary<string, object?>> errAdapter = new("liq-err", "hi", "text", "out", projector, json, log, throwingEngine);
        (await errAdapter.EvaluateAsync(new Dictionary<string, object?>(), new FactBag(), CancellationToken.None)).IsSuccess.Should().BeFalse();

        // JSON output format + FactBag merge
        FactBag facts = new();
        facts.Set("count", 7);
        LiquidRuleAdapter<Dictionary<string, object?>> jsonAdapter = new(
            "liq-json",
            """{"total": {{ count }}}""",
            "json",
            "parsedObj",
            projector,
            json,
            log,
            new ScribanTemplateEngine());
        RuleResult ok = await jsonAdapter.EvaluateAsync(new Dictionary<string, object?> { ["k"] = "v" }, facts, CancellationToken.None);
        ok.IsSuccess.Should().BeTrue();
        facts.Get<object>("parsedObj").Should().NotBeNull();
    }

    [Fact]
    public async Task SubFlowRuleAdapter_And_SubFlowCallStack_CoverMetadata_Transforms_Exceptions_And_Cycle()
    {
        IRuleSetStore store = Substitute.For<IRuleSetStore>();
        store.GetAsync("throws-wf", Arg.Any<int?>(), Arg.Any<CancellationToken>())
            .Returns<Task<string?>>(_ => throw new InvalidOperationException("store error"));

        RuleGraphParser parser = new(new MJsonSerializeService());
        RulesEngineService engine = new(store: store, graphParser: parser);
        IMLog<SubFlowRuleAdapter<Dictionary<string, object?>>> log = Substitute.For<IMLog<SubFlowRuleAdapter<Dictionary<string, object?>>>>();
        ReflectionContextProjector<Dictionary<string, object?>> projector = new();

        List<SubFlowInputMapping> inputs =
        [
            new SubFlowInputMapping { SourcePath = "s1", TargetPath = "t1", TransformExpression = "string(s1)" },
            new SubFlowInputMapping { SourcePath = "s2", TargetPath = "t2", TransformExpression = "number(s2)" },
            new SubFlowInputMapping { SourcePath = "s3", TargetPath = "t3", TransformExpression = "number(s3)" },
            new SubFlowInputMapping { SourcePath = "s4", TargetPath = "t4", TransformExpression = "boolean(s4)" },
            new SubFlowInputMapping { SourcePath = "s5", TargetPath = "t5", TransformExpression = "boolean(s5)" },
            new SubFlowInputMapping { SourcePath = "s6", TargetPath = "t6", TransformExpression = "custom(s6)" }
        ];

        SubFlowRuleAdapter<Dictionary<string, object?>> adapter = new(
            "sf-node",
            "throws-wf",
            inputs,
            [new SubFlowOutputMapping { ChildPath = "c", ParentPath = "", ExposeToParent = true }],
            engine,
            projector,
            log)
        {
            Order = 1,
            DependsOn = ["d"]
        };

        adapter.Code.Should().Be("sf-node");
        adapter.Order.Should().Be(1);
        adapter.DependsOn.Should().ContainSingle("d");
        adapter.HookPoint.Should().Be(HookPoint.BeforeRule);
        adapter.Type.Should().Be(RuleType.Business);
        adapter.Name.Should().Be("SubFlow:throws-wf");
        adapter.Dependencies.Should().BeEmpty();
        await adapter.ExecuteAsync(new Dictionary<string, object?>());

        Dictionary<string, object?> ctx = new()
        {
            ["s1"] = 123,
            ["s2"] = "45.5",
            ["s3"] = "not-a-number",
            ["s4"] = "true",
            ["s5"] = "not-a-bool",
            ["s6"] = "raw"
        };
        RuleResult res = await adapter.EvaluateAsync(ctx, new FactBag(), CancellationToken.None);
        res.IsSuccess.Should().BeFalse();
        res.Errors[0].Should().Contain("store error");

        // SubFlowCycleException rethrow when already on call stack
        using (SubFlowCallStack.Push("throws-wf"))
        {
            SubFlowCallStack.Current.Should().Contain("throws-wf");
            await FluentActions.Awaiting(() => adapter.EvaluateAsync(ctx, new FactBag(), CancellationToken.None))
                .Should().ThrowAsync<SubFlowCycleException>();
        }
    }

    // --- MRuleAuthoringManifestRegistry ---

    [Fact]
    public void MRuleAuthoringManifestRegistry_ReflectionFallback_CoversRichSchemaTypesAndServiceProvider()
    {
        ServiceCollection services = new();
        services.AddSingleton(new RichSchemaRule());
        using ServiceProvider sp = services.BuildServiceProvider();

        MRuleAuthoringManifestRegistry registry = new(sp, [typeof(RichSchemaRule).Assembly]);
        IReadOnlyList<MRuleAuthoringManifest> manifests = registry.GetManifests();

        manifests.Should().NotBeEmpty();
        MRuleAuthoringEntry? richEntry = manifests
            .SelectMany(m => m.Rules)
            .FirstOrDefault(r => r.Code == "RICH_SCHEMA_RULE");
        richEntry.Should().NotBeNull();
        richEntry!.DisplayName.Should().Be("Rich Schema Rule");
        richEntry.Category.Should().Be("Billing");
        richEntry.Icon.Should().Be("coin");
        richEntry.Tags.Should().Contain("finance");
        richEntry.Description.Should().Be("Validates rich schema");
        richEntry.IsPaletteVisible.Should().BeTrue();
        richEntry.DependsOn.Should().ContainSingle("BASE_RULE");

        richEntry.ContextSchema.Should().NotBeNull();
        IReadOnlyList<MFactSchemaField> fields = richEntry.ContextSchema!.Fields;
        fields.Should().Contain(f => f.Path == "flag" && f.DataType == "boolean");
        fields.Should().Contain(f => f.Path == "nullableInt" && f.DataType == "number" && !f.Required);
        fields.Should().Contain(f => f.Path == "price" && f.DataType == "number");
        fields.Should().Contain(f => f.Path == "grade" && f.DataType == "string");
        fields.Should().Contain(f => f.Path == "id" && f.DataType == "string");
        fields.Should().Contain(f => f.Path == "createdAt" && f.DataType == "date");
        fields.Should().Contain(f => f.Path == "birthDate" && f.DataType == "date");
        fields.Should().Contain(f => f.Path == "startTime" && f.DataType == "date");
        fields.Should().Contain(f => f.Path == "primitiveTags" && f.DataType == "array");
        fields.Should().Contain(f => f.Path == "items" && f.DataType == "array" && f.Children.Count > 0);
        fields.Should().Contain(f => f.Path == "nested" && f.DataType == "object");
        fields.Should().NotContain(f => f.Label == "WriteOnly");
    }

    // --- FileRuleSetAuditStore ---

    [Fact]
    public async Task FileRuleSetAuditStore_CoversMalformedLines_BlankLines_Filters_MissingFile_And_InvalidTenant()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "mbb-audit-" + Guid.NewGuid().ToString("N"));
        try
        {
            SystemExecutionContextAccessor accessor = new();
            accessor.Set(new SystemExecutionContext(null, null, null, "corr", null, null, false, [], "test"));

            FileRuleSetAuditStore store = new(tempDir, new MJsonSerializeService(), accessor);

            // Missing file returns empty page & clamps page/pageSize
            RuleSetAuditPage emptyPage = await store.QueryAsync(workflowName: null, page: 0, pageSize: 999);
            emptyPage.Page.Should().Be(1);
            emptyPage.PageSize.Should().Be(500);
            emptyPage.TotalCount.Should().Be(0);

            // Append with null tenant -> resolves to "default"
            await store.AppendAsync(new RuleSetAuditEntry
            {
                Id = "1",
                TenantId = "",
                WorkflowName = "wf-a",
                Action = "Save",
                TimestampUtc = DateTimeOffset.UtcNow
            });
            await store.AppendAsync(new RuleSetAuditEntry
            {
                Id = "2",
                TenantId = "default",
                WorkflowName = "wf-b",
                Action = "Activate",
                TimestampUtc = DateTimeOffset.UtcNow
            });

            // Inject blank line, "null" JSON line, and malformed JSON line into NDJSON file
            string auditFile = Path.Combine(tempDir, "default", "__audit", "ruleset-audit.ndjson");
            await File.AppendAllTextAsync(auditFile, Environment.NewLine + "   " + Environment.NewLine + "null" + Environment.NewLine + "{bad-json" + Environment.NewLine);

            RuleSetAuditPage filtered = await store.QueryAsync(workflowName: "wf-a", page: 1, pageSize: 10);
            filtered.TotalCount.Should().Be(1);
            filtered.Items[0].Id.Should().Be("1");

            // Invalid tenant segment fails sanitization
            await FluentActions.Awaiting(() => store.AppendAsync(new RuleSetAuditEntry
            {
                Id = "bad",
                TenantId = "../escape",
                WorkflowName = "wf"
            })).Should().ThrowAsync<Exception>();
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    // --- RuleEngineServiceCollectionExtensions ---

    [Fact]
    public void RuleEngineServiceCollectionExtensions_CoversConfigureCallbacks_CacheDisabled_RootPaths_And_EventBridgeVariants()
    {
        IConfiguration config = new ConfigurationBuilder().Build();
        string tempRoot = Path.Combine(Path.GetTempPath(), "mbb-store-" + Guid.NewGuid().ToString("N"));
        IHostEnvironment hostEnv = Substitute.For<IHostEnvironment>();
        hostEnv.ContentRootPath.Returns(tempRoot);

        // 1. AddRuleEngineStore with configure, configureControlPlane, EnableRuntimeCache=false, UseContentRoot=true, relative RootPath
        ServiceCollection s1 = new();
        s1.AddSingleton(hostEnv);
        s1.AddRuleEngineStore(
            config,
            cfg =>
            {
                cfg.EnableRuntimeCache = false;
                cfg.UseContentRoot = true;
                cfg.RootPath = "custom-rules";
            },
            cp => cp.RequireApproval = true);
        RuleEngineServiceCollectionExtensions.AddRuleEventBridge(s1); // alias method, wraps factory-based IRuleSetChangeNotifier

        using ServiceProvider p1 = s1.BuildServiceProvider();
        p1.GetService<IRuleSetRuntimeCache>().Should().BeNull();
        p1.GetRequiredService<IRuleSetStore>().Should().BeOfType<FileRuleSetStore>();
        p1.GetRequiredService<IRuleSetAuditStore>().Should().BeOfType<FileRuleSetAuditStore>();
        p1.GetRequiredService<MRuleContextJsonRegistry>().Should().NotBeNull();
        p1.GetRequiredService<IRuleSetChangeNotifier>().Should().BeOfType<CloudEventPublishingNotifier>();
        p1.GetRequiredService<IOptions<RuleControlPlaneOptions>>().Value.RequireApproval.Should().BeTrue();

        // 2. AddRuleEngineEventBridge with NO existing notifier
        ServiceCollection s2 = new();
        s2.AddRuleEngineEventBridge();
        using ServiceProvider p2 = s2.BuildServiceProvider();
        p2.GetRequiredService<IRuleSetChangeNotifier>().Should().BeOfType<CloudEventPublishingNotifier>();

        // 3. AddRuleEngineEventBridge wrapping ImplementationInstance notifier
        ServiceCollection s3 = new();
        s3.AddSingleton<IRuleSetChangeNotifier>(new InMemoryRuleSetChangeNotifier());
        s3.AddRuleEngineEventBridge();
        using ServiceProvider p3 = s3.BuildServiceProvider();
        p3.GetRequiredService<IRuleSetChangeNotifier>().Should().BeOfType<CloudEventPublishingNotifier>();

        // 4. AddRuleEngineEventBridge wrapping ImplementationType notifier
        ServiceCollection s4 = new();
        s4.AddSingleton<IRuleSetChangeNotifier, InMemoryRuleSetChangeNotifier>();
        s4.AddRuleEngineEventBridge();
        using ServiceProvider p4 = s4.BuildServiceProvider();
        p4.GetRequiredService<IRuleSetChangeNotifier>().Should().BeOfType<CloudEventPublishingNotifier>();

        // 5. AddRuleEngineStore with empty RootPath & rooted RootPath
        ServiceCollection s5 = new();
        s5.AddRuleEngineStore(config, cfg => { cfg.RootPath = ""; cfg.UseContentRoot = false; });
        using ServiceProvider p5 = s5.BuildServiceProvider();
        p5.GetRequiredService<IRuleSetStore>().Should().BeOfType<FileRuleSetStore>();
    }
}
