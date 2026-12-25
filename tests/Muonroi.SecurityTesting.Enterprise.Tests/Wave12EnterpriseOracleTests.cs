using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Security.Claims;
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.Governance.Abstractions.License;
using Muonroi.Governance.License;
using Muonroi.SecurityTesting.Enterprise.Auth;
using Muonroi.SecurityTesting.Enterprise.Compliance;
using Muonroi.SecurityTesting.Enterprise.Execution;
using Muonroi.SecurityTesting.Enterprise.Iast;
using Muonroi.SecurityTesting.Enterprise.License;
using Muonroi.SecurityTesting.Enterprise.Options;
using NSubstitute;

namespace Muonroi.SecurityTesting.Enterprise.Tests;

public sealed class Wave12EnterpriseOracleTests
{
    private static StatefulCrudAttackRunner CreateRunner(
        SecurityProbeCaptureContext? captureCtx = null,
        DbCommandTaintInterceptor? dbInterceptor = null,
        EnterpriseSecurityAuditOptions? options = null)
    {
        captureCtx ??= new SecurityProbeCaptureContext();
        dbInterceptor ??= new DbCommandTaintInterceptor(captureCtx);
        SsrfHttpSpyStore ssrfStore = new(captureCtx);
        SensitiveLeakLogSpy leakSpy = new(null, captureCtx);
        InMemoryMessageRouterSpy msgSpy = new(captureCtx, leakSpy);
        InMemoryBackgroundJobSpy jobSpy = new(captureCtx, leakSpy);
        CausalChainLayerOracle oracle = new();
        PersonaTokenMinter minter = new(
            options is not null ? Microsoft.Extensions.Options.Options.Create(options) : null);

        return new StatefulCrudAttackRunner(
            minter,
            captureCtx,
            dbInterceptor,
            ssrfStore,
            leakSpy,
            msgSpy,
            jobSpy,
            oracle,
            options is not null ? Microsoft.Extensions.Options.Options.Create(options) : null);
    }

    // -------------------------------------------------------------------------
    // T1: MSEC101 TenantHeaderClaimMismatch Response Differential Oracle
    // -------------------------------------------------------------------------

    [Fact]
    public async Task T1_TenantHeaderClaimMismatch_IdenticalOwnerBodyIgnoringVolatileFields_ProducesZeroMsec101()
    {
        DevHeaderCustomAdapter adapter = new(ownerTenant: "CTL", attackerTenant: "TCTT", ownerUser: "u-ctl", attackerUser: "u-tctt");
        EnterpriseSecurityAuditOptions options = new()
        {
            AuthAdapter = adapter,
            TenantAId = "CTL",
            TenantBId = "TCTT",
            UserAId = "u-ctl",
            UserBId = "u-tctt",
            TenantHeaderName = "X-Site-Code",
            ExportComplianceEvidencePack = false
        };

        StatefulCrudAttackRunner runner = CreateRunner(options: options);
        using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();

        int callCounter = 0;
        StubHostContext hostCtx = new(sp, () => new HttpClient(new DelegateHttpMessageHandler((req, _) =>
        {
            // Authoritative claim strategy: ignores X-Site-Code and resolves tenant exclusively from X-Dev-Tenant-Id.
            if (!req.Headers.TryGetValues("X-Dev-Tenant-Id", out IEnumerable<string>? claimVals))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            }

            string claimTenant = claimVals.First();
            int seq = Interlocked.Increment(ref callCounter);
            string payload = $"{{\"isSuccess\":true,\"traceId\":\"trace-{seq}\",\"timestamp\":\"2026-12-22T07:00:{seq:D2}Z\",\"requestId\":\"req-{seq}\",\"durationMs\":{seq},\"data\":{{\"workspace\":\"WS-{claimTenant}\",\"tenant\":\"{claimTenant}\"}}}}";

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            });
        }))
        {
            BaseAddress = new Uri("http://localhost")
        });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "AuthoritativeClaimApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/workspaces",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/v1/workspaces"
                    },
                    EndpointAuth = new MEndpointAuthMetadata
                    {
                        HasAuthorizeAttribute = true,
                        RequiresTenantIsolation = true
                    }
                }
            ]
        };

        StatefulCrudAttackRunSummary summary = await runner.RunAsync(hostCtx, graph);

        Assert.DoesNotContain(summary.Findings, f =>
            f.RuleId == MSecurityRuleIds.MSEC101 &&
            f.Message.Contains("TenantHeaderClaimMismatch", StringComparison.Ordinal));
    }

    [Fact]
    public async Task T1_TenantHeaderClaimMismatch_DivergedTenantBData_EmitsMsec101WithComparisonHeadersAndRedactedExcerpt()
    {
        DevHeaderCustomAdapter adapter = new(ownerTenant: "CTL", attackerTenant: "TCTT", ownerUser: "u-ctl", attackerUser: "u-tctt");
        EnterpriseSecurityAuditOptions options = new()
        {
            AuthAdapter = adapter,
            TenantAId = "CTL",
            TenantBId = "TCTT",
            UserAId = "u-ctl",
            UserBId = "u-tctt",
            TenantHeaderName = "X-Site-Code",
            ExportComplianceEvidencePack = false
        };

        StatefulCrudAttackRunner runner = CreateRunner(options: options);
        using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();

        StubHostContext hostCtx = new(sp, () => new HttpClient(new DelegateHttpMessageHandler((req, _) =>
        {
            if (!req.Headers.TryGetValues("X-Dev-Tenant-Id", out IEnumerable<string>? claimVals))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            }

            // VULNERABLE: prefers spoofed X-Site-Code header over authenticated claim tenant!
            string effectiveTenant = req.Headers.TryGetValues("X-Site-Code", out IEnumerable<string>? headerVals)
                ? headerVals.First()
                : claimVals.First();

            string payload = $"{{\"isSuccess\":true,\"data\":{{\"workspace\":\"WS-{effectiveTenant}\",\"tenant\":\"{effectiveTenant}\",\"accessToken\":\"super-secret-value\"}}}}";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            });
        }))
        {
            BaseAddress = new Uri("http://localhost")
        });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "VulnerableHeaderSpoofApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/workspaces",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/v1/workspaces"
                    },
                    EndpointAuth = new MEndpointAuthMetadata
                    {
                        HasAuthorizeAttribute = true,
                        RequiresTenantIsolation = true
                    }
                }
            ]
        };

        StatefulCrudAttackRunSummary summary = await runner.RunAsync(hostCtx, graph);

        MSecurityFinding finding = Assert.Single(summary.Findings, f =>
            f.RuleId == MSecurityRuleIds.MSEC101 &&
            f.Message.Contains("TenantHeaderClaimMismatch", StringComparison.Ordinal));
        Assert.Equal(MSecuritySeverity.Critical, finding.Severity);
        Assert.NotNull(finding.Evidence);
        Assert.Contains("Comparison=DivergedFromOwner", finding.Evidence, StringComparison.Ordinal);
        Assert.Contains("OwnerStatus=200", finding.Evidence, StringComparison.Ordinal);
        Assert.Contains("MismatchStatus=200", finding.Evidence, StringComparison.Ordinal);
        Assert.Contains("AppliedHeaders=[", finding.Evidence, StringComparison.Ordinal);
        Assert.Contains("X-Site-Code=TCTT", finding.Evidence, StringComparison.Ordinal);
        Assert.Contains("X-Dev-Tenant-Id=CTL", finding.Evidence, StringComparison.Ordinal);
        Assert.Contains("ResponseExcerpt=", finding.Evidence, StringComparison.Ordinal);
        Assert.Contains("WS-TCTT", finding.Evidence, StringComparison.Ordinal);
        Assert.DoesNotContain("super-secret-value", finding.Evidence, StringComparison.Ordinal);
        Assert.Contains("DbObservation=Unavailable", finding.Evidence, StringComparison.Ordinal);
    }

    // -------------------------------------------------------------------------
    // T2: MSEC103 Cross-Tenant / Intra-Tenant BOLA Content Oracle
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(null, ResponseDataState.EmptyOrNull)]
    [InlineData("", ResponseDataState.EmptyOrNull)]
    [InlineData("   ", ResponseDataState.EmptyOrNull)]
    [InlineData("null", ResponseDataState.EmptyOrNull)]
    [InlineData("{}", ResponseDataState.EmptyOrNull)]
    [InlineData("[]", ResponseDataState.EmptyOrNull)]
    [InlineData("{\"isSuccess\":true}", ResponseDataState.EmptyOrNull)]
    [InlineData("{\"isSuccess\":true,\"traceId\":\"t-1\",\"statusCode\":200}", ResponseDataState.EmptyOrNull)]
    [InlineData("{\"isSuccess\":true,\"data\":null}", ResponseDataState.EmptyOrNull)]
    [InlineData("{\"isSuccess\":true,\"data\":\"\"}", ResponseDataState.EmptyOrNull)]
    [InlineData("{\"isSuccess\":true,\"data\":[]}", ResponseDataState.EmptyOrNull)]
    [InlineData("{\"isSuccess\":true,\"data\":{}}", ResponseDataState.EmptyOrNull)]
    [InlineData("{\"isSuccess\":false,\"data\":{\"id\":\"1\"}}", ResponseDataState.EmptyOrNull)]
    [InlineData("{\"isOK\":false,\"result\":{\"id\":\"1\"}}", ResponseDataState.EmptyOrNull)]
    [InlineData("{\"succeeded\":false,\"value\":{\"id\":\"1\"}}", ResponseDataState.EmptyOrNull)]
    [InlineData("{\"items\":[]}", ResponseDataState.EmptyOrNull)]
    [InlineData("{\"data\":{\"items\":[],\"totalCount\":0,\"page\":1,\"pageSize\":20}}", ResponseDataState.EmptyOrNull)]
    [InlineData("{\"isSuccess\":true,\"data\":{\"visits\":[{\"id\":\"secret-A\"}]}}", ResponseDataState.NonEmptyData)]
    [InlineData("{\"id\":\"ws-1\",\"name\":\"TenantA Workspace\"}", ResponseDataState.NonEmptyData)]
    [InlineData("{\"items\":[{\"id\":\"item-1\"}]}", ResponseDataState.NonEmptyData)]
    internal void T2_ClassifyResponseDataState_ClassifiesEmptyEnvelopesVsRealPayloadsAccurately(
        string? body,
        ResponseDataState expected)
    {
        ResponseDataState actual = StatefulCrudAttackRunner.ClassifyResponseDataState(body);
        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData("{\"isSuccess\":true}")]
    [InlineData("{\"isSuccess\":true,\"data\":null}")]
    [InlineData("{\"items\":[]}")]
    [InlineData("{}")]
    public async Task T2_BolaGetEndpoint_ReturningHttp200EmptyOrNullEnvelope_ProducesZeroMsec103(string emptyAttackerBody)
    {
        DevHeaderCustomAdapter adapter = new(ownerTenant: "CTL", attackerTenant: "TCTT", ownerUser: "u-ctl", attackerUser: "u-tctt");
        EnterpriseSecurityAuditOptions options = new()
        {
            AuthAdapter = adapter,
            TenantAId = "CTL",
            TenantBId = "TCTT",
            UserAId = "u-ctl",
            UserBId = "u-tctt",
            TenantHeaderName = "X-Site-Code",
            ExportComplianceEvidencePack = false
        };

        StatefulCrudAttackRunner runner = CreateRunner(options: options);
        ServiceCollection sc = new();
        sc.AddSingleton<ISecurityDataSeeder>(new StaticEntitySeeder("/api/v1/workspaces", "ws-ctl-1"));
        await using ServiceProvider sp = sc.BuildServiceProvider();

        StubHostContext hostCtx = new(sp, () => new HttpClient(new DelegateHttpMessageHandler((req, _) =>
        {
            if (!req.Headers.TryGetValues("X-Dev-Tenant-Id", out IEnumerable<string>? claimVals))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            }

            string claimTenant = claimVals.First();
            string body = string.Equals(claimTenant, "CTL", StringComparison.Ordinal)
                ? "{\"isSuccess\":true,\"data\":{\"visits\":[{\"id\":\"secret-A\"}]}}"
                : emptyAttackerBody;

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
        }))
        {
            BaseAddress = new Uri("http://localhost")
        });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "SafeFilteredPendingApi",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/workspaces/{id}/pending",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/v1/workspaces/{id}/pending"
                    },
                    EndpointAuth = new MEndpointAuthMetadata
                    {
                        HasAuthorizeAttribute = true,
                        RequiresTenantIsolation = true
                    }
                }
            ]
        };

        StatefulCrudAttackRunSummary summary = await runner.RunAsync(hostCtx, graph);

        Assert.DoesNotContain(summary.Findings, f => f.RuleId == MSecurityRuleIds.MSEC103);
    }

    [Fact]
    public async Task T2_BolaGetEndpoint_ReturningNonEmptyCrossTenantData_EmitsMsec103WithRichEvidenceAndEnvelopeIdentifiers()
    {
        DevHeaderCustomAdapter adapter = new(ownerTenant: "CTL", attackerTenant: "TCTT", ownerUser: "u-ctl", attackerUser: "u-tctt");
        EnterpriseSecurityAuditOptions options = new()
        {
            AuthAdapter = adapter,
            TenantAId = "CTL",
            TenantBId = "TCTT",
            UserAId = "u-ctl",
            UserBId = "u-tctt",
            TenantHeaderName = "X-Site-Code",
            ExportComplianceEvidencePack = false
        };

        StatefulCrudAttackRunner runner = CreateRunner(options: options);
        ServiceCollection sc = new();
        sc.AddSingleton<ISecurityDataSeeder>(new StaticEntitySeeder("/api/v1/workspaces", "ws-ctl-99"));
        await using ServiceProvider sp = sc.BuildServiceProvider();

        StubHostContext hostCtx = new(sp, () => new HttpClient(new DelegateHttpMessageHandler((req, _) =>
        {
            if (!req.Headers.TryGetValues("X-Dev-Tenant-Id", out IEnumerable<string>? tenantVals))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            }

            string callerTenant = tenantVals.FirstOrDefault() ?? string.Empty;
            if (string.Equals(req.RequestUri?.AbsolutePath, "/api/v1/workspaces", StringComparison.OrdinalIgnoreCase))
            {
                string listJson = string.Equals(callerTenant, "CTL", StringComparison.Ordinal)
                    ? "{\"isSuccess\":true,\"data\":[{\"id\":\"ws-ctl-99\"}]}"
                    : "{\"isSuccess\":true,\"data\":[]}";
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(listJson, Encoding.UTF8, "application/json")
                });
            }

            // VULNERABLE: returns CTL's workspace pending visits to ANY authenticated tenant!
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "{\"isSuccess\":true,\"data\":{\"workspaceId\":\"ws-ctl-99\",\"visits\":[{\"id\":\"secret-visit-1\"}]}}",
                    Encoding.UTF8,
                    "application/json")
            });
        }))
        {
            BaseAddress = new Uri("http://localhost")
        });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "VulnerablePendingApi",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/workspaces",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/v1/workspaces"
                    },
                    EndpointAuth = new MEndpointAuthMetadata
                    {
                        HasAuthorizeAttribute = true,
                        RequiresTenantIsolation = true
                    }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/workspaces/{id}/pending",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/v1/workspaces/{id}/pending"
                    },
                    EndpointAuth = new MEndpointAuthMetadata
                    {
                        HasAuthorizeAttribute = true,
                        RequiresTenantIsolation = true
                    }
                }
            ]
        };

        StatefulCrudAttackRunSummary summary = await runner.RunAsync(hostCtx, graph);

        MSecurityFinding finding = Assert.Single(summary.Findings, f => f.RuleId == MSecurityRuleIds.MSEC103);
        Assert.Equal(MSecuritySeverity.Critical, finding.Severity);
        Assert.Contains("TCTT/u-tctt", finding.Message, StringComparison.Ordinal);
        Assert.Contains("CTL/u-ctl", finding.Message, StringComparison.Ordinal);
        Assert.NotNull(finding.Evidence);
        Assert.Contains("ResponseDataState=NonEmptyData", finding.Evidence, StringComparison.Ordinal);
        Assert.Contains("TargetEntityId=ws-ctl-99", finding.Evidence, StringComparison.Ordinal);
        Assert.Contains("EntitySeedSource=StaticEntitySeeder", finding.Evidence, StringComparison.Ordinal);
        Assert.Contains("OwnerBaselineMatched=True", finding.Evidence, StringComparison.Ordinal);
        Assert.Contains("ResponseExcerpt=", finding.Evidence, StringComparison.Ordinal);
        Assert.Contains("secret-visit-1", finding.Evidence, StringComparison.Ordinal);
    }

    // -------------------------------------------------------------------------
    // T3: Universal ADO.NET / Dapper SqlClientDiagnosticListener Bridge & Dedup
    // -------------------------------------------------------------------------

    [Fact]
    public void T3_SqlClientDiagnosticListener_CapturesDapperReadsWritesAndTaint_WithoutDoubleCountingEfCore()
    {
        SecurityProbeCaptureContext captureCtx = new();
        DbCommandTaintInterceptor interceptor = new(captureCtx);
        using EfDiagnosticTaintBridge bridge = new(interceptor);
        using DiagnosticListener sqlClientListener = new("SqlClientDiagnosticListener");

        MApiSecurityEndpointNode endpoint = new()
        {
            EndpointId = "GET /api/v1/dapper-workspaces",
            Transport = new MApiTransportMetadata
            {
                HttpMethod = "GET",
                RouteTemplate = "/api/v1/dapper-workspaces",
                ControllerTypeName = "WorkspacesController",
                ActionMethodName = "GetPending"
            }
        };

        using SecurityProbeCaptureScope scope = captureCtx.BeginScope(endpoint, SecurityPersonaKind.AuthorizedOwner);

        // 1. Pure Dapper/ADO.NET SELECT via Microsoft.Data.SqlClient.WriteCommandBefore -> captured as 1 read!
        using SqliteCommand dapperSelectCmd = new("SELECT Id, Name FROM Workspaces WHERE TerminalID = @TenantId");
        Guid dapperReadOpId = Guid.NewGuid();
        sqlClientListener.Write("Microsoft.Data.SqlClient.WriteCommandBefore", new { OperationId = dapperReadOpId, Command = dapperSelectCmd });
        sqlClientListener.Write("Microsoft.Data.SqlClient.WriteCommandAfter", new { OperationId = dapperReadOpId, Command = dapperSelectCmd });

        Assert.Single(scope.ExecutedSqlCommands);
        Assert.Empty(scope.ExecutedWriteSqlCommands);
        Assert.True(scope.HasObservedSqlCommand);
        Assert.True(captureCtx.HasObservedAnySqlCommands);
        Assert.True(interceptor.HasObservedAnySqlCommands);

        // 2. Pure Dapper/ADO.NET UPDATE via System.Data.SqlClient -> captured as 1 executed write on WriteCommandAfter!
        using SqliteCommand dapperUpdateCmd = new("SET NOCOUNT ON; UPDATE [notification].[NotificationDelivery] SET Status = 2 WHERE Id = @Id");
        Guid dapperWriteOpId = Guid.NewGuid();
        sqlClientListener.Write("System.Data.SqlClient.WriteCommandBefore", new { OperationId = dapperWriteOpId, Command = dapperUpdateCmd });
        Assert.Empty(scope.ExecutedWriteSqlCommands); // Write only recorded after successful execution!
        sqlClientListener.Write("System.Data.SqlClient.WriteCommandAfter", new { OperationId = dapperWriteOpId, Command = dapperUpdateCmd, RowsAffected = 1 });
        Assert.Single(scope.ExecutedWriteSqlCommands);
        Assert.Equal(1, scope.ReportedRowsAffected);

        // 3. Failed Dapper INSERT via WriteCommandError -> MUST NOT be counted as an executed write!
        using SqliteCommand failedInsertCmd = new("INSERT INTO [dbo].[Orders] (Name) VALUES ('fail')");
        Guid failedOpId = Guid.NewGuid();
        sqlClientListener.Write("Microsoft.Data.SqlClient.WriteCommandBefore", new { OperationId = failedOpId, Command = failedInsertCmd });
        sqlClientListener.Write("Microsoft.Data.SqlClient.WriteCommandError", new { OperationId = failedOpId, Command = failedInsertCmd, Exception = new InvalidOperationException("boom") });
        sqlClientListener.Write("Microsoft.Data.SqlClient.WriteCommandAfter", new { OperationId = failedOpId, Command = failedInsertCmd });
        Assert.Single(scope.ExecutedWriteSqlCommands);

        // 4. EF Core command executing over SqlClient -> MUST NOT be double-counted!
        int totalSqlBeforeEf = scope.ExecutedSqlCommands.Count;
        int totalWritesBeforeEf = scope.ExecutedWriteSqlCommands.Count;
        int totalObsBeforeEf = interceptor.Observations.Count;

        using SqliteCommand efReadCmd = new("SELECT Id FROM Workspaces WHERE Id = @p0");
        Guid efReadCmdId = Guid.NewGuid();
        interceptor.InspectCommand(efReadCmd, efReadCmdId);
        // Nested SqlClient diagnostic events for the SAME DbCommand while EF Core is executing:
        Guid nestedReadOpId = Guid.NewGuid();
        sqlClientListener.Write("Microsoft.Data.SqlClient.WriteCommandBefore", new { OperationId = nestedReadOpId, Command = efReadCmd });
        sqlClientListener.Write("Microsoft.Data.SqlClient.WriteCommandAfter", new { OperationId = nestedReadOpId, Command = efReadCmd });
        interceptor.RecordExecutedWriteCommand(efReadCmd, efReadCmdId);

        Assert.Equal(totalSqlBeforeEf + 1, scope.ExecutedSqlCommands.Count);
        Assert.Equal(totalObsBeforeEf + 1, interceptor.Observations.Count);

        using SqliteCommand efWriteCmd = new("DELETE FROM Workspaces WHERE Id = @p0");
        Guid efWriteCmdId = Guid.NewGuid();
        interceptor.InspectCommand(efWriteCmd, efWriteCmdId);
        Guid nestedWriteOpId = Guid.NewGuid();
        sqlClientListener.Write("Microsoft.Data.SqlClient.WriteCommandBefore", new { OperationId = nestedWriteOpId, Command = efWriteCmd });
        sqlClientListener.Write("Microsoft.Data.SqlClient.WriteCommandAfter", new { OperationId = nestedWriteOpId, Command = efWriteCmd });
        interceptor.RecordExecutedWriteCommand(efWriteCmd, efWriteCmdId, rowsAffected: 1);

        Assert.Equal(totalWritesBeforeEf + 1, scope.ExecutedWriteSqlCommands.Count);

        // 5. Raw taint inside Dapper SQL CommandText emits MSEC105!
        using SqliteCommand taintedDapperCmd = new("SELECT * FROM Workspaces WHERE Code = '__MUONROI_TAINT_code__'");
        sqlClientListener.Write("Microsoft.Data.SqlClient.WriteCommandBefore", new { OperationId = Guid.NewGuid(), Command = taintedDapperCmd });
        Assert.Contains(interceptor.Findings, f => f.RuleId == MSecurityRuleIds.MSEC105 && f.EndpointId == endpoint.EndpointId);
    }

    [Fact]
    public async Task T3_EvidenceFormatting_ReportsDbObservationObservedWhenSqlFired()
    {
        SecurityProbeCaptureContext captureCtx = new();
        DbCommandTaintInterceptor dbInterceptor = new(captureCtx);
        using EfDiagnosticTaintBridge bridge = new(dbInterceptor);
        using DiagnosticListener sqlClientListener = new("SqlClientDiagnosticListener");

        StatefulCrudAttackRunner runner = CreateRunner(captureCtx: captureCtx, dbInterceptor: dbInterceptor);
        using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();

        StubHostContext hostCtx = new(sp, () => new HttpClient(new DelegateHttpMessageHandler((req, _) =>
        {
            // Simulate a Dapper query running inside the endpoint handler during the probe!
            using SqliteCommand cmd = new("SELECT Id FROM Workspaces WHERE Id = @id");
            sqlClientListener.Write("Microsoft.Data.SqlClient.WriteCommandBefore", new { OperationId = Guid.NewGuid(), Command = cmd });

            // Broken auth: accepts anonymous caller!
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"id\":\"ws-1\"}", Encoding.UTF8, "application/json")
            });
        }))
        {
            BaseAddress = new Uri("http://localhost")
        });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "DapperObservedApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/workspaces",
                    Transport = new MApiTransportMetadata { HttpMethod = "GET", RouteTemplate = "/api/v1/workspaces" },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = false }
                }
            ]
        };

        StatefulCrudAttackRunSummary summary = await runner.RunAsync(hostCtx, graph);

        MSecurityFinding anonFinding = Assert.Single(summary.Findings, f =>
            f.RuleId == MSecurityRuleIds.MSEC101 &&
            f.Message.Contains("Anonymous", StringComparison.Ordinal));
        Assert.NotNull(anonFinding.Evidence);
        Assert.Contains("DbReads=1", anonFinding.Evidence, StringComparison.Ordinal);
        Assert.Contains("DbObservation=Observed", anonFinding.Evidence, StringComparison.Ordinal);
    }

    // -------------------------------------------------------------------------
    // T8 & T20: Role-Aware Auth Requests, UnsupportedPersonas & SkippedRoleGatedEndpoints
    // -------------------------------------------------------------------------

    [Fact]
    public async Task T8_PersonaTokenMinter_IncludesRequestRequiredRolesAndPermissionsInMintedJwt()
    {
        using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();
        PersonaTokenMinter minter = new();

        MApiSecurityEndpointNode endpoint = new()
        {
            EndpointId = "PUT /api/v1/mdm/ports/{code}",
            Transport = new MApiTransportMetadata
            {
                HttpMethod = "PUT",
                RouteTemplate = "/api/v1/mdm/ports/{code}"
            },
            EndpointAuth = new MEndpointAuthMetadata
            {
                HasAuthorizeAttribute = true,
                Roles = ["admin"]
            }
        };

        SecurityAuthEnvelope envelope = await minter.AuthenticateAsync(new SecurityPersonaAuthRequest
        {
            Persona = SecurityPersonaDescriptor.AuthorizedOwner,
            Endpoint = endpoint,
            HostServices = sp,
            TenantId = "tenant-a",
            HeaderTenantId = "tenant-a",
            UserId = "user-a",
            RequiredRoles = ["mdm.manage"],
            RequiredPermissions = ["mdm.ports.write"]
        });

        Assert.True(envelope.IsSupported);
        Assert.NotNull(envelope.BearerToken);

        JwtSecurityToken jwt = new JwtSecurityTokenHandler().ReadJwtToken(envelope.BearerToken);
        Assert.Contains(jwt.Claims, c => c.Type == ClaimTypes.Role && c.Value == "admin");
        Assert.Contains(jwt.Claims, c => c.Type == ClaimTypes.Role && c.Value == "mdm.manage");
        Assert.Contains(jwt.Claims, c => c.Type == "permissions" && c.Value == "mdm.ports.write");
    }

    [Fact]
    public async Task T8_And_T20_PropagatesRequiredRoles_TracksUnsupportedPersonas_And_TracksSkippedRoleGatedEndpointsInEnterpriseRunResult()
    {
        DevHeaderCustomAdapter adapter = new(ownerTenant: "CTL", attackerTenant: "TCTT", ownerUser: "u-ctl", attackerUser: "u-tctt");
        EnterpriseSecurityAuditOptions options = new()
        {
            AuthAdapter = adapter,
            TenantAId = "CTL",
            TenantBId = "TCTT",
            UserAId = "u-ctl",
            UserBId = "u-tctt",
            TenantHeaderName = "X-Site-Code",
            ExportComplianceEvidencePack = false,
            EnableBusinessLogicScenarioPacks = false,
            EnableExtendedIastSinkProbes = false
        };

        SecurityProbeCaptureContext captureCtx = new();
        DbCommandTaintInterceptor dbInterceptor = new(captureCtx);
        StatefulCrudAttackRunner runner = CreateRunner(captureCtx: captureCtx, dbInterceptor: dbInterceptor, options: options);
        ISecurityEnterpriseLicenseGate licenseGate = Substitute.For<ISecurityEnterpriseLicenseGate>();
        SecurityComplianceEvidenceExporter exporter = new(Microsoft.Extensions.Options.Options.Create(options));
        EnterpriseSecuritySuitePlugin plugin = new(
            licenseGate,
            runner,
            exporter,
            dbInterceptor,
            Microsoft.Extensions.Options.Options.Create(options));

        ServiceCollection sc = new();
        sc.AddSingleton<ISecurityDataSeeder>(new StaticEntitySeeder("/api/v1/mdm/ports", "VNSGN"));
        await using ServiceProvider sp = sc.BuildServiceProvider();

        StubHostContext hostCtx = new(sp, () => new HttpClient(new DelegateHttpMessageHandler((req, _) =>
        {
            if (!req.Headers.Contains("X-Dev-Tenant-Id"))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            }

            // Simulate an app where the harness's DevHeader owner persona only has 'admin' role and receives 403 on 'mdm.manage'!
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
        }))
        {
            BaseAddress = new Uri("http://localhost")
        });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "MdmRoleGatedApi",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "PUT /api/v1/mdm/ports/{code}",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "PUT",
                        RouteTemplate = "/api/v1/mdm/ports/{code}"
                    },
                    EndpointAuth = new MEndpointAuthMetadata
                    {
                        HasAuthorizeAttribute = true,
                        RequiresTenantIsolation = true,
                        Roles = ["mdm.manage"],
                        Permissions =
                        [
                            new MPermissionRequirementDescriptor
                            {
                                PermissionName = "Ports.Upsert",
                                BitmaskValue = 0
                            }
                        ]
                    }
                }
            ]
        };

        MSecurityEnterpriseRunResult result = await plugin.ExecuteEnterpriseAuditAsync(hostCtx, graph);

        // T8: RequiredRoles & RequiredPermissions propagated to SecurityPersonaAuthRequest!
        Assert.Contains(adapter.ObservedRequests, r =>
            r.Persona == SecurityPersonaDescriptor.AuthorizedOwner &&
            r.RequiredRoles.Contains("mdm.manage", StringComparer.Ordinal) &&
            r.RequiredPermissions.Contains("Ports.Upsert", StringComparer.Ordinal));

        // T20: Unsupported personas tracked (deduplicated & sorted) in MSecurityEnterpriseRunResult!
        Assert.Contains(nameof(SecurityPersonaDescriptor.ExpiredToken), result.UnsupportedPersonas);
        Assert.Contains(nameof(SecurityPersonaDescriptor.RevokedToken), result.UnsupportedPersonas);
        Assert.Contains(nameof(SecurityPersonaDescriptor.TamperedAlgorithm), result.UnsupportedPersonas);
        Assert.Equal(result.UnsupportedPersonas.OrderBy(static p => p, StringComparer.Ordinal).ToArray(), result.UnsupportedPersonas);

        // T8/T20: Role-gated endpoint returning HTTP 403 to AuthorizedOwner tracked in SkippedRoleGatedEndpoints!
        Assert.Contains("PUT /api/v1/mdm/ports/{code} (roles: mdm.manage)", result.SkippedRoleGatedEndpoints);
    }

    // -------------------------------------------------------------------------
    // Test Doubles
    // -------------------------------------------------------------------------

    private sealed class DevHeaderCustomAdapter(
        string ownerTenant,
        string attackerTenant,
        string ownerUser,
        string attackerUser) : ISecurityAuthAdapter
    {
        public ConcurrentBag<SecurityPersonaAuthRequest> ObservedRequests { get; } = [];

        public string SchemeName => "DevHeader";

        public bool SupportsPersona(SecurityPersonaDescriptor persona) =>
            persona is not (SecurityPersonaDescriptor.ExpiredToken
                or SecurityPersonaDescriptor.RevokedToken
                or SecurityPersonaDescriptor.TamperedAlgorithm);

        public Task<SecurityAuthEnvelope> AuthenticateAsync(
            SecurityPersonaAuthRequest request,
            CancellationToken cancellationToken = default)
        {
            ObservedRequests.Add(request);

            if (!SupportsPersona(request.Persona))
            {
                return Task.FromResult(SecurityAuthEnvelope.Unsupported(
                    request.Persona,
                    $"DevHeader scheme does not support {request.Persona}."));
            }

            if (request.Persona == SecurityPersonaDescriptor.Anonymous)
            {
                return Task.FromResult(SecurityAuthEnvelope.Anonymous());
            }

            (string claimTenant, string headerTenant, string user) = request.Persona switch
            {
                SecurityPersonaDescriptor.TenantHeaderClaimMismatch => (ownerTenant, attackerTenant, ownerUser),
                SecurityPersonaDescriptor.CrossTenantAttacker => (attackerTenant, attackerTenant, attackerUser),
                SecurityPersonaDescriptor.IntraTenantNonOwner => (ownerTenant, ownerTenant, attackerUser),
                _ => (ownerTenant, ownerTenant, ownerUser)
            };

            return Task.FromResult(new SecurityAuthEnvelope
            {
                Persona = request.Persona,
                IsSupported = true,
                TenantHeaderName = "X-Site-Code",
                TenantHeaderValue = headerTenant,
                Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["X-Dev-Tenant-Id"] = claimTenant,
                    ["X-Dev-User-Id"] = user
                },
                ClaimTenantId = claimTenant,
                SubjectUserId = user
            });
        }
    }

    private sealed class StaticEntitySeeder(string key, string entityId) : ISecurityDataSeeder
    {
        public Task<IReadOnlyDictionary<string, string>> SeedAsync(
            IServiceProvider serviceProvider,
            string tenantId,
            string userId,
            CancellationToken cancellationToken = default)
        {
            IReadOnlyDictionary<string, string> seeded = new Dictionary<string, string> { [key] = entityId };
            return Task.FromResult(seeded);
        }
    }

    private sealed class DelegateHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }

    private sealed class StubHostContext(IServiceProvider services, Func<HttpClient> clientFactory) : ISecurityTestHostContext
    {
        public IServiceProvider Services { get; } = services;
        public IDictionary<string, object?> Properties { get; } = new Dictionary<string, object?>();
        public HttpClient CreateClient() => clientFactory();
    }
}
