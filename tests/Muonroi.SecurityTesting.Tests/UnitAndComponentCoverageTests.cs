using System.Collections;
using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Logging;
using Muonroi.Core.Abstractions.Exceptions;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.Logging.Abstractions;
using Muonroi.SecurityTesting.Hosting;
using Muonroi.SecurityTesting.Internal;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Reporting;
using Muonroi.SecurityTesting.Runtime;
using Muonroi.SecurityTesting.Sandbox;
using Muonroi.SecurityTesting.Scanner;
using Muonroi.SecurityTesting.StaticAudit;
using Muonroi.SecurityTesting.Tests.Fixtures;
using NSubstitute;

namespace Muonroi.SecurityTesting.Tests;

public sealed class UnitAndComponentCoverageTests
{
    [Fact]
    public void FallbackNullMLog_And_RegisteredHostServiceCatalog_Exercise_All_Members()
    {
        FallbackNullMLog<string> logger = FallbackNullMLog<string>.Instance;

        logger.IsEnabled(LogLevel.Information).Should().BeFalse();
        using (IDisposable? scope = logger.BeginScope("scope-state"))
        {
            scope.Should().NotBeNull();
        }

        using (IMLogContextScope propScope = logger.BeginProperty("key", "value"))
        {
            propScope.Should().NotBeNull();
        }

        logger.Log(LogLevel.Warning, new EventId(1, "Test"), "state", null, static (s, _) => s);
        logger.Info("info {Arg}", 1);
        logger.Warn("warn {Arg}", 2);
        logger.Error(new InvalidOperationException("boom"), "error {Arg}", 3);
        logger.Debug("debug {Arg}", 4);
        logger.InfoTrace("trace {Arg}", 5);
        logger.InfoContext("ctx", request: new { a = 1 }, result: new { b = 2 });
        logger.ErrorContext(new InvalidOperationException("err"), "err-ctx", request: new { a = 1 });
        logger.Audit("Create", "Order", "123", isSuccess: true, previousStatus: "New", newStatus: "Paid", extraData: new { x = 1 });

        RegisteredHostServiceCatalog catalog = new();
        catalog.DbContextTypes.Should().BeEmpty();
        catalog.HasDiagnosticsPipelineBehavior.Should().BeFalse();
        catalog.HasRealTraceSessionStore.Should().BeFalse();
    }

    [Fact]
    public async Task OutboundSandboxSpies_Exercise_All_Operations_And_Reset()
    {
        // ThreadSafeSandboxList<T>
        ThreadSafeSandboxList<string> list = new();
        list.Add("first");
        list.Add("second");
        list.Count.Should().Be(2);
        list[0].Should().Be("first");
        list[1].Should().Be("second");

        List<string> genericItems = [];
        foreach (string item in list)
        {
            genericItems.Add(item);
        }

        genericItems.Should().Equal("first", "second");

        IEnumerator nonGenericEnum = ((IEnumerable)list).GetEnumerator();
        nonGenericEnum.MoveNext().Should().BeTrue();
        nonGenericEnum.Current.Should().Be("first");

        list.Clear();
        list.Count.Should().Be(0);

        // SandboxOutboundHttpSpy & Handler (including null RequestUri fallback)
        SandboxOutboundHttpSpy httpSpy = new();
        SandboxOutboundHttpInterceptingHandler handler = new(httpSpy);
        using HttpMessageInvoker invoker = new(handler);

        using HttpRequestMessage nullUriReq = new(HttpMethod.Post, (Uri?)null);
        using HttpResponseMessage blockedResp = await invoker.SendAsync(nullUriReq, CancellationToken.None);
        blockedResp.StatusCode.Should().Be(HttpStatusCode.BadGateway);

        httpSpy.AttemptedUris.Should().ContainSingle(u => u.Host == "unknown.sandbox.invalid");
        httpSpy.AttemptedRequests.Should().ContainSingle();
        SandboxOutboundHttpRequestRecord httpRec = httpSpy.AttemptedRequests[0];
        httpRec.HttpMethod.Should().Be("POST");
        httpRec.RequestUri.Host.Should().Be("unknown.sandbox.invalid");
        httpRec.InterceptedAtUtc.Should().BeCloseTo(DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1));

        httpSpy.Reset();
        httpSpy.AttemptedUris.Should().BeEmpty();
        httpSpy.AttemptedRequests.Should().BeEmpty();

        // SandboxHttpMessageHandlerBuilderFilter
        SandboxHttpMessageHandlerBuilderFilter filter = new(httpSpy);
        bool nextCalled = false;
        TestHttpMessageHandlerBuilder builder = new();
        Action<HttpMessageHandlerBuilder> configured = filter.Configure(_ => nextCalled = true);
        configured(builder);
        nextCalled.Should().BeTrue();
        builder.AdditionalHandlers.Should().ContainSingle().Which.Should().BeOfType<SandboxOutboundHttpInterceptingHandler>();

        // SandboxMessageRouterSpy & SandboxMessageRouterSpy<TMessage>
        SandboxMessageRouterSpy msgRecorder = new();
        SandboxMessageRouterSpy<OrderCreatedTestMessage> msgSpy = new(msgRecorder);
        msgSpy.Order.Should().Be(0);
        msgSpy.Code.Should().Be("Muonroi.SecurityTesting.SandboxMessageRouterSpy");

        await msgSpy.RouteAsync(new OrderCreatedTestMessage("C1", 10m), new TestRoutingContext());
        msgRecorder.RoutedMessages.Should().ContainSingle();
        SandboxRoutedMessageRecord msgRec = msgRecorder.RoutedMessages[0];
        msgRec.MessageTypeName.Should().Contain(nameof(OrderCreatedTestMessage));
        msgRec.Message.Should().BeOfType<OrderCreatedTestMessage>();
        msgRec.TenantId.Should().Be("tenant-alpha");
        msgRec.CorrelationId.Should().Be("corr-security-test-001");
        msgRec.RoutedAtUtc.Should().BeCloseTo(DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1));

        msgRecorder.Reset();
        msgRecorder.RoutedMessages.Should().BeEmpty();

        // SandboxBackgroundJobSpy: Enqueue, Schedule, AddOrUpdateRecurring, RemoveRecurring, Reset
        SandboxBackgroundJobSpy jobSpy = new();
        string enqId = jobSpy.Enqueue<ITestNotificationJob>(j => j.SendReceiptAsync("A"));
        DateTimeOffset enqueueAt = DateTimeOffset.UtcNow.AddMinutes(5);
        string schedId = jobSpy.Schedule<ITestNotificationJob>(j => j.SendReceiptAsync("B"), enqueueAt);
        jobSpy.AddOrUpdateRecurring<ITestNotificationJob>("daily-report", j => j.SendReceiptAsync("C"), "0 0 * * *");
        jobSpy.RemoveRecurring("daily-report");

        enqId.Should().Be("sandbox-job-1");
        schedId.Should().Be("sandbox-job-2");
        jobSpy.ScheduledJobs.Should().HaveCount(4);

        SandboxScheduledJobRecord schedRec = jobSpy.ScheduledJobs[1];
        schedRec.Operation.Should().Be("Schedule");
        schedRec.JobTypeName.Should().Contain(nameof(ITestNotificationJob));
        schedRec.ExpressionSummary.Should().Contain("SendReceiptAsync");
        schedRec.ScheduledForUtc.Should().Be(enqueueAt);
        schedRec.CronExpression.Should().BeNull();
        schedRec.RecordedAtUtc.Should().BeCloseTo(DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1));

        SandboxScheduledJobRecord recJob = jobSpy.ScheduledJobs[2];
        recJob.Operation.Should().Be("AddOrUpdateRecurring");
        recJob.CronExpression.Should().Be("0 0 * * *");

        SandboxScheduledJobRecord remJob = jobSpy.ScheduledJobs[3];
        remJob.Operation.Should().Be("RemoveRecurring");
        remJob.JobId.Should().Be("daily-report");

        jobSpy.Reset();
        jobSpy.ScheduledJobs.Should().BeEmpty();
    }

    [Fact]
    public async Task SarifReportWriter_Covers_All_Location_Combinations_Severities_And_FileExport()
    {
        IMLog<SarifReportWriter> mockLogger = Substitute.For<IMLog<SarifReportWriter>>();
        SarifReportWriter writer = new(mockLogger);

        MSecurityAuditReport report = new()
        {
            Graph = new MApiSecurityGraph { ApplicationName = "SarifEdgeApp" },
            Findings =
            [
                // Type only (LocationMember == null) + Medium -> warning
                new MSecurityFinding
                {
                    RuleId = MSecurityRuleIds.MSEC004,
                    Severity = MSecuritySeverity.Medium,
                    EndpointId = "HOST",
                    LocationType = "SarifEdgeApp.Startup",
                    LocationMember = null,
                    Message = "Type-only location"
                },
                // Member only (LocationType == null) + Low -> warning
                new MSecurityFinding
                {
                    RuleId = MSecurityRuleIds.MSEC003,
                    Severity = MSecuritySeverity.Low,
                    EndpointId = "GET /api/x",
                    LocationType = null,
                    LocationMember = "pageSize",
                    Message = "Member-only location"
                },
                // Neither type, member, nor endpoint + Info -> note
                new MSecurityFinding
                {
                    RuleId = MSecurityRuleIds.MSEC004,
                    Severity = MSecuritySeverity.Info,
                    EndpointId = "",
                    LocationType = null,
                    LocationMember = null,
                    Message = "Informational note with no locations"
                }
            ]
        };

        string json = writer.Serialize(report);
        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement results = doc.RootElement.GetProperty("runs")[0].GetProperty("results");
        results.GetArrayLength().Should().Be(3);

        // Type-only location
        JsonElement loc0 = results[0].GetProperty("locations")[0].GetProperty("logicalLocations")[0];
        loc0.GetProperty("kind").GetString().Should().Be("type");
        loc0.GetProperty("name").GetString().Should().Be("SarifEdgeApp.Startup");
        results[0].GetProperty("level").GetString().Should().Be("warning");

        // Member-only location
        JsonElement loc1 = results[1].GetProperty("locations")[0].GetProperty("logicalLocations")[0];
        loc1.GetProperty("kind").GetString().Should().Be("member");
        loc1.GetProperty("name").GetString().Should().Be("pageSize");
        results[1].GetProperty("level").GetString().Should().Be("warning");

        // No locations + Info -> note
        results[2].GetProperty("locations").GetArrayLength().Should().Be(0);
        results[2].GetProperty("level").GetString().Should().Be("note");

        // WriteToFileAsync creates nested directory & logs
        string tempDir = Path.Combine(Path.GetTempPath(), "muonroi-sarif-test-" + Guid.NewGuid().ToString("N"));
        string outPath = Path.Combine(tempDir, "nested", "report.sarif.json");
        try
        {
            await writer.WriteToFileAsync(report, outPath);
            File.Exists(outPath).Should().BeTrue();
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task SecurityBaselineStore_Covers_SyncLoad_MalformedJson_NullBaseline_And_ValidationErrors()
    {
        IMLog<SecurityBaselineStore> mockLogger = Substitute.For<IMLog<SecurityBaselineStore>>();
        SecurityBaselineStore store = new(mockLogger);

        // ApplyBaseline with null baseline returns cleanly
        MSecurityFinding f1 = new()
        {
            RuleId = MSecurityRuleIds.MSEC002,
            EndpointId = "POST /api/orders",
            LocationMember = null,
            IsRuntimeFinding = false
        };
        store.ApplyBaseline([f1], null);
        f1.IsSuppressedByBaseline.Should().BeFalse();

        // CreateDocument deduplicates identical findings and handles null LocationMember
        MSecurityFinding dup = new()
        {
            RuleId = MSecurityRuleIds.MSEC002,
            EndpointId = "POST /api/orders",
            LocationMember = null,
            IsRuntimeFinding = false
        };
        SecurityBaselineDocument created = store.CreateDocument([f1, dup], "Legacy debt");
        created.Entries.Should().HaveCount(1);

        // Sync Load and SaveAsync roundtrip
        string tempDir = Path.Combine(Path.GetTempPath(), "muonroi-baseline-sync-" + Guid.NewGuid().ToString("N"));
        string filePath = Path.Combine(tempDir, "sub", "security-baseline.json");
        try
        {
            await store.SaveAsync(filePath, [f1], "Ticket SEC-1");
            SecurityBaselineDocument loadedSync = store.Load(filePath);
            loadedSync.Entries.Should().HaveCount(1);

            store.ApplyBaseline([f1], loadedSync);
            f1.IsSuppressedByBaseline.Should().BeTrue();

            // Missing file throws MConfigurationException
            Action missingLoad = () => store.Load(Path.Combine(tempDir, "does-not-exist.json"));
            missingLoad.Should().Throw<MConfigurationException>();
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }

        // Malformed JSON throws MConfigurationException
        Action malformed = () => store.ParseAndValidate("{ not valid json ");
        malformed.Should().Throw<MConfigurationException>();

        // Null JSON document throws MConfigurationException
        Action nullDoc = () => store.ParseAndValidate("null");
        nullDoc.Should().Throw<MConfigurationException>();

        // Missing ruleId throws MConfigurationException
        Action missingRule = () => store.ParseAndValidate("""{"version":"1.0","entries":[{"ruleId":"","endpointId":"HOST"}]}""");
        missingRule.Should().Throw<MConfigurationException>();

        // Missing endpointId throws MConfigurationException
        Action missingEndpoint = () => store.ParseAndValidate("""{"version":"1.0","entries":[{"ruleId":"MSEC004","endpointId":""}]}""");
        missingEndpoint.Should().Throw<MConfigurationException>();
    }

    [Fact]
    public void StaticPolicyAuditor_Covers_All_Remaining_Branch_Edges()
    {
        IMLog<StaticPolicyAuditor> mockLogger = Substitute.For<IMLog<StaticPolicyAuditor>>();
        StaticPolicyAuditor auditor = new(mockLogger);

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "EdgeAuditApp",
            Posture = new MApiRuntimePostureMetadata
            {
                EnvironmentName = "Production",
                SwaggerExposedPublicly = false,
                DeepTraceHeaderAllowedInNonDevelopment = false,
                RequireTenantClaimForAuthenticatedUser = true
            },
            Endpoints =
            [
                // 1. BindsEntityDirectly with null RequestBodyTypeName AND ExposesSensitiveEntityDirectly with ActionMethodName != null and ResponseTypeName == null
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/both-entity",
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true },
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "POST",
                        RouteTemplate = "/api/both-entity",
                        ControllerTypeName = "EdgeAuditApp.BothController",
                        ActionMethodName = "SaveBoth",
                        RequestBodyTypeName = null,
                        ResponseTypeName = null,
                        BindsEntityDirectly = true,
                        ExposesSensitiveEntityDirectly = true
                    },
                    ValidationAndStorage = new MValidationAndStorageMetadata
                    {
                        SensitivePropertyNames = ["SecretToken"],
                        FieldConstraints =
                        [
                            // Nested dot path with unbounded MaxLength AND missing NotNull/NotEmpty against NOT NULL string DB col
                            new MFieldConstraintDescriptor
                            {
                                FieldPath = "Nested.CustomerName",
                                TypeName = typeof(string).FullName!,
                                MaxLength = null,
                                IsNotNull = false,
                                IsNotEmpty = false,
                                MinLength = null
                            }
                        ],
                        DbColumnConstraints =
                        [
                            new MDbColumnConstraintDescriptor
                            {
                                PropertyName = "CustomerName",
                                ColumnName = "CustomerName",
                                IsNullable = false,
                                IsPrimaryKey = false,
                                MaxLength = 40
                            }
                        ]
                    }
                },
                // 2. Pagination edge cases: GreaterThan (not GreaterThanOrEqual) + LessThan (not LessThanOrEqual), and pageSize with lower bound only
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/paging-edges",
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true },
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/paging-edges",
                        ControllerTypeName = "EdgeAuditApp.PagingController",
                        Parameters =
                        [
                            new MApiParameterDescriptor
                            {
                                Name = "limit",
                                Source = "Query",
                                TypeName = typeof(int).FullName!,
                                IsPaginationParameter = true
                            },
                            new MApiParameterDescriptor
                            {
                                Name = "take",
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
                                FieldPath = "limit",
                                TypeName = typeof(int).FullName!,
                                GreaterThan = 0m,
                                LessThan = 100m
                            },
                            new MFieldConstraintDescriptor
                            {
                                FieldPath = "take",
                                TypeName = typeof(int).FullName!,
                                GreaterThan = 0m
                                // Missing upper bound -> should trigger MSEC003
                            }
                        ]
                    }
                }
            ]
        };

        IReadOnlyList<MSecurityFinding> findings = auditor.Audit(graph);

        findings.Should().Contain(f => f.RuleId == MSecurityRuleIds.MSEC002 && f.Message.Contains("'MEntity'"));
        findings.Should().Contain(f => f.RuleId == MSecurityRuleIds.MSEC002 && f.LocationMember == "SaveBoth:Response");
        findings.Should().Contain(f => f.RuleId == MSecurityRuleIds.MSEC003 && f.Message.Contains("unbounded"));
        findings.Should().Contain(f => f.RuleId == MSecurityRuleIds.MSEC003 && f.Message.Contains("NOT NULL"));
        findings.Should().NotContain(f => f.RuleId == MSecurityRuleIds.MSEC003 && f.LocationMember == "limit");
        findings.Should().Contain(f => f.RuleId == MSecurityRuleIds.MSEC003 && f.LocationMember == "take");
    }

    [Fact]
    public async Task ValidationCoverageRunner_Covers_Cancellation_Headers_PayloadTruncation_And_NullOptions()
    {
        IMLog<ValidationCoverageRunner> mockLogger = Substitute.For<IMLog<ValidationCoverageRunner>>();
        ValidationCoverageRunner runner = new(new FluentValidationBoundaryExtractor(), mockLogger);

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "RunnerTestApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/items",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "POST",
                        RouteTemplate = "/api/items",
                        ControllerTypeName = "ItemsController",
                        RequestBodyTypeName = "CreateItemDto"
                    },
                    ValidationAndStorage = new MValidationAndStorageMetadata
                    {
                        FieldConstraints =
                        [
                            new MFieldConstraintDescriptor
                            {
                                FieldPath = "Code",
                                TypeName = typeof(string).FullName!,
                                IsNotNull = true,
                                IsNotEmpty = true,
                                MaxLength = 300
                            }
                        ]
                    }
                }
            ]
        };

        // 1. Returning 500 with empty body on first call, long body (> 400 chars) on second call, plus DefaultHeaders (existing + new)
        int callNum = 0;
        StubSecurityHostContext hostWith500 = new(() =>
        {
            HttpClient client = new(new DelegateHttpMessageHandler((req, _) =>
            {
                req.Headers.Contains("X-Custom").Should().BeTrue();
                callNum++;
                string body = callNum == 1 ? "" : new string('E', 500);
                HttpResponseMessage resp = new(HttpStatusCode.InternalServerError)
                {
                    Content = new StringContent(body, Encoding.UTF8, "text/plain")
                };
                return Task.FromResult(resp);
            }))
            {
                BaseAddress = new Uri("http://localhost")
            };
            client.DefaultRequestHeaders.TryAddWithoutValidation("X-Existing", "original");
            return client;
        });

        MuonroiSecurityTestOptions opts = new()
        {
            MaxBoundaryMutationsPerEndpoint = 5,
            DefaultHeaders = new Dictionary<string, string>
            {
                ["X-Existing"] = "override-ignored",
                ["X-Custom"] = "val-1"
            }
        };

        ValidationCoverageRunResult res = await runner.RunAsync(hostWith500, graph, opts);
        res.UnhandledServerErrors.Should().BeGreaterThanOrEqualTo(2);
        res.Findings.Should().HaveCount(1); // deduplicated per EndpointId|TargetField
        res.Findings[0].Evidence.Should().Contain("Payload=");

        // 2. Null options and null DefaultHeaders path (returning 400 cleanly)
        StubSecurityHostContext hostWith400 = new(() => new HttpClient(new DelegateHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest))))
        {
            BaseAddress = new Uri("http://localhost")
        });

        ValidationCoverageRunResult okRes = await runner.RunAsync(hostWith400, graph, options: null);
        okRes.UnhandledServerErrors.Should().Be(0);
        okRes.Findings.Should().BeEmpty();

        // Also test options with null DefaultHeaders via reflection or explicit null assignment
        MuonroiSecurityTestOptions nullHeadersOpts = new() { DefaultHeaders = null! };
        ValidationCoverageRunResult nullHdrRes = await runner.RunAsync(hostWith400, graph, nullHeadersOpts);
        nullHdrRes.Findings.Should().BeEmpty();

        // 3. Cancellation during SendAsync rethrows OperationCanceledException
        using CancellationTokenSource cts = new();
        StubSecurityHostContext cancellingHost = new(() => new HttpClient(new DelegateHttpMessageHandler((_, ct) =>
        {
            cts.Cancel();
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }))
        {
            BaseAddress = new Uri("http://localhost")
        });

        Func<Task> cancelAct = () => runner.RunAsync(cancellingHost, graph, new MuonroiSecurityTestOptions(), cts.Token);
        await cancelAct.Should().ThrowAsync<OperationCanceledException>();

        // 4. Long JSON payload (> 240 chars) triggers Truncate on payloadPreview
        MApiSecurityGraph longPayloadGraph = new()
        {
            ApplicationName = "LongPayloadApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/long",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "POST",
                        RouteTemplate = "/api/long",
                        ControllerTypeName = "LongController",
                        RequestBodyTypeName = "LongDto"
                    },
                    ValidationAndStorage = new MValidationAndStorageMetadata
                    {
                        FieldConstraints =
                        [
                            new MFieldConstraintDescriptor
                            {
                                FieldPath = "BigText",
                                TypeName = typeof(string).FullName!,
                                MaxLength = 300
                            }
                        ]
                    }
                }
            ]
        };

        StubSecurityHostContext longBody500Host = new(() => new HttpClient(new DelegateHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)
            {
                Content = new StringContent(new string('Z', 500), Encoding.UTF8, "text/plain")
            })))
        {
            BaseAddress = new Uri("http://localhost")
        });

        ValidationCoverageRunResult longRes = await runner.RunAsync(longBody500Host, longPayloadGraph);
        longRes.Findings.Should().ContainSingle();
        longRes.Findings[0].Evidence.Should().Contain("...");
    }

    [Fact]
    public async Task SecurityAuditOrchestrator_Covers_ExplicitCtor_Baseline_OptionsFallback_And_DIExtension()
    {
        // DI extension with configure callback
        ServiceCollection sc = new();
        sc.AddMuonroiSecurityTesting(o =>
        {
            o.EnableBoundaryValidationRunner = false;
            o.MaxBoundaryMutationsPerEndpoint = 12;
        });
        using ServiceProvider sp = sc.BuildServiceProvider();
        sp.GetRequiredService<MuonroiSecurityTestOptions>().MaxBoundaryMutationsPerEndpoint.Should().Be(12);

        // Explicit constructor with all dependencies injected
        IApiAnatomyScanner mockScanner = Substitute.For<IApiAnatomyScanner>();
        MApiSecurityGraph fakeGraph = new()
        {
            ApplicationName = "OrchestratorTestApp",
            Posture = new MApiRuntimePostureMetadata
            {
                EnvironmentName = "Production",
                SwaggerExposedPublicly = true,
                DeepTraceHeaderAllowedInNonDevelopment = false,
                RequireTenantClaimForAuthenticatedUser = true
            },
            Endpoints = []
        };
        mockScanner.Scan(Arg.Any<IServiceProvider>()).Returns(fakeGraph);

        IMLog<SecurityAuditOrchestrator> mockLog = Substitute.For<IMLog<SecurityAuditOrchestrator>>();
        SecurityAuditOrchestrator orchestrator = new(
            scanner: mockScanner,
            staticAuditor: new StaticPolicyAuditor(),
            baselineStore: new SecurityBaselineStore(),
            validationRunner: new ValidationCoverageRunner(),
            sarifWriter: new SarifReportWriter(),
            logger: mockLog);

        // Prepare baseline file suppressing HOST SwaggerExposedPublicly
        string tempDir = Path.Combine(Path.GetTempPath(), "muonroi-orch-" + Guid.NewGuid().ToString("N"));
        string baselinePath = Path.Combine(tempDir, "security-baseline.json");
        try
        {
            SecurityBaselineStore baselineStore = new();
            await baselineStore.SaveAsync(
                baselinePath,
                [
                    new MSecurityFinding
                    {
                        RuleId = MSecurityRuleIds.MSEC004,
                        EndpointId = "HOST",
                        LocationMember = nameof(MApiRuntimePostureMetadata.SwaggerExposedPublicly)
                    }
                ],
                "Temporarily allowed in staging");

            StubSecurityHostContext hostNoDiOptions = new(() => new HttpClient(), new ServiceCollection().BuildServiceProvider());

            // 1. Run with BaselineFilePath and EnableEnterprisePluginIfRegistered = false
            MuonroiSecurityTestOptions runOpts = new()
            {
                BaselineFilePath = baselinePath,
                EnableBoundaryValidationRunner = false,
                EnableEnterprisePluginIfRegistered = false
            };
            MSecurityAuditReport reportWithBaseline = await orchestrator.RunAuditAsync(hostNoDiOptions, runOpts);
            reportWithBaseline.Findings.Should().ContainSingle(f => f.RuleId == MSecurityRuleIds.MSEC004 && f.IsSuppressedByBaseline);
            reportWithBaseline.HasBlockingFailures.Should().BeFalse();

            // 2. Run with options == null AND no MuonroiSecurityTestOptions in DI -> falls back to new MuonroiSecurityTestOptions()
            MSecurityAuditReport reportFallback = await orchestrator.RunAuditAsync(hostNoDiOptions, options: null);
            reportFallback.Findings.Should().ContainSingle(f => f.RuleId == MSecurityRuleIds.MSEC004 && !f.IsSuppressedByBaseline);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task MuonroiSecuritySuiteBase_Covers_DefaultOverrides_SyncDispose_And_MissingOrchestratorFallback()
    {
        // 1. Default virtual ConfigureSecurityOptions & ConfigureTestServices + synchronous Dispose()
        using (DefaultSuiteProbe syncSuite = new())
        {
            MSecurityAuditReport report = await syncSuite.ExecuteSecurityAuditAsync();
            report.Graph.Endpoints.Should().NotBeEmpty();
            // Double Dispose is safe
            syncSuite.Dispose();
        }

        // 2. Dispose() before Factory is accessed + DisposeAsync() before Factory is accessed
        DefaultSuiteProbe neverUsedSync = new();
        neverUsedSync.Dispose();

        DefaultSuiteProbe neverUsedAsync = new();
        await neverUsedAsync.DisposeAsync();
        await neverUsedAsync.DisposeAsync();

        // 3. ExecuteSecurityAuditAsync when SecurityAuditOrchestrator is NOT registered in DI -> fallback new SecurityAuditOrchestrator()
        await using NoOrchestratorSuiteProbe noOrchSuite = new();
        MSecurityAuditReport fallbackReport = await noOrchSuite.ExecuteSecurityAuditAsync();
        fallbackReport.Graph.Endpoints.Should().NotBeEmpty();
    }

    private sealed class DefaultSuiteProbe : MuonroiSecuritySuiteBase<EdgeCaseAndUnitCoverageTests.EdgeCaseAppStartup>
    {
    }

    private sealed class NoOrchestratorSuiteProbe : MuonroiSecuritySuiteBase<EdgeCaseAndUnitCoverageTests.EdgeCaseAppStartup>
    {
        protected override void ConfigureSecurityOptions(MuonroiSecurityTestOptions options)
        {
            options.EnableBoundaryValidationRunner = false;
        }

        protected override void ConfigureTestServices(IServiceCollection services)
        {
            services.RemoveAll<SecurityAuditOrchestrator>();
        }
    }

    private sealed class TestHttpMessageHandlerBuilder : HttpMessageHandlerBuilder
    {
        public override string? Name { get; set; } = "test";
        public override HttpMessageHandler PrimaryHandler { get; set; } = new HttpClientHandler();
        public override IList<DelegatingHandler> AdditionalHandlers { get; } = [];
        public override HttpMessageHandler Build() => PrimaryHandler;
    }

    private sealed class DelegateHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => handler(request, cancellationToken);
    }

    private sealed class StubSecurityHostContext(
        Func<HttpClient> clientFactory,
        IServiceProvider? services = null) : ISecurityTestHostContext
    {
        public IServiceProvider Services { get; } = services ?? new ServiceCollection().BuildServiceProvider();
        public IDictionary<string, object?> Properties { get; } = new Dictionary<string, object?>();
        public HttpClient CreateClient() => clientFactory();
    }
}
