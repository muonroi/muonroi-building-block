using System.ComponentModel.DataAnnotations;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Muonroi.AspNetCore.Attributes;
using Muonroi.Core.Abstractions.Exceptions;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Hosting;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Runtime;
using Muonroi.SecurityTesting.Scanner;
using Muonroi.SecurityTesting.StaticAudit;
using Muonroi.SecurityTesting.Tests.Fixtures;
using Muonroi.Tenancy.Abstractions;

namespace Muonroi.SecurityTesting.Tests;

public sealed class EdgeCaseAndUnitCoverageTests
{
    [Fact]
    public void FluentValidationBoundaryExtractor_Generates_OneAtATime_Mutations_And_Respects_Cap()
    {
        MApiSecurityEndpointNode endpoint = new()
        {
            EndpointId = "POST /api/v1/items/{id:guid}",
            Transport = new MApiTransportMetadata
            {
                HttpMethod = "POST",
                RouteTemplate = "/api/v1/items/{id:guid}",
                RequestBodyTypeName = typeof(CreateOrderDto).FullName,
                Parameters =
                [
                    new MApiParameterDescriptor
                    {
                        Name = "id",
                        Source = "Route",
                        TypeName = typeof(Guid).FullName!
                    },
                    new MApiParameterDescriptor
                    {
                        Name = "pageSize",
                        Source = "Query",
                        TypeName = typeof(int).FullName!,
                        IsOptional = true,
                        IsPaginationParameter = true
                    }
                ]
            },
            ValidationAndStorage = new MValidationAndStorageMetadata
            {
                FieldConstraints =
                [
                    new MFieldConstraintDescriptor
                    {
                        FieldPath = "CustomerCode",
                        TypeName = typeof(string).FullName!,
                        IsNotNull = true,
                        IsNotEmpty = true,
                        MinLength = 3,
                        MaxLength = 500
                    },
                    new MFieldConstraintDescriptor
                    {
                        FieldPath = "Amount",
                        TypeName = typeof(decimal).FullName!,
                        GreaterThan = 0m,
                        LessThan = 10000m
                    },
                    new MFieldConstraintDescriptor
                    {
                        FieldPath = "CorrelationRef",
                        TypeName = typeof(Guid).FullName!
                    }
                ],
                DbColumnConstraints =
                [
                    new MDbColumnConstraintDescriptor
                    {
                        PropertyName = "CustomerCode",
                        ColumnName = "CustomerCode",
                        IsNullable = false,
                        MaxLength = 50
                    }
                ]
            }
        };

        FluentValidationBoundaryExtractor extractor = new();
        JsonObject? baseline = extractor.BuildBaselinePayload(endpoint);
        baseline.Should().NotBeNull();
        baseline!["customerCode"]!.GetValue<string>().Length.Should().BeInRange(3, 50);
        baseline["amount"]!.GetValue<decimal>().Should().BeGreaterThan(0m).And.BeLessThan(10000m);

        IReadOnlyList<BoundaryMutationCase> allMutations = extractor.ExtractMutations(endpoint, maxMutationsPerEndpoint: 100);

        allMutations.Should().Contain(m => m.MutationKind == "NullRequiredField" && m.TargetField == "CustomerCode");
        allMutations.Should().Contain(m => m.MutationKind == "OmittedRequiredField" && m.TargetField == "CustomerCode");
        allMutations.Should().Contain(m => m.MutationKind == "EmptyString" && m.TargetField == "CustomerCode");
        allMutations.Should().Contain(m => m.MutationKind == "WhitespaceString" && m.TargetField == "CustomerCode");
        allMutations.Should().Contain(m => m.MutationKind == "BelowMinLength" && m.TargetField == "CustomerCode");
        allMutations.Should().Contain(m => m.MutationKind == "AboveMaxLength" && m.TargetField == "CustomerCode");
        allMutations.Should().Contain(m => m.MutationKind == "AboveDbColumnMaxLength" && m.TargetField == "CustomerCode");
        allMutations.Should().Contain(m => m.MutationKind == "ExactExclusiveLowerBound" && m.TargetField == "Amount");
        allMutations.Should().Contain(m => m.MutationKind == "ExactExclusiveUpperBound" && m.TargetField == "Amount");
        allMutations.Should().Contain(m => m.MutationKind == "TypeMismatchNumber" && m.TargetField == "Amount");
        allMutations.Should().Contain(m => m.MutationKind == "TypeMismatchGuid" && m.TargetField == "CorrelationRef");
        allMutations.Should().Contain(m => m.MutationKind == "NegativePagination" && m.RequestPathAndQuery.Contains("pageSize=-5"));

        // Verify 1-at-a-time guarantee: when CustomerCode is mutated, Amount stays valid (> 0)
        BoundaryMutationCase overDbCase = allMutations.Single(m =>
            m.MutationKind == "AboveDbColumnMaxLength" && m.TargetField == "CustomerCode");
        JsonObject mutatedJson = JsonNode.Parse(overDbCase.JsonPayload!)!.AsObject();
        mutatedJson["customerCode"]!.GetValue<string>().Length.Should().Be(51);
        mutatedJson["amount"]!.GetValue<decimal>().Should().BeGreaterThan(0m);

        // Verify MaxBoundaryMutationsPerEndpoint cap
        IReadOnlyList<BoundaryMutationCase> capped = extractor.ExtractMutations(endpoint, maxMutationsPerEndpoint: 5);
        capped.Should().HaveCount(5);
    }

    [Fact]
    public void StaticPolicyAuditor_Emits_All_MSEC004_Posture_Findings_And_Respects_Bounded_Pagination()
    {
        MApiSecurityGraph graph = new()
        {
            ApplicationName = "ProdGateway.Api",
            Posture = new MApiRuntimePostureMetadata
            {
                EnvironmentName = Environments.Production,
                SwaggerExposedPublicly = true,
                DeepTraceHeaderAllowedInNonDevelopment = true,
                RequireTenantClaimForAuthenticatedUser = false
            },
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/bounded-items",
                    EndpointAuth = new MEndpointAuthMetadata
                    {
                        HasPublicEndpointAttribute = true,
                        PublicEndpointReason = "Public catalog"
                    },
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/bounded-items",
                        Parameters =
                        [
                            new MApiParameterDescriptor
                            {
                                Name = "pageIndex",
                                Source = "Query",
                                TypeName = typeof(int).FullName!,
                                IsPaginationParameter = true
                            },
                            new MApiParameterDescriptor
                            {
                                Name = "pageSize",
                                Source = "Query",
                                TypeName = typeof(int).FullName!,
                                IsPaginationParameter = true
                            }
                        ]
                    },
                    ValidationAndStorage = new MValidationAndStorageMetadata
                    {
                        FieldConstraints =
                        [
                            new MFieldConstraintDescriptor
                            {
                                FieldPath = "pageIndex",
                                TypeName = typeof(int).FullName!,
                                GreaterThanOrEqual = 1m
                            },
                            new MFieldConstraintDescriptor
                            {
                                FieldPath = "pageSize",
                                TypeName = typeof(int).FullName!,
                                GreaterThanOrEqual = 1m,
                                LessThanOrEqual = 100m
                            }
                        ]
                    }
                }
            ]
        };

        StaticPolicyAuditor auditor = new();
        IReadOnlyList<MSecurityFinding> findings = auditor.Audit(graph);

        findings.Where(f => f.RuleId == MSecurityRuleIds.MSEC004).Should().HaveCount(3);
        findings.Should().AllSatisfy(f =>
        {
            f.OwaspApiCategory.Should().Be("API8:2023");
            f.OwaspTop10Category.Should().Be("A02:2025");
            f.CweId.Should().Be("CWE-16");
        });

        // Bounded pagination parameters do NOT trigger MSEC003
        findings.Should().NotContain(f => f.RuleId == MSecurityRuleIds.MSEC003);
    }

    [Fact]
    public void SecurityBaselineStore_Ignores_Expired_Suppressions()
    {
        SecurityBaselineStore store = new();
        MSecurityFinding finding = new()
        {
            RuleId = MSecurityRuleIds.MSEC004,
            Severity = MSecuritySeverity.Medium,
            EndpointId = "HOST",
            LocationMember = nameof(MApiRuntimePostureMetadata.SwaggerExposedPublicly),
            Message = "Swagger exposed",
            IsRuntimeFinding = false
        };

        SecurityBaselineDocument expiredDoc = new()
        {
            Entries =
            [
                new SecurityBaselineEntry
                {
                    RuleId = MSecurityRuleIds.MSEC004,
                    EndpointId = "HOST",
                    LocationMember = nameof(MApiRuntimePostureMetadata.SwaggerExposedPublicly),
                    Justification = "Expired waiver",
                    ExpiresAtUtc = DateTimeOffset.UtcNow.AddDays(-1)
                }
            ]
        };

        store.ApplyBaseline([finding], expiredDoc);
        finding.IsSuppressedByBaseline.Should().BeFalse();

        expiredDoc.Entries[0].ExpiresAtUtc = DateTimeOffset.UtcNow.AddDays(7);
        store.ApplyBaseline([finding], expiredDoc);
        finding.IsSuppressedByBaseline.Should().BeTrue();
    }

    [Fact]
    public async Task GenericCrudPermission_And_UnhandledException_In_TestServer_Are_Handled_Deterministically()
    {
        await using MuonroiSecurityWebAppFactory<EdgeCaseAppStartup> factory = new();
        SecurityAuditOrchestrator orchestrator = factory.Services.GetRequiredService<SecurityAuditOrchestrator>();

        MSecurityAuditReport report = await orchestrator.RunAuditAsync(factory);

        // GenericCrudPermission controller has Orders.View and Orders.Create permissions -> no MSEC001
        MApiSecurityEndpointNode crudGet = report.Graph.Endpoints.Single(e => e.EndpointId == "GET /api/crud-orders");
        crudGet.EndpointAuth.Permissions.Should().ContainSingle(p =>
            p.PermissionName == "Orders.View"
            && p.SourceAttribute == nameof(GenericCrudPermissionAttribute));
        report.Findings.Should().NotContain(f =>
            f.RuleId == MSecurityRuleIds.MSEC001 && f.EndpointId == "GET /api/crud-orders");

        // Unhandled InvalidOperationException bubbling out of TestServer on ?limit=-1 emits runtime MSEC003
        report.Findings.Should().Contain(f =>
            f.RuleId == MSecurityRuleIds.MSEC003
            && f.IsRuntimeFinding
            && f.Severity == MSecuritySeverity.High
            && f.EndpointId == "GET /api/unhandled-crash"
            && f.LocationMember == "limit");

        // Bounded pagination endpoint [Range(1, 50)] produces zero MSEC003 findings
        report.Findings.Should().NotContain(f => f.EndpointId == "GET /api/bounded-catalog");
    }

    [Fact]
    public void AssertZeroBlockingFindings_Throws_SecurityAuditFailedException_When_Unsuppressed_Findings_Exist()
    {
        MSecurityAuditReport cleanReport = new()
        {
            Findings =
            [
                new MSecurityFinding
                {
                    RuleId = MSecurityRuleIds.MSEC002,
                    EndpointId = "POST /api/legacy",
                    Message = "Suppressed legacy entity binding",
                    IsSuppressedByBaseline = true
                }
            ]
        };

        Action passAct = () => SuiteAssertionProbe.Verify(cleanReport);
        passAct.Should().NotThrow();

        MSecurityAuditReport failingReport = new()
        {
            Findings =
            [
                new MSecurityFinding
                {
                    RuleId = MSecurityRuleIds.MSEC001,
                    Severity = MSecuritySeverity.Critical,
                    EndpointId = "GET /api/open",
                    Message = "Unprotected endpoint",
                    IsSuppressedByBaseline = false
                }
            ]
        };

        Action failAct = () => SuiteAssertionProbe.Verify(failingReport);
        failAct.Should().Throw<SecurityAuditFailedException>()
            .Which.Message.Should().Contain("MSEC001");
    }

    private sealed class SuiteAssertionProbe : MuonroiSecuritySuiteBase<EdgeCaseAppStartup>
    {
        public static void Verify(MSecurityAuditReport report) => AssertZeroBlockingFindings(report);
    }

    [ApiController]
    [GenericCrudPermission(PermissionPrefix = "Orders")]
    [Route("api/crud-orders")]
    public sealed class GenericCrudPermController : ControllerBase
    {
        [HttpGet]
        public IActionResult List() => Ok(Array.Empty<object>());

        [HttpPost]
        public IActionResult Create() => Ok();
    }

    [ApiController]
    [MPublicEndpoint("Testing unhandled exception propagation")]
    [Route("api/unhandled-crash")]
    public sealed class UnhandledCrashController : ControllerBase
    {
        [HttpGet]
        public IActionResult CrashOnNegativeLimit([FromQuery] int limit = 10)
        {
            if (limit < 0)
            {
                throw new InvalidOperationException("Unhandled negative limit exception");
            }

            return Ok(new { limit });
        }
    }

    [ApiController]
    [MPublicEndpoint("Public bounded catalog")]
    [Route("api/bounded-catalog")]
    public sealed class BoundedCatalogController : ControllerBase
    {
        [HttpGet]
        public IActionResult Search(
            [FromQuery, Range(1, 1000)] int pageIndex = 1,
            [FromQuery, Range(1, 50)] int pageSize = 20)
        {
            if (!ModelState.IsValid)
            {
                return BadRequest(ModelState);
            }

            return Ok(new { pageIndex, pageSize });
        }
    }

    public sealed class EdgeCaseAppStartup
    {
        private static readonly Type[] Controllers =
        [
            typeof(GenericCrudPermController),
            typeof(UnhandledCrashController),
            typeof(BoundedCatalogController)
        ];

        public void ConfigureServices(IServiceCollection services)
        {
            IMvcBuilder mvc = services.AddControllers();
            mvc.ConfigureApplicationPartManager(apm =>
            {
                apm.ApplicationParts.Clear();
                apm.ApplicationParts.Add(new AssemblyPart(typeof(EdgeCaseAppStartup).Assembly));
                foreach (ControllerFeatureProvider existing in apm.FeatureProviders.OfType<ControllerFeatureProvider>().ToList())
                {
                    apm.FeatureProviders.Remove(existing);
                }

                apm.FeatureProviders.Add(new ExplicitControllerFeatureProvider(Controllers));
            });

            services.AddAuthorization();
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseAuthorization();
            app.UseEndpoints(endpoints => endpoints.MapControllers());
        }
    }
}
