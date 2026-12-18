using System.CodeDom.Compiler;
using System.Reflection;
using FluentAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Muonroi.AspNetCore.Attributes;
using Muonroi.Core.Abstractions.Context;
using Muonroi.Logging.Abstractions;
using Muonroi.RuleEngine.Abstractions;
using Muonroi.UiEngine.Catalog.Attributes;
using Muonroi.UiEngine.Catalog.Models;
using Muonroi.UiEngine.Catalog.Services;
using NSubstitute;
using RuntimeRuleOptions = Muonroi.RuleEngine.Runtime.Rules.RuleOptions;

namespace Muonroi.UiEngine.Catalog.Tests
{
    public sealed class OrderContext;
    public sealed class OrderCheckoutContext;
    public sealed class BillingPayload;
    public sealed class Context;
    public sealed class UnboundOnlyContext;
    public sealed class NoRulesAtAllContext;
    public sealed class UnregisteredDependency;

    public sealed class CatalogTestOrderBaseRule : ICompensatableRule<OrderCheckoutContext>
    {
        public string Code => "CATALOG_TEST_ORDER_BASE";
        public int Order => 1;
        public HookPoint HookPoint => HookPoint.BeforeRule;
        public RuleType Type => RuleType.Validation;
        public Task CompensateAsync(OrderCheckoutContext context, FactBag facts, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    public sealed class CatalogTestOrderCheckPrimaryRule : IRule<OrderCheckoutContext>
    {
        public string Code => "CATALOG_TEST_ORDER_1";
        public int Order => 10;
        public IReadOnlyList<string> DependsOn => ["  ", "CATALOG_TEST_ORDER_BASE", "catalog_test_order_base", "UNKNOWN_DEP_XYZ"];
        public HookPoint HookPoint => HookPoint.AfterRule;
        public RuleType Type => RuleType.Business;
    }

    public sealed class CatalogTestOrderCheckDuplicateHigherOrderRule : IRule<OrderCheckoutContext>
    {
        public string Code => "CATALOG_TEST_ORDER_1";
        public int Order => 25;
    }

    public sealed class CatalogTestWhitespaceCodeRule : IRule<OrderCheckoutContext>
    {
        public string Code => "   ";
    }

    public sealed class CatalogTestDefaultMembersRule : IRule<OrderContext>
    {
        public string Code => "CATALOG_TEST_ORDER_DEFAULT";
    }

    public sealed class CatalogTestStringOrderRule : IRule<OrderCheckoutContext>
    {
        public string Code => "CATALOG_TEST_STRING_ORDER";
        public string Order => "42";
        int IRule<OrderCheckoutContext>.Order => 42;
    }

    public sealed class CatalogTestInvalidStringOrderRule : IRule<OrderCheckoutContext>
    {
        public string Code => "CATALOG_TEST_INVALID_ORDER";
        public string Order => "not-a-number";
        int IRule<OrderCheckoutContext>.Order => 0;
    }

    public sealed class CatalogTestNullOrderRule : IRule<OrderCheckoutContext>
    {
        public string Code => "CATALOG_TEST_NULL_ORDER";
        public int? Order => null;
        int IRule<OrderCheckoutContext>.Order => 0;
    }

    public sealed class CatalogTestPrivateCtorRule : IRule<BillingPayload>
    {
        private CatalogTestPrivateCtorRule()
        {
        }

        public string Code => "CATALOG_TEST_PRIVATE_CTOR";
        public int Order => 3;
    }

    public sealed class CatalogTestUninstantiableRule(UnregisteredDependency dep) : IRule<UnboundOnlyContext>
    {
        public UnregisteredDependency Dependency { get; } = dep;
        public string Code => "SHOULD_FALLBACK_TO_TYPE_NAME";
    }

    [GeneratedCode("Muonroi.RuleGen", "1.0.0")]
    public sealed class CatalogTestGeneratedAttrRule : IRule<Context>
    {
        public string Code => "CATALOG_TEST_GEN_ATTR";
    }

    public sealed class CatalogScanServiceComprehensiveTests
    {
        [AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
        private sealed class AllowAnonymousWithoutTenantAttribute : Attribute;

        [AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
        private sealed class MPublicEndpointAttribute(string reason) : Attribute
        {
            public string Reason { get; } = reason;
        }

        [AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
        private sealed class MOwnerScopedAttribute : Attribute;

        private sealed class SampleRequestDto;
        private sealed class SampleFallbackDto;
        private sealed class SampleResponseDto;
        private sealed class PlainModel;
        private sealed class Entity;

        private abstract class GenericControllerBase<T> : ControllerBase;

        [Authorize(Roles = "Admin, Editor, admin, , ", Policy = "PolicyA, PolicyB", AuthenticationSchemes = "Bearer, ApiKey")]
        private sealed class ComprehensiveApiController : ControllerBase
        {
            [HttpPost]
            [BindRuleContext(typeof(OrderCheckoutContext), WorkflowName = "  checkout-flow  ")]
            public IActionResult Checkout([FromBody] SampleRequestDto dto) => Ok(dto);

            [HttpPost]
            [BindRuleContext(typeof(OrderCheckoutContext), WorkflowName = "   ")]
            public IActionResult RunRuleset() => Ok();

            [HttpGet]
            [BindRuleContext(typeof(NoRulesAtAllContext))]
            public IActionResult NoRulesEndpoint() => Ok();

            [HttpGet]
            [AllowAnonymous]
            public IActionResult AnonymousAction() => Ok();

            [HttpGet]
            [AllowAnonymousWithoutTenant]
            public IActionResult NoTenantAction() => Ok();

            [HttpGet]
            [MPublicEndpoint("Custom attr public reason")]
            [MOwnerScoped]
            public IActionResult CustomSecurityAttrAction() => Ok();
        }

        [GenericCrudPermission(ReadPermission = "Custom.Read", UpdatePermission = "Custom.Update", DeletePermission = "Custom.Delete")]
        private sealed class ExplicitCrudController : ControllerBase
        {
            [HttpGet]
            public IActionResult Get() => Ok();

            [HttpPut]
            public IActionResult Put() => Ok();

            [HttpPatch]
            public IActionResult Patch() => Ok();

            [HttpDelete]
            public IActionResult Delete() => Ok();

            [HttpHead]
            public IActionResult Head() => Ok();
        }

        [GenericCrudPermission]
        private sealed class PlainModelCrudController : GenericControllerBase<PlainModel>
        {
            [HttpPut]
            public IActionResult Update() => Ok();
        }

        [GenericCrudPermission]
        private sealed class ExactEntityNameCrudController : GenericControllerBase<Entity>
        {
            [HttpGet]
            public IActionResult Read() => Ok();
        }

        [GenericCrudPermission]
        private sealed class StructArgCrudController : GenericControllerBase<int>
        {
            [HttpGet]
            public IActionResult Read() => Ok();
        }

        [GenericCrudPermission]
        private sealed class NamelessCrudController : ControllerBase
        {
            [HttpGet]
            public IActionResult Read() => Ok();
        }

        [Fact]
        public async Task ScanApisAsync_HonorsCancellationToken()
        {
            CatalogScanService sut = CreateSut();
            using CancellationTokenSource cts = new();
            cts.Cancel();

            await Assert.ThrowsAsync<OperationCanceledException>(() => sut.ScanApisAsync(cts.Token));
            await Assert.ThrowsAsync<OperationCanceledException>(() => sut.ScanRulesAsync(cts.Token));
        }

        [Fact]
        public async Task ScanApisAsync_CoversRoutesParametersResponsesAttributesAndCrudFallbacks()
        {
            // 1. Body parameter via BindingSource.Body + 200/201/400 response types + messy route with query string & duplicate slashes
            ApiDescription checkoutApi = CreateControllerApi(
                typeof(ComprehensiveApiController),
                nameof(ComprehensiveApiController.Checkout),
                "post",
                "  //api///v1//ordercheckout/submit/?debug=true  ");
            checkoutApi.ParameterDescriptions.Add(new ApiParameterDescription
            {
                Source = BindingSource.Query,
                Type = typeof(string)
            });
            checkoutApi.ParameterDescriptions.Add(new ApiParameterDescription
            {
                Source = BindingSource.Body,
                Type = typeof(SampleRequestDto)
            });
            checkoutApi.SupportedResponseTypes.Add(new ApiResponseType { StatusCode = 400, Type = typeof(string) });
            checkoutApi.SupportedResponseTypes.Add(new ApiResponseType { StatusCode = 201, Type = typeof(object) });
            checkoutApi.SupportedResponseTypes.Add(new ApiResponseType { StatusCode = 200, Type = typeof(SampleResponseDto) });

            // 2. Custom BindingSource with Id="Body" and Type=null (uses ModelMetadata.ModelType fallback) + only 404 response + duplicate reference in EndpointMetadata
            ApiDescription customSecApi = CreateControllerApi(
                typeof(ComprehensiveApiController),
                nameof(ComprehensiveApiController.CustomSecurityAttrAction),
                null,
                "");
            EmptyModelMetadataProvider metadataProvider = new();
            customSecApi.ParameterDescriptions.Add(new ApiParameterDescription
            {
                Source = new BindingSource("Body", "Body", false, false),
                ModelMetadata = metadataProvider.GetMetadataForType(typeof(SampleFallbackDto))
            });
            customSecApi.SupportedResponseTypes.Add(new ApiResponseType { StatusCode = 404, Type = typeof(string) });
            // Add duplicate metadata reference and an extra distinct Authorize attribute
            ControllerActionDescriptor customSecAction = (ControllerActionDescriptor)customSecApi.ActionDescriptor;
            AuthorizeAttribute extraAuth = new() { Policy = "ExtraPolicy" };
            customSecAction.EndpointMetadata = [extraAuth, extraAuth];

            // 3. AllowAnonymous & AllowAnonymousWithoutTenant
            ApiDescription anonApi = CreateControllerApi(
                typeof(ComprehensiveApiController),
                nameof(ComprehensiveApiController.AnonymousAction),
                "GET",
                "api/v1/anon");
            ApiDescription noTenantApi = CreateControllerApi(
                typeof(ComprehensiveApiController),
                nameof(ComprehensiveApiController.NoTenantAction),
                "GET",
                "api/v1/no-tenant");

            // 4. Plain ActionDescriptor (not ControllerActionDescriptor) with null RouteValues and with partial/full RouteValues
            ApiDescription minimalNullRoutes = new()
            {
                HttpMethod = "GET",
                RelativePath = "api/v1/minimal-null",
                ActionDescriptor = new ActionDescriptor
                {
                    DisplayName = "MinimalNull",
                    RouteValues = new Dictionary<string, string?>()
                }
            };
            ApiDescription minimalNullDict = new()
            {
                HttpMethod = "GET",
                RelativePath = "api/v1/minimal-dict-null",
                ActionDescriptor = new ActionDescriptor
                {
                    DisplayName = "MinimalDictNull",
                    RouteValues = null!
                }
            };
            ApiDescription minimalWithValues = new()
            {
                HttpMethod = "GET",
                RelativePath = "api/v1/minimal-full",
                ActionDescriptor = new ActionDescriptor
                {
                    DisplayName = "MinimalFull",
                    RouteValues = new Dictionary<string, string?>
                    {
                        ["controller"] = "MinimalCtrl",
                        ["action"] = "MinimalAct"
                    }
                }
            };

            // 5. ControllerActionDescriptor with null ControllerTypeInfo, null MethodInfo, null EndpointMetadata
            ApiDescription sparseControllerApi = new()
            {
                HttpMethod = "GET",
                RelativePath = "api/v1/sparse",
                ActionDescriptor = new ControllerActionDescriptor
                {
                    ControllerName = "Sparse",
                    ActionName = "Index",
                    ControllerTypeInfo = null!,
                    MethodInfo = null!,
                    EndpointMetadata = null!
                }
            };

            // 6. GenericCrudPermission permutations (PUT, PATCH, DELETE, HEAD, PlainModel, ExactEntityName, StructArg, Nameless)
            ApiDescription explicitGet = CreateControllerApi(typeof(ExplicitCrudController), nameof(ExplicitCrudController.Get), "GET", "api/v1/crud/explicit");
            ApiDescription explicitPut = CreateControllerApi(typeof(ExplicitCrudController), nameof(ExplicitCrudController.Put), "PUT", "api/v1/crud/explicit");
            ApiDescription explicitPatch = CreateControllerApi(typeof(ExplicitCrudController), nameof(ExplicitCrudController.Patch), "PATCH", "api/v1/crud/explicit");
            ApiDescription explicitDelete = CreateControllerApi(typeof(ExplicitCrudController), nameof(ExplicitCrudController.Delete), "DELETE", "api/v1/crud/explicit");
            ApiDescription explicitHead = CreateControllerApi(typeof(ExplicitCrudController), nameof(ExplicitCrudController.Head), "HEAD", "api/v1/crud/explicit");
            ApiDescription plainModelPut = CreateControllerApi(typeof(PlainModelCrudController), nameof(PlainModelCrudController.Update), "PUT", "api/v1/crud/plain");
            ApiDescription exactEntityGet = CreateControllerApi(typeof(ExactEntityNameCrudController), nameof(ExactEntityNameCrudController.Read), "GET", "api/v1/crud/exact-entity");
            ApiDescription structArgGet = CreateControllerApi(typeof(StructArgCrudController), nameof(StructArgCrudController.Read), "GET", "api/v1/crud/struct-arg");
            ApiDescription namelessGet = CreateControllerApi(typeof(NamelessCrudController), nameof(NamelessCrudController.Read), "GET", "api/v1/crud/nameless", overrideControllerName: "");

            CatalogScanService sut = CreateSut(
                checkoutApi,
                customSecApi,
                anonApi,
                noTenantApi,
                minimalNullRoutes,
                minimalNullDict,
                minimalWithValues,
                sparseControllerApi,
                explicitGet,
                explicitPut,
                explicitPatch,
                explicitDelete,
                explicitHead,
                plainModelPut,
                exactEntityGet,
                structArgGet,
                namelessGet);

            IReadOnlyList<MUiEngineCatalogApiDescriptor> result = await sut.ScanApisAsync();

            MUiEngineCatalogApiDescriptor checkout = result.Single(x => x.Route == "/api/v1/ordercheckout/submit");
            checkout.HttpMethod.Should().Be("POST");
            checkout.RequestType.Should().Be(typeof(SampleRequestDto).FullName);
            checkout.ResponseType.Should().Be(typeof(SampleResponseDto).FullName);
            checkout.Roles.Should().Equal("Admin", "Editor");
            checkout.Policies.Should().Equal("PolicyA", "PolicyB");
            checkout.AuthSchemes.Should().Equal("ApiKey", "Bearer");
            checkout.RequiresTenantId.Should().BeTrue();

            MUiEngineCatalogApiDescriptor customSec = result.Single(x => x.Route == "/" && x.HttpMethod == "GET");
            customSec.RequestType.Should().Be(typeof(SampleFallbackDto).FullName);
            customSec.ResponseType.Should().BeNull();
            customSec.IsPublicEndpoint.Should().BeTrue();
            customSec.PublicEndpointReason.Should().Be("Custom attr public reason");
            customSec.IsOwnerScoped.Should().BeTrue();
            customSec.RequiresTenantId.Should().BeFalse();
            customSec.Policies.Should().Contain("ExtraPolicy");

            result.Single(x => x.Route == "/api/v1/anon").RequiresTenantId.Should().BeFalse();
            result.Single(x => x.Route == "/api/v1/no-tenant").RequiresTenantId.Should().BeFalse();
            result.Single(x => x.Route == "/api/v1/minimal-full").ControllerName.Should().Be("MinimalCtrl");
            result.Single(x => x.Route == "/api/v1/minimal-full").ActionName.Should().Be("MinimalAct");
            result.Single(x => x.Route == "/api/v1/minimal-dict-null").ControllerName.Should().BeEmpty();
            result.Single(x => x.Route == "/api/v1/sparse").ControllerName.Should().Be("Sparse");

            result.Single(x => x.Route == "/api/v1/crud/explicit" && x.HttpMethod == "GET").Permissions.Should().Equal("Custom.Read");
            result.Single(x => x.Route == "/api/v1/crud/explicit" && x.HttpMethod == "PUT").Permissions.Should().Equal("Custom.Update");
            result.Single(x => x.Route == "/api/v1/crud/explicit" && x.HttpMethod == "PATCH").Permissions.Should().Equal("Custom.Update");
            result.Single(x => x.Route == "/api/v1/crud/explicit" && x.HttpMethod == "DELETE").Permissions.Should().Equal("Custom.Delete");
            result.Single(x => x.Route == "/api/v1/crud/explicit" && x.HttpMethod == "HEAD").Permissions.Should().Equal("Custom.Read");
            result.Single(x => x.Route == "/api/v1/crud/plain").Permissions.Should().Equal("PlainModel.Update");
            result.Single(x => x.Route == "/api/v1/crud/exact-entity").Permissions.Should().Equal("Entity.View");
            result.Single(x => x.Route == "/api/v1/crud/struct-arg").Permissions.Should().Equal("StructArgCrud.View");
            result.Single(x => x.Route == "/api/v1/crud/nameless").Permissions.Should().Equal("Resource.View");
        }

        [Fact]
        public async Task ScanRulesAsync_DiscoversSourcesOrdersCompensatableCtorFallbacksAndToggles()
        {
            IOptionsMonitor<RuntimeRuleOptions> optionsMonitor = Substitute.For<IOptionsMonitor<RuntimeRuleOptions>>();
            optionsMonitor.CurrentValue.Returns(new RuntimeRuleOptions
            {
                RuleToggles = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase)
                {
                    ["CATALOG_TEST_ORDER_1"] = false,
                    ["CATALOG_TEST_ORDER_BASE"] = true
                },
                TenantRuleToggles = new Dictionary<string, Dictionary<string, bool>>(StringComparer.OrdinalIgnoreCase)
                {
                    ["tenant-alpha"] = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["CATALOG_TEST_ORDER_BASE"] = false,
                        ["CATALOG_TEST_STRING_ORDER"] = true
                    }
                }
            });

            ISystemExecutionContextAccessor ctxAccessor = Substitute.For<ISystemExecutionContextAccessor>();
            ISystemExecutionContext alphaCtx = Substitute.For<ISystemExecutionContext>();
            alphaCtx.TenantId.Returns("  tenant-alpha  ");
            ctxAccessor.Get().Returns(alphaCtx);

            CatalogScanService sut = CreateSut(optionsMonitor: optionsMonitor, contextAccessor: ctxAccessor);

            IReadOnlyList<MUiEngineCatalogRuleDescriptor> rules = await sut.ScanRulesAsync();

            // Deduplication kept Order = 10, globally disabled
            MUiEngineCatalogRuleDescriptor order1 = rules.Single(x => x.Code == "CATALOG_TEST_ORDER_1");
            order1.Order.Should().Be(10);
            order1.HookPoint.Should().Be("AfterRule");
            order1.RuleType.Should().Be("Business");
            order1.DependsOn.Should().Equal("CATALOG_TEST_ORDER_BASE", "UNKNOWN_DEP_XYZ");
            order1.IsEnabled.Should().BeFalse();
            order1.IsCompensatable.Should().BeFalse();
            order1.Source.Should().Be("code-first");

            // Compensatable + tenant-disabled override
            MUiEngineCatalogRuleDescriptor orderBase = rules.Single(x => x.Code == "CATALOG_TEST_ORDER_BASE");
            orderBase.IsCompensatable.Should().BeTrue();
            orderBase.IsEnabled.Should().BeFalse();

            // Tenant-enabled explicit override + string int parse
            MUiEngineCatalogRuleDescriptor strOrder = rules.Single(x => x.Code == "CATALOG_TEST_STRING_ORDER");
            strOrder.Order.Should().Be(42);
            strOrder.IsEnabled.Should().BeTrue();

            // Invalid string int parse & null int? property -> 0
            rules.Single(x => x.Code == "CATALOG_TEST_INVALID_ORDER").Order.Should().Be(0);
            rules.Single(x => x.Code == "CATALOG_TEST_NULL_ORDER").Order.Should().Be(0);

            // Whitespace code rule skipped
            rules.Should().NotContain(x => string.IsNullOrWhiteSpace(x.Code));

            // Default interface implementation members
            MUiEngineCatalogRuleDescriptor defaultRule = rules.Single(x => x.Code == "CATALOG_TEST_ORDER_DEFAULT");
            defaultRule.Order.Should().Be(0);
            defaultRule.HookPoint.Should().Be("BeforeRule");
            defaultRule.RuleType.Should().Be("Validation");
            defaultRule.DependsOn.Should().BeEmpty();
            defaultRule.IsEnabled.Should().BeTrue();

            // Private ctor instantiated via Activator fallback
            MUiEngineCatalogRuleDescriptor privateCtor = rules.Single(x => x.Code == "CATALOG_TEST_PRIVATE_CTOR");
            privateCtor.Order.Should().Be(3);

            // Uninstantiable rule falls back to Type.Name and default metadata
            MUiEngineCatalogRuleDescriptor uninstantiable = rules.Single(x => x.Code == nameof(CatalogTestUninstantiableRule));
            uninstantiable.Order.Should().Be(0);
            uninstantiable.HookPoint.Should().Be("BeforeRule");
            uninstantiable.RuleType.Should().Be("Validation");
            uninstantiable.DependsOn.Should().BeEmpty();

            // Source resolution across GeneratedCodeAttribute and all namespace markers
            rules.Single(x => x.Code == "CATALOG_TEST_GEN_ATTR").Source.Should().Be("rulegen");
            rules.Single(x => x.Code == "CATALOG_TEST_NS_GENERATED").Source.Should().Be("rulegen");
            rules.Single(x => x.Code == "CATALOG_TEST_NS_RULEGEN").Source.Should().Be("rulegen");
            rules.Single(x => x.Code == "CATALOG_TEST_NS_DECISIONTABLE").Source.Should().Be("runtime-json");
            rules.Single(x => x.Code == "CATALOG_TEST_NS_RUNTIME").Source.Should().Be("runtime-json");
            rules.Single(x => x.Code == "CATALOG_TEST_NS_RULESETS").Source.Should().Be("runtime-json");

            // Also test null CurrentValue and unknown tenant / null tenant branches of ResolveIsEnabled
            IOptionsMonitor<RuntimeRuleOptions> nullValMonitor = Substitute.For<IOptionsMonitor<RuntimeRuleOptions>>();
            nullValMonitor.CurrentValue.Returns((RuntimeRuleOptions?)null!);
            CatalogScanService nullValSut = CreateSut(optionsMonitor: nullValMonitor, contextAccessor: ctxAccessor);
            (await nullValSut.ScanRulesAsync()).Single(x => x.Code == "CATALOG_TEST_ORDER_1").IsEnabled.Should().BeTrue();

            ISystemExecutionContext otherTenantCtx = Substitute.For<ISystemExecutionContext>();
            otherTenantCtx.TenantId.Returns("tenant-unlisted");
            ctxAccessor.Get().Returns(otherTenantCtx);
            (await sut.ScanRulesAsync()).Single(x => x.Code == "CATALOG_TEST_ORDER_BASE").IsEnabled.Should().BeTrue();

            ISystemExecutionContext blankTenantCtx = Substitute.For<ISystemExecutionContext>();
            blankTenantCtx.TenantId.Returns("   ");
            ctxAccessor.Get().Returns(blankTenantCtx);
            (await sut.ScanRulesAsync()).Single(x => x.Code == "CATALOG_TEST_ORDER_BASE").IsEnabled.Should().BeTrue();
        }

        [Fact]
        public async Task BuildBindingsAndGraphAsync_CoversExplicitConventionWorkflowsDuplicatesAndDependencies()
        {
            ApiDescription explicitCheckout = CreateControllerApi(
                typeof(ComprehensiveApiController),
                nameof(ComprehensiveApiController.Checkout),
                "POST",
                "api/v1/checkout");

            // Duplicate endpoint (same route & method) to exercise duplicate edge guard & grouping
            ApiDescription explicitCheckoutDup = CreateControllerApi(
                typeof(ComprehensiveApiController),
                nameof(ComprehensiveApiController.Checkout),
                "POST",
                "api/v1/checkout");

            // Explicit BindRuleContext with blank WorkflowName on rulesets route -> workflow = "runtime-ruleset"
            ApiDescription rulesetsApi = CreateControllerApi(
                typeof(ComprehensiveApiController),
                nameof(ComprehensiveApiController.RunRuleset),
                "POST",
                "api/v1/rule-engine/rulesets/execute");

            // Explicit BindRuleContext for context with no rules
            ApiDescription noRulesApi = CreateControllerApi(
                typeof(ComprehensiveApiController),
                nameof(ComprehensiveApiController.NoRulesEndpoint),
                "GET",
                "api/v1/no-rules");

            // Convention matching: matches both OrderContext ("order") and OrderCheckoutContext ("ordercheckout") -> picks longer token
            ApiDescription conventionLongest = CreateControllerApi(
                typeof(ComprehensiveApiController),
                nameof(ComprehensiveApiController.AnonymousAction),
                "POST",
                "api/v1/ordercheckout/submit");

            // Convention matching: non-"Context" suffix (BillingPayload) + decision-table workflow
            ApiDescription decisionTableApi = CreateControllerApi(
                typeof(ComprehensiveApiController),
                nameof(ComprehensiveApiController.AnonymousAction),
                "POST",
                "api/v1/decision-table/billingpayload/eval");

            // Workflow name conventions: nrules, cep, and unmatched route (null workflow & null context)
            ApiDescription nrulesApi = CreateControllerApi(
                typeof(ComprehensiveApiController),
                nameof(ComprehensiveApiController.AnonymousAction),
                "POST",
                "api/v1/rule-engine/nrules/run");

            ApiDescription cepApi = CreateControllerApi(
                typeof(ComprehensiveApiController),
                nameof(ComprehensiveApiController.AnonymousAction),
                "POST",
                "api/v1/rule-engine/cep/evaluate");

            ApiDescription plainApi = CreateControllerApi(
                typeof(ComprehensiveApiController),
                nameof(ComprehensiveApiController.AnonymousAction),
                "GET",
                "api/v1/healthz");

            CatalogScanService sut = CreateSut(
                explicitCheckout,
                explicitCheckoutDup,
                rulesetsApi,
                noRulesApi,
                conventionLongest,
                decisionTableApi,
                nrulesApi,
                cepApi,
                plainApi);

            IReadOnlyList<MUiEngineCatalogBinding> bindings = await sut.BuildBindingsAsync();

            MUiEngineCatalogBinding checkoutBinding = bindings.First(x => x.EndpointRoute == "/api/v1/checkout");
            checkoutBinding.ContextType.Should().Be(typeof(OrderCheckoutContext).FullName);
            checkoutBinding.WorkflowName.Should().Be("checkout-flow");
            checkoutBinding.Rules.Select(r => r.Code).Should().Contain(["CATALOG_TEST_ORDER_BASE", "CATALOG_TEST_ORDER_1"]);

            MUiEngineCatalogBinding rulesetBinding = bindings.Single(x => x.EndpointRoute == "/api/v1/rule-engine/rulesets/execute");
            rulesetBinding.ContextType.Should().Be(typeof(OrderCheckoutContext).FullName);
            rulesetBinding.WorkflowName.Should().Be("runtime-ruleset");

            MUiEngineCatalogBinding noRulesBinding = bindings.Single(x => x.EndpointRoute == "/api/v1/no-rules");
            noRulesBinding.ContextType.Should().Be(typeof(NoRulesAtAllContext).FullName);
            noRulesBinding.Rules.Should().BeEmpty();

            MUiEngineCatalogBinding longestBinding = bindings.Single(x => x.EndpointRoute == "/api/v1/ordercheckout/submit");
            longestBinding.ContextType.Should().Be(typeof(OrderCheckoutContext).FullName);

            MUiEngineCatalogBinding dtBinding = bindings.Single(x => x.EndpointRoute == "/api/v1/decision-table/billingpayload/eval");
            dtBinding.ContextType.Should().Be(typeof(BillingPayload).FullName);
            dtBinding.WorkflowName.Should().Be("decision-table");

            bindings.Single(x => x.EndpointRoute == "/api/v1/rule-engine/nrules/run").WorkflowName.Should().Be("nrules");
            bindings.Single(x => x.EndpointRoute == "/api/v1/rule-engine/cep/evaluate").WorkflowName.Should().Be("cep");

            MUiEngineCatalogBinding healthBinding = bindings.Single(x => x.EndpointRoute == "/api/v1/healthz");
            healthBinding.ContextType.Should().BeNull();
            healthBinding.WorkflowName.Should().BeNull();
            healthBinding.Rules.Should().BeEmpty();

            // BuildGraphAsync
            MUiEngineCatalogGraph graph = await sut.BuildGraphAsync();

            graph.Nodes.Should().Contain(n => n.Id == "endpoint:POST:/api/v1/checkout" && n.Type == "endpoint");
            graph.Nodes.Should().Contain(n => n.Id == "rule:catalog_test_order_1" && n.Type == "rule");
            graph.Nodes.Should().Contain(n => n.Id == "rule:catalog_test_order_base" && n.Type == "rule");
            // Unbound rule added in second pass
            graph.Nodes.Should().Contain(n => n.Id == $"rule:{nameof(CatalogTestUninstantiableRule).ToLowerInvariant()}" && n.Type == "rule");

            // Triggers, part-of, and depends-on edges present and deduplicated
            graph.Edges.Count(e =>
                e.From == "endpoint:POST:/api/v1/checkout" &&
                e.To == "rule:catalog_test_order_1" &&
                e.EdgeType == "triggers").Should().Be(1);
            graph.Edges.Should().Contain(e =>
                e.From == "rule:catalog_test_order_1" &&
                e.To == "endpoint:POST:/api/v1/checkout" &&
                e.EdgeType == "part-of");
            graph.Edges.Should().Contain(e =>
                e.From == "rule:catalog_test_order_base" &&
                e.To == "rule:catalog_test_order_1" &&
                e.EdgeType == "depends-on");
            graph.Edges.Should().NotContain(e => e.From == "rule:unknown_dep_xyz");
        }

        private static CatalogScanService CreateSut(
            IOptionsMonitor<RuntimeRuleOptions>? optionsMonitor = null,
            ISystemExecutionContextAccessor? contextAccessor = null,
            params ApiDescription[] apis)
        {
            IApiDescriptionGroupCollectionProvider provider = Substitute.For<IApiDescriptionGroupCollectionProvider>();
            ApiDescriptionGroup group = new("v1", apis);
            provider.ApiDescriptionGroups.Returns(new ApiDescriptionGroupCollection([group], version: 1));

            IServiceProvider services = new ServiceCollection().BuildServiceProvider();
            IMLog<CatalogScanService> logger = Substitute.For<IMLog<CatalogScanService>>();

            return new CatalogScanService(provider, services, logger, optionsMonitor, contextAccessor);
        }

        private static CatalogScanService CreateSut(params ApiDescription[] apis)
        {
            return CreateSut(optionsMonitor: null, contextAccessor: null, apis);
        }

        private static ApiDescription CreateControllerApi(
            Type controllerType,
            string methodName,
            string? httpMethod,
            string? relativePath,
            string? overrideControllerName = null)
        {
            MethodInfo methodInfo = controllerType.GetMethod(methodName, BindingFlags.Public | BindingFlags.Instance)
                ?? throw new InvalidOperationException($"Method '{methodName}' not found on '{controllerType.Name}'.");

            string controllerShortName = overrideControllerName ?? (
                controllerType.Name.EndsWith("Controller", StringComparison.Ordinal)
                    ? controllerType.Name[..^"Controller".Length]
                    : controllerType.Name);

            List<object> metadata =
            [
                .. controllerType.GetCustomAttributes(inherit: true),
                .. methodInfo.GetCustomAttributes(inherit: true)
            ];

            ControllerActionDescriptor actionDescriptor = new()
            {
                ControllerName = controllerShortName,
                ActionName = methodName,
                ControllerTypeInfo = controllerType.GetTypeInfo(),
                MethodInfo = methodInfo,
                EndpointMetadata = metadata,
                RouteValues = new Dictionary<string, string?>
                {
                    ["controller"] = controllerShortName,
                    ["action"] = methodName
                }
            };

            return new ApiDescription
            {
                HttpMethod = httpMethod,
                RelativePath = relativePath,
                ActionDescriptor = actionDescriptor
            };
        }
    }
}

namespace Muonroi.UiEngine.Catalog.Tests.Generated
{
    public sealed class CatalogTestGeneratedNamespaceRule : IRule<OrderContext>
    {
        public string Code => "CATALOG_TEST_NS_GENERATED";
    }
}

namespace Muonroi.UiEngine.Catalog.Tests.RuleGen
{
    public sealed class CatalogTestRuleGenNamespaceRule : IRule<OrderContext>
    {
        public string Code => "CATALOG_TEST_NS_RULEGEN";
    }
}

namespace Muonroi.UiEngine.Catalog.Tests.DecisionTable
{
    public sealed class CatalogTestDecisionTableNamespaceRule : IRule<OrderContext>
    {
        public string Code => "CATALOG_TEST_NS_DECISIONTABLE";
    }
}

namespace Muonroi.UiEngine.Catalog.Tests.Runtime
{
    public sealed class CatalogTestRuntimeNamespaceRule : IRule<OrderContext>
    {
        public string Code => "CATALOG_TEST_NS_RUNTIME";
    }
}

namespace Muonroi.UiEngine.Catalog.Tests.Rulesets
{
    public sealed class CatalogTestRulesetsNamespaceRule : IRule<OrderContext>
    {
        public string Code => "CATALOG_TEST_NS_RULESETS";
    }
}
