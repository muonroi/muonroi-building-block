namespace Muonroi.AspNetCore.Tests.Controllers;

public sealed class UiEngineManifestControllerCoverageTests
{
    [Fact]
    public void Validate_V2MissingShellAuthAndInvalidContractsAndBindings_CollectsAllErrorsAndWarnings()
    {
        ICatalogScanService scanService = Substitute.For<ICatalogScanService>();
        UiEngineManifestController controller = new(scanService);

        MUiEngineManifest manifest = new()
        {
            SchemaVersion = MUiEngineManifest.MSchemaVersionV2,
            AppShell = null,
            AuthProfile = null,
            ApiContracts =
            [
                new MUiEngineApiContract { OperationId = "", EndpointPath = "no-leading-slash", HttpMethod = "TRACE" }
            ],
            RuleBindings =
            [
                new MUiEngineRuleBinding { EndpointRoute = "", OrderedRules = [] },
                new MUiEngineRuleBinding { EndpointRoute = "/api/v1/orders", OrderedRules = ["R1", "r1"] }
            ],
            GenerationHints = null
        };

        ActionResult<MUiEngineManifestValidationResponse> result = controller.Validate(manifest);
        MUiEngineManifestValidationResponse payload = ((OkObjectResult)result.Result!).Value.Should().BeOfType<MUiEngineManifestValidationResponse>().Subject;

        payload.IsValid.Should().BeFalse();
        payload.Errors.Should().Contain(e => e.Contains("appShell is required"));
        payload.Errors.Should().Contain(e => e.Contains("authProfile is required"));
        payload.Errors.Should().Contain(e => e.Contains("operationId is required"));
        payload.Errors.Should().Contain(e => e.Contains("must start with '/'"));
        payload.Errors.Should().Contain(e => e.Contains("is invalid"));
        payload.Errors.Should().Contain(e => e.Contains("endpointRoute is required"));
        payload.Errors.Should().Contain(e => e.Contains("must have orderedRules"));
        payload.Errors.Should().Contain(e => e.Contains("duplicate rule codes"));
        payload.Warnings.Should().Contain(w => w.Contains("generationHints is missing"));
    }

    [Fact]
    public void Validate_V2EmptyRootLayoutAndInvalidAuthProfileFields_CollectsErrors()
    {
        UiEngineManifestController controller = new(Substitute.For<ICatalogScanService>());

        MUiEngineManifest manifest = new()
        {
            SchemaVersion = MUiEngineManifest.MSchemaVersionV2,
            AppShell = new MUiEngineAppShell { RootLayout = " " },
            AuthProfile = new MUiEngineAuthProfile { TokenSource = "invalid", FailurePolicy = "panic" },
            ApiContracts = null,
            RuleBindings = null,
            GenerationHints = null
        };

        MUiEngineManifestValidationResponse payload = ((OkObjectResult)controller.Validate(manifest).Result!).Value
            .Should().BeOfType<MUiEngineManifestValidationResponse>().Subject;

        payload.IsValid.Should().BeFalse();
        payload.Errors.Should().Contain(e => e.Contains("appShell.rootLayout"));
        payload.Errors.Should().Contain(e => e.Contains("authProfile.tokenSource"));
        payload.Errors.Should().Contain(e => e.Contains("authProfile.failurePolicy"));
        payload.Warnings.Should().HaveCount(3);
    }

    [Fact]
    public void Validate_CompleteValidV2Manifest_HasZeroErrorsAndZeroWarnings()
    {
        UiEngineManifestController controller = new(Substitute.For<ICatalogScanService>());

        MUiEngineManifest manifest = new()
        {
            SchemaVersion = MUiEngineManifest.MSchemaVersionV2,
            AppShell = new MUiEngineAppShell { RootLayout = "m-shell-default" },
            AuthProfile = new MUiEngineAuthProfile { TokenSource = "cookie", FailurePolicy = "redirect" },
            ApiContracts =
            [
                new MUiEngineApiContract { OperationId = "Orders_List", EndpointPath = "/api/v1/orders", HttpMethod = "GET" }
            ],
            RuleBindings =
            [
                new MUiEngineRuleBinding { EndpointRoute = "/api/v1/orders", OrderedRules = ["R1", "R2"] }
            ],
            GenerationHints = new MUiEngineGenerationHints()
        };

        MUiEngineManifestValidationResponse payload = ((OkObjectResult)controller.Validate(manifest).Result!).Value
            .Should().BeOfType<MUiEngineManifestValidationResponse>().Subject;

        payload.IsValid.Should().BeTrue();
        payload.Errors.Should().BeEmpty();
        payload.Warnings.Should().BeEmpty();
    }

    [Fact]
    public async Task GeneratePrompt_NullManifestAndEmptyCatalog_ScansCatalogAndBuildsTemplate()
    {
        ICatalogScanService scanService = Substitute.For<ICatalogScanService>();
        scanService.ScanApisAsync(Arg.Any<CancellationToken>()).Returns(new List<MUiEngineCatalogApiDescriptor>
        {
            new()
            {
                ControllerName = "Orders",
                ActionName = "GetAll",
                HttpMethod = "GET",
                Route = "/api/v1/orders",
                RequestType = "None",
                ResponseType = "OrderListDto"
            }
        });
        scanService.ScanRulesAsync(Arg.Any<CancellationToken>()).Returns(new List<MUiEngineCatalogRuleDescriptor>
        {
            new()
            {
                Code = "ORDER_LIMIT",
                ContextType = "OrderContext",
                Order = 1,
                DependsOn = ["BASE_RULE"]
            }
        });
        scanService.BuildBindingsAsync(Arg.Any<CancellationToken>()).Returns(new List<MUiEngineCatalogBinding>
        {
            new()
            {
                EndpointRoute = "/api/v1/orders",
                WorkflowName = "OrdersWorkflow",
                ContextType = "OrderContext",
                Rules =
                [
                    new MUiEngineCatalogRuleRef { Code = "R2", Order = 2 },
                    new MUiEngineCatalogRuleRef { Code = "R1", Order = 1 }
                ]
            }
        });

        UiEngineManifestController controller = new(scanService);
        MUiEngineGeneratePromptRequest request = new()
        {
            Manifest = null,
            CatalogApis = null,
            CatalogRules = null
        };

        MUiEngineManifestPromptResponse response = ((OkObjectResult)(await controller.GeneratePrompt(request, CancellationToken.None)).Result!).Value
            .Should().BeOfType<MUiEngineManifestPromptResponse>().Subject;

        response.ApiCount.Should().Be(1);
        response.RuleCount.Should().Be(1);
        response.MissingFields.Should().Contain(["appShell", "authProfile", "apiContracts", "ruleBindings", "generationHints"]);
        response.Prompt.Should().Contain("Orders.GetAll").And.Contain("ORDER_LIMIT").And.Contain("BASE_RULE");
    }

    [Fact]
    public async Task GeneratePrompt_WithPopulatedManifestAndRequestCatalog_PreservesExistingFields()
    {
        ICatalogScanService scanService = Substitute.For<ICatalogScanService>();
        scanService.BuildBindingsAsync(Arg.Any<CancellationToken>()).Returns(new List<MUiEngineCatalogBinding>());

        UiEngineManifestController controller = new(scanService);
        MUiEngineGeneratePromptRequest request = new()
        {
            Manifest = new MUiEngineManifest
            {
                AppShell = new MUiEngineAppShell { RootLayout = "custom-shell" },
                AuthProfile = new MUiEngineAuthProfile { TokenSource = "localStorage", FailurePolicy = "retry" },
                ApiContracts = [new MUiEngineApiContract { OperationId = "Op1", EndpointPath = "/api/op", HttpMethod = "POST" }],
                RuleBindings = [new MUiEngineRuleBinding { EndpointRoute = "/api/op", OrderedRules = ["R1"] }],
                GenerationHints = new MUiEngineGenerationHints { OutputBasePath = "./out" }
            },
            CatalogApis = [new MUiEngineCatalogApiDescriptor { ControllerName = "C", ActionName = "A", HttpMethod = "GET", Route = "/r" }],
            CatalogRules = [new MUiEngineCatalogRuleDescriptor { Code = "R1", ContextType = "Ctx", Order = 1 }]
        };

        MUiEngineManifestPromptResponse response = ((OkObjectResult)(await controller.GeneratePrompt(request, CancellationToken.None)).Result!).Value
            .Should().BeOfType<MUiEngineManifestPromptResponse>().Subject;

        response.MissingFields.Should().BeEmpty();
        response.ApiCount.Should().Be(1);
        response.RuleCount.Should().Be(1);
        response.Prompt.Should().Contain("custom-shell");
    }
}
