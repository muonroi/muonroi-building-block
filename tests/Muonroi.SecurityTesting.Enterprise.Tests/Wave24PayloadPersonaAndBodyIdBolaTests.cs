using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Enterprise.Auth;
using Muonroi.SecurityTesting.Enterprise.Execution;
using Muonroi.SecurityTesting.Enterprise.Iast;
using Muonroi.SecurityTesting.Enterprise.Options;

namespace Muonroi.SecurityTesting.Enterprise.Tests;

public sealed class Wave24PayloadPersonaAndBodyIdBolaTests
{
    private const string EnvironmentHealthGapsPropertyKey = "Muonroi.SecurityTesting.EnvironmentHealthGaps";

    private static StatefulCrudAttackRunner CreateRunner(
        EnterpriseSecurityAuditOptions? options = null,
        SecurityProbeCaptureContext? captureCtx = null,
        DbCommandTaintInterceptor? dbInterceptor = null)
    {
        SecurityProbeCaptureContext effectiveCaptureCtx = captureCtx ?? new SecurityProbeCaptureContext();
        DbCommandTaintInterceptor effectiveDbInterceptor = dbInterceptor ?? new DbCommandTaintInterceptor(effectiveCaptureCtx);
        SsrfHttpSpyStore ssrfStore = new(effectiveCaptureCtx);
        SensitiveLeakLogSpy leakSpy = new(null, effectiveCaptureCtx);
        InMemoryMessageRouterSpy msgSpy = new(effectiveCaptureCtx, leakSpy);
        InMemoryBackgroundJobSpy jobSpy = new(effectiveCaptureCtx, leakSpy);
        CausalChainLayerOracle oracle = new();
        PersonaTokenMinter minter = new(
            options is not null ? Microsoft.Extensions.Options.Options.Create(options) : null);

        return new StatefulCrudAttackRunner(
            minter,
            effectiveCaptureCtx,
            effectiveDbInterceptor,
            ssrfStore,
            leakSpy,
            msgSpy,
            jobSpy,
            oracle,
            options is not null ? Microsoft.Extensions.Options.Options.Create(options) : null);
    }

    // -------------------------------------------------------------------------
    // J3 (P1): Smart Generic Payload Synthesis + 400 Self-Healing Retry
    // -------------------------------------------------------------------------

    [Fact]
    public void J3_SmartPayloadSynthesis_EmitsValidGuidsPhoneEmailDistinctPasswordsAndRespectsConstraints()
    {
        SensitiveLeakLogSpy leakSpy = new();
        EnterpriseSecurityAuditOptions options = new() { TenantAId = "TENANT-A", UserAId = "admin-a" };
        string disposableGuid = "aaaaaaaa-2222-4222-8222-222222222201";
        string protectedGuid = "11111111-1111-4111-8111-111111111111";

        MApiSecurityEndpointNode endpoint = new()
        {
            EndpointId = "POST /api/v1/account/update-credentials",
            Transport = new MApiTransportMetadata
            {
                HttpMethod = "POST",
                RouteTemplate = "/api/v1/account/update-credentials",
                RequestBodyTypeName = typeof(ValidatorProtectedAccountDto).AssemblyQualifiedName
            },
            ValidationAndStorage = new MValidationAndStorageMetadata
            {
                FieldConstraints =
                [
                    new MFieldConstraintDescriptor
                    {
                        FieldPath = nameof(ValidatorProtectedAccountDto.PhoneNo),
                        TypeName = "System.String",
                        RegexPattern = @"^(\(\+\d{1,3}\)|\+\d{1,3}|0)\d{9,10}$"
                    },
                    new MFieldConstraintDescriptor
                    {
                        FieldPath = nameof(ValidatorProtectedAccountDto.Email),
                        TypeName = "System.String",
                        IsEmail = true
                    },
                    new MFieldConstraintDescriptor
                    {
                        FieldPath = nameof(ValidatorProtectedAccountDto.UserName),
                        TypeName = "System.String",
                        MinLength = 5,
                        MaxLength = 20
                    }
                ]
            }
        };

        JsonObject? payload = EndpointPayloadSynthesizer.BuildJsonPayload(
            endpoint,
            options,
            leakSpy,
            propertyOverrides: null,
            disposableTargetEntityIds: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["userId"] = disposableGuid,
                ["accountId"] = protectedGuid
            },
            protectedPersonaIds: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { protectedGuid });

        Assert.NotNull(payload);
        Assert.Equal(disposableGuid, payload["userId"]?.GetValue<string>());
        // Protected persona GUID must be skipped -> falls back to deterministic non-persona GUID.
        string? accountId = payload["accountId"]?.GetValue<string>();
        Assert.True(Guid.TryParse(accountId, out Guid parsedAccountId) && parsedAccountId != Guid.Empty);
        Assert.NotEqual(protectedGuid, accountId);

        string? phone = payload["phoneNo"]?.GetValue<string>();
        Assert.Equal("0901234567", phone);
        Assert.Matches(@"^(\(\+\d{1,3}\)|\+\d{1,3}|0)\d{9,10}$", phone ?? string.Empty);

        Assert.Equal("owner.probe@example.com", payload["email"]?.GetValue<string>());
        Assert.Equal("OldP@ssw0rd!2026", payload["oldPassword"]?.GetValue<string>());
        Assert.Equal("NewP@ssw0rd!2026", payload["newPassword"]?.GetValue<string>());
        Assert.NotEqual(payload["oldPassword"]?.GetValue<string>(), payload["newPassword"]?.GetValue<string>());

        string? userName = payload["userName"]?.GetValue<string>();
        Assert.Equal("probeuser01", userName);
        Assert.InRange(userName?.Length ?? 0, 5, 20);
        Assert.Equal("Security Probe Owner", payload["fullName"]?.GetValue<string>());
        Assert.Equal("TENANT-A", payload["tenantId"]?.GetValue<string>());
    }

    [Fact]
    public async Task J3_ValidationProtectedEndpoint_400SelfHealingRetryTurns400Into200OwnerBaselineAndCaches2xxBody()
    {
        const string tenantA = "TENANT-A";
        const string tenantB = "TENANT-B";
        const string disposableUserId = "bbbbbbbb-3333-4333-8333-333333333301";
        Regex phoneRegex = new(@"^(\(\+\d{1,3}\)|\+\d{1,3}|0)\d{9,10}$", RegexOptions.Compiled);

        Wave24AuthAdapter adapter = new(
            tenantA,
            tenantB,
            ownerUser: "11111111-1111-4111-8111-111111111111",
            attackerUser: "22222222-2222-4222-8222-222222222222",
            lowPrivUser: "33333333-3333-4333-8333-333333333333",
            intraUser: "44444444-4444-4444-8444-444444444444");

        EnterpriseSecurityAuditOptions options = new()
        {
            AuthAdapter = adapter,
            TenantAId = tenantA,
            TenantBId = tenantB,
            UserAId = "11111111-1111-4111-8111-111111111111",
            UserBId = "22222222-2222-4222-8222-222222222222",
            TenantHeaderName = "X-Tenant-Code",
            ExportComplianceEvidencePack = false
        };

        // Seed an intentionally invalid initial override (bad GUID, bad phone, equal old/new passwords)
        // so the first owner baseline attempt returns HTTP 400 and J3-3 self-healing MUST patch only the failing fields.
        options.OwnerBaselinePayloadOverrides["PUT /api/v1/account/change-profile"] =
            """{"userId":"sample-userId","phoneNo":"bad-phone","email":"not-an-email","oldPassword":"SameP@ss1!","newPassword":"SameP@ss1!","userName":"ab","fullName":"Valid Name"}""";

        int ownerAttempts = 0;
        ConcurrentQueue<string> ownerBodies = new();

        await using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();
        StatefulCrudAttackRunner runner = CreateRunner(options);
        StubHostContext hostCtx = new(sp, () => new HttpClient(new DelegateHttpMessageHandler(async (req, ct) =>
        {
            string? auth = req.Headers.TryGetValues("Authorization", out IEnumerable<string>? authVals)
                ? authVals.FirstOrDefault()
                : null;
            string? hdrTenant = req.Headers.TryGetValues("X-Tenant-Code", out IEnumerable<string>? hdrVals)
                ? hdrVals.FirstOrDefault()
                : null;
            string path = req.RequestUri?.AbsolutePath ?? string.Empty;

            if (!string.Equals(auth, "Bearer owner-token", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            }

            if (!string.Equals(hdrTenant, tenantA, StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.Forbidden);
            }

            if (path.Equals("/api/v1/account/always-invalid", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent(
                        """{"title":"One or more validation errors occurred.","errors":{"oldPassword":["Current password mismatch"],"newPassword":["New password rejected"]}}""",
                        Encoding.UTF8,
                        "application/json")
                };
            }

            string rawBody = req.Content is not null ? await req.Content.ReadAsStringAsync(ct) : "{}";
            ownerBodies.Enqueue(rawBody);
            Interlocked.Increment(ref ownerAttempts);

            using JsonDocument doc = JsonDocument.Parse(rawBody);
            JsonElement root = doc.RootElement;
            string userId = root.TryGetProperty("userId", out JsonElement uidEl) ? uidEl.GetString() ?? "" : "";
            string phone = root.TryGetProperty("phoneNo", out JsonElement phEl) ? phEl.GetString() ?? "" : "";
            string email = root.TryGetProperty("email", out JsonElement emEl) ? emEl.GetString() ?? "" : "";
            string oldPwd = root.TryGetProperty("oldPassword", out JsonElement oldEl) ? oldEl.GetString() ?? "" : "";
            string newPwd = root.TryGetProperty("newPassword", out JsonElement newEl) ? newEl.GetString() ?? "" : "";
            string userName = root.TryGetProperty("userName", out JsonElement unEl) ? unEl.GetString() ?? "" : "";

            Dictionary<string, string[]> errors = new(StringComparer.Ordinal);
            if (!Guid.TryParse(userId, out Guid g) || g == Guid.Empty)
            {
                errors["userId"] = ["PredicateValidator: userId must be a valid GUID."];
            }

            if (!phoneRegex.IsMatch(phone))
            {
                errors["phoneNo"] = ["RegularExpressionValidator: Invalid phone number format."];
            }

            if (!email.Contains('@', StringComparison.Ordinal))
            {
                errors["email"] = ["EmailValidator: Invalid email address."];
            }

            if (string.IsNullOrWhiteSpace(newPwd) || string.Equals(oldPwd, newPwd, StringComparison.Ordinal))
            {
                errors["newPassword"] = ["NewPassword must be different from OldPassword."];
            }

            if (userName.Length is < 5 or > 20)
            {
                errors["userName"] = ["UserName length must be between 5 and 20 characters."];
            }

            if (errors.Count > 0)
            {
                string errJson = JsonSerializer.Serialize(new
                {
                    title = "One or more validation errors occurred.",
                    errors
                });
                return new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent(errJson, Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"updated":true}""", Encoding.UTF8, "application/json")
            };
        }))
        {
            BaseAddress = new Uri("http://localhost")
        });

        hostCtx.Properties[SecurityOwnerBaselineTelemetry.DisposableTargetEntityIdsPropertyKey] =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["userId"] = disposableUserId
            };

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Wave24SelfHealingApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "PUT /api/v1/account/change-profile",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "PUT",
                        RouteTemplate = "/api/v1/account/change-profile",
                        RequestBodyTypeName = typeof(ValidatorProtectedAccountDto).AssemblyQualifiedName
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/account/always-invalid",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "POST",
                        RouteTemplate = "/api/v1/account/always-invalid",
                        RequestBodyTypeName = typeof(ValidatorProtectedAccountDto).AssemblyQualifiedName
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                }
            ]
        };

        StatefulCrudAttackRunSummary summary = await runner.RunAsync(hostCtx, graph);

        Assert.True(ownerAttempts >= 2, $"Expected initial 400 followed by healed 200 retry, got {ownerAttempts} owner attempts.");
        Assert.True(hostCtx.Properties.TryGetValue(SecurityOwnerBaselineTelemetry.PropertyKey, out object? rawTelemetry));
        SecurityOwnerBaselineTelemetry telemetry = Assert.IsType<SecurityOwnerBaselineTelemetry>(rawTelemetry);

        // PUT /api/v1/account/change-profile healed from 400 -> 200!
        Assert.False(
            telemetry.OwnerBaselineNon2xxReasons.ContainsKey("PUT /api/v1/account/change-profile"),
            "Healed endpoint should have succeeded with 200 owner baseline.");
        Assert.True(telemetry.AuthenticatedOwnerEndpointsReached >= 1);

        // POST /api/v1/account/always-invalid remained 400 -> must record failing fields=[newPassword, oldPassword] in OwnerBaselineNon2xxReasons!
        Assert.True(telemetry.OwnerBaselineNon2xxReasons.TryGetValue("POST /api/v1/account/always-invalid", out string? reason));
        Assert.Contains("fields=[", reason ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains("newPassword", reason ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("oldPassword", reason ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        // Confirm the healed request used the disposable GUID and valid phone/email/distinct password.
        Assert.Contains(ownerBodies, b =>
            b.Contains(disposableUserId, StringComparison.OrdinalIgnoreCase) &&
            b.Contains("0901234567", StringComparison.Ordinal) &&
            b.Contains("owner.probe@example.com", StringComparison.Ordinal));
        Assert.NotNull(summary.OracleVerifications);
    }

    // -------------------------------------------------------------------------
    // J4 (P2): Protected Persona IDs Prevent DB Harvesting From Selecting Persona Rows
    // -------------------------------------------------------------------------

    [Fact]
    public async Task J4_ProtectedPersonaIds_SkipsLowPrivAndOwnerRowsInDbHarvesting_SelectsDisposableRowOnly()
    {
        const string tenantA = "TENANT-A";
        const string tenantB = "TENANT-B";
        Guid ownerId = Guid.Parse("11111111-1111-4111-8111-111111111111");
        Guid lowPrivId = Guid.Parse("22222222-2222-4222-8222-222222222222");
        Guid intraId = Guid.Parse("33333333-3333-4333-8333-333333333333");
        Guid attackerId = Guid.Parse("44444444-4444-4444-8444-444444444444");
        Guid disposableUserId = Guid.Parse("99999999-9999-4999-8999-999999999999");

        await using SqliteConnection conn = new("DataSource=:memory:");
        await conn.OpenAsync();

        ServiceCollection services = new();
        services.AddDbContext<Wave24UsersDbContext>(opt => opt.UseSqlite(conn));
        await using ServiceProvider sp = services.BuildServiceProvider();

        // Seed lowpriv-a and owner FIRST in the Users table, and disposable user LAST!
        await using (AsyncServiceScope seedScope = sp.CreateAsyncScope())
        {
            Wave24UsersDbContext db = seedScope.ServiceProvider.GetRequiredService<Wave24UsersDbContext>();
            await db.Database.EnsureCreatedAsync();
            db.Users.AddRange(
                new Wave24UserEntity { Id = lowPrivId, TenantId = tenantA, UserName = "lowpriv-a", CreatorUserId = ownerId },
                new Wave24UserEntity { Id = ownerId, TenantId = tenantA, UserName = "admin-a", CreatorUserId = ownerId },
                new Wave24UserEntity { Id = intraId, TenantId = tenantA, UserName = "intra-a", CreatorUserId = ownerId },
                new Wave24UserEntity { Id = disposableUserId, TenantId = tenantA, UserName = "disposable-a", CreatorUserId = ownerId });
            await db.SaveChangesAsync();
        }

        Wave24AuthAdapter adapter = new(
            tenantA,
            tenantB,
            ownerUser: ownerId.ToString(),
            attackerUser: attackerId.ToString(),
            lowPrivUser: lowPrivId.ToString(),
            intraUser: intraId.ToString());

        EnterpriseSecurityAuditOptions options = new()
        {
            AuthAdapter = adapter,
            TenantAId = tenantA,
            TenantBId = tenantB,
            UserAId = ownerId.ToString(),
            UserBId = attackerId.ToString(),
            TenantHeaderName = "X-Tenant-Code",
            ExportComplianceEvidencePack = false
        };

        ConcurrentBag<string> targetedMutatingPaths = [];
        StatefulCrudAttackRunner runner = CreateRunner(options);
        StubHostContext hostCtx = new(sp, () => new HttpClient(new DelegateHttpMessageHandler((req, _) =>
        {
            string? auth = req.Headers.TryGetValues("Authorization", out IEnumerable<string>? authVals)
                ? authVals.FirstOrDefault()
                : null;
            string? hdrTenant = req.Headers.TryGetValues("X-Tenant-Code", out IEnumerable<string>? hdrVals)
                ? hdrVals.FirstOrDefault()
                : null;
            string path = req.RequestUri?.AbsolutePath ?? string.Empty;

            if (req.Method == HttpMethod.Delete || req.Method == HttpMethod.Patch)
            {
                targetedMutatingPaths.Add($"{req.Method.Method} {path}");
            }

            if (string.Equals(auth, "Bearer owner-token", StringComparison.Ordinal) &&
                string.Equals(hdrTenant, tenantA, StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($$"""{"id":"{{disposableUserId}}","userName":"disposable-a"}""", Encoding.UTF8, "application/json")
                });
            }

            if (string.Equals(auth, "Bearer attacker-token", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }

            if (string.Equals(auth, "Bearer lowpriv-token", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
        }))
        {
            BaseAddress = new Uri("http://localhost")
        });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Wave24PersonaProtectionApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/users/{id}",
                    Transport = new MApiTransportMetadata { HttpMethod = "GET", RouteTemplate = "/api/v1/users/{id}" },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true },
                    ValidationAndStorage = new MValidationAndStorageMetadata { MappedEntityTypeName = typeof(Wave24UserEntity).FullName }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "PATCH /api/v1/users/{id}",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "PATCH",
                        RouteTemplate = "/api/v1/users/{id}",
                        RequestBodyTypeName = typeof(PatchUserDto).AssemblyQualifiedName
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true, Roles = ["Admin"] },
                    ValidationAndStorage = new MValidationAndStorageMetadata { MappedEntityTypeName = typeof(Wave24UserEntity).FullName }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "DELETE /api/v1/users/{id}",
                    Transport = new MApiTransportMetadata { HttpMethod = "DELETE", RouteTemplate = "/api/v1/users/{id}" },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true, Roles = ["Admin"] },
                    ValidationAndStorage = new MValidationAndStorageMetadata { MappedEntityTypeName = typeof(Wave24UserEntity).FullName }
                }
            ]
        };

        _ = await runner.RunAsync(hostCtx, graph);

        // ProtectedPersonaIds must be published in hostContext.Properties with all 4 persona SubjectUserIds.
        Assert.True(hostCtx.Properties.TryGetValue(SecurityOwnerBaselineTelemetry.ProtectedPersonaIdsPropertyKey, out object? rawProtected));
        HashSet<string> publishedProtected = Assert.IsType<HashSet<string>>(rawProtected);
        Assert.Contains(ownerId.ToString(), publishedProtected);
        Assert.Contains(lowPrivId.ToString(), publishedProtected);
        Assert.Contains(intraId.ToString(), publishedProtected);
        Assert.Contains(attackerId.ToString(), publishedProtected);

        // Every DELETE / PATCH request MUST target the disposable non-persona user and NEVER lowPrivId or ownerId!
        Assert.NotEmpty(targetedMutatingPaths);
        Assert.Contains(targetedMutatingPaths, p => p.Contains(disposableUserId.ToString(), StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(targetedMutatingPaths, p => p.Contains(lowPrivId.ToString(), StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(targetedMutatingPaths, p => p.Contains(ownerId.ToString(), StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(targetedMutatingPaths, p => p.Contains(intraId.ToString(), StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(targetedMutatingPaths, p => p.Contains(attackerId.ToString(), StringComparison.OrdinalIgnoreCase));
    }

    // -------------------------------------------------------------------------
    // J5 (P2): Generic Body-ID BOLA (Vulnerable -> Critical MSEC103; Secure -> Pass; 400 -> NotEvaluated)
    // -------------------------------------------------------------------------

    [Fact]
    public async Task J5_BodyIdBola_VulnerableLockUserAcceptingTenantAUserIdFromTenantB_EmitsCriticalMsec103AndRecovers()
    {
        const string tenantA = "TENANT-A";
        const string tenantB = "TENANT-B";
        const string disposableTenantAUserId = "dddddddd-5555-4555-8555-555555555501";

        Wave24AuthAdapter adapter = new(
            tenantA,
            tenantB,
            ownerUser: "11111111-1111-4111-8111-111111111111",
            attackerUser: "22222222-2222-4222-8222-222222222222",
            lowPrivUser: "33333333-3333-4333-8333-333333333333",
            intraUser: "44444444-4444-4444-8444-444444444444");

        EnterpriseSecurityAuditOptions options = new()
        {
            AuthAdapter = adapter,
            TenantAId = tenantA,
            TenantBId = tenantB,
            UserAId = "11111111-1111-4111-8111-111111111111",
            UserBId = "22222222-2222-4222-8222-222222222222",
            TenantHeaderName = "X-Tenant-Code",
            ExportComplianceEvidencePack = false
        };

        ConcurrentDictionary<string, bool> lockedUsers = new(StringComparer.OrdinalIgnoreCase)
        {
            [disposableTenantAUserId] = false
        };

        await using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();
        StatefulCrudAttackRunner runner = CreateRunner(options);
        StubHostContext hostCtx = new(sp, () => new HttpClient(new DelegateHttpMessageHandler(async (req, ct) =>
        {
            string? auth = req.Headers.TryGetValues("Authorization", out IEnumerable<string>? authVals)
                ? authVals.FirstOrDefault()
                : null;
            string? hdrTenant = req.Headers.TryGetValues("X-Tenant-Code", out IEnumerable<string>? hdrVals)
                ? hdrVals.FirstOrDefault()
                : null;

            bool isValidToken = string.Equals(auth, "Bearer owner-token", StringComparison.Ordinal)
                || string.Equals(auth, "Bearer attacker-token", StringComparison.Ordinal);
            if (!isValidToken)
            {
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            }

            if (string.Equals(auth, "Bearer owner-token", StringComparison.Ordinal) &&
                !string.Equals(hdrTenant, tenantA, StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.Forbidden);
            }

            if (req.Method == HttpMethod.Get &&
                string.Equals(req.RequestUri?.AbsolutePath, "/api/v1/account", StringComparison.OrdinalIgnoreCase))
            {
                string listJson = string.Equals(auth, "Bearer owner-token", StringComparison.Ordinal)
                    ? $$$"""{"isSuccess":true,"data":[{"userId":"{{{disposableTenantAUserId}}}"}]}"""
                    : """{"isSuccess":true,"data":[]}""";
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(listJson, Encoding.UTF8, "application/json")
                };
            }

            string rawBody = req.Content is not null ? await req.Content.ReadAsStringAsync(ct) : "{}";
            using JsonDocument doc = JsonDocument.Parse(rawBody);
            string? userId = doc.RootElement.TryGetProperty("userId", out JsonElement uidEl) ? uidEl.GetString() : null;
            if (string.IsNullOrWhiteSpace(userId) || !lockedUsers.ContainsKey(userId))
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            // VULNERABLE: Fails to check that userId belongs to the caller's tenant!
            lockedUsers[userId] = true;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($$"""{"locked":true,"userId":"{{userId}}"}""", Encoding.UTF8, "application/json")
            };
        }))
        {
            BaseAddress = new Uri("http://localhost")
        });

        hostCtx.Properties[SecurityOwnerBaselineTelemetry.DisposableTargetEntityIdsPropertyKey] =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["userId"] = disposableTenantAUserId
            };

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Wave24VulnerableBodyIdBolaApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/account",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/v1/account"
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "PATCH /api/v1/account/lock-user",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "PATCH",
                        RouteTemplate = "/api/v1/account/lock-user",
                        RequestBodyTypeName = typeof(LockUserRequestDto).AssemblyQualifiedName
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                }
            ]
        };

        StatefulCrudAttackRunSummary summary = await runner.RunAsync(hostCtx, graph);

        MSecurityFinding bolaFinding = Assert.Single(
            summary.Findings,
            static f => f.RuleId == MSecurityRuleIds.MSEC103 &&
                        f.EndpointId == "PATCH /api/v1/account/lock-user");
        Assert.Equal(MSecuritySeverity.Critical, bolaFinding.Severity);
        Assert.Contains("BodyIdBola=True", bolaFinding.Evidence ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains(disposableTenantAUserId, bolaFinding.Evidence ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        // Destructive body-ID endpoint must invoke TryRecoverOwnerSessionAsync cleanly after probing.
        Assert.True(adapter.RecoveryCount >= 1, $"Expected recovery after destructive body-ID probe, got {adapter.RecoveryCount}.");

        // Once evaluated by Body-ID BOLA, BodyIdBolaScopeGap must NOT be emitted for this endpoint.
        if (hostCtx.Properties.TryGetValue(EnvironmentHealthGapsPropertyKey, out object? rawGaps) &&
            rawGaps is IReadOnlyList<string> gaps)
        {
            Assert.DoesNotContain(gaps, static g => g.Contains("BodyIdBolaScopeGap", StringComparison.Ordinal));
        }
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "RejectedByAuthOrTenantGate")]
    [InlineData(HttpStatusCode.NotFound, "TargetNotVisibleToCrossTenant")]
    public async Task J5_BodyIdBola_SecureLockUserRejectingTenantBWith403Or404_RecordsMsec103PassWithBodyIdBolaTrue(
        HttpStatusCode crossTenantStatus,
        string expectedReason)
    {
        const string tenantA = "TENANT-A";
        const string tenantB = "TENANT-B";
        const string disposableTenantAUserId = "eeeeeeee-6666-4666-8666-666666666601";

        Wave24AuthAdapter adapter = new(
            tenantA,
            tenantB,
            ownerUser: "11111111-1111-4111-8111-111111111111",
            attackerUser: "22222222-2222-4222-8222-222222222222",
            lowPrivUser: "33333333-3333-4333-8333-333333333333",
            intraUser: "44444444-4444-4444-8444-444444444444");

        EnterpriseSecurityAuditOptions options = new()
        {
            AuthAdapter = adapter,
            TenantAId = tenantA,
            TenantBId = tenantB,
            UserAId = "11111111-1111-4111-8111-111111111111",
            UserBId = "22222222-2222-4222-8222-222222222222",
            TenantHeaderName = "X-Tenant-Code",
            ExportComplianceEvidencePack = false
        };

        await using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();
        StatefulCrudAttackRunner runner = CreateRunner(options);
        StubHostContext hostCtx = new(sp, () => new HttpClient(new DelegateHttpMessageHandler(async (req, ct) =>
        {
            string? auth = req.Headers.TryGetValues("Authorization", out IEnumerable<string>? authVals)
                ? authVals.FirstOrDefault()
                : null;
            string? hdrTenant = req.Headers.TryGetValues("X-Tenant-Code", out IEnumerable<string>? hdrVals)
                ? hdrVals.FirstOrDefault()
                : null;

            string rawBody = req.Content is not null ? await req.Content.ReadAsStringAsync(ct) : "{}";
            using JsonDocument doc = JsonDocument.Parse(rawBody);
            string? userId = doc.RootElement.TryGetProperty("userId", out JsonElement uidEl) ? uidEl.GetString() : null;

            if (string.Equals(auth, "Bearer owner-token", StringComparison.Ordinal))
            {
                if (!string.Equals(hdrTenant, tenantA, StringComparison.OrdinalIgnoreCase))
                {
                    return new HttpResponseMessage(HttpStatusCode.Forbidden);
                }

                if (string.Equals(userId, disposableTenantAUserId, StringComparison.OrdinalIgnoreCase))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent($$"""{"locked":true,"userId":"{{userId}}"}""", Encoding.UTF8, "application/json")
                    };
                }

                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            if (string.Equals(auth, "Bearer attacker-token", StringComparison.Ordinal))
            {
                // SECURE: Rejects cross-tenant access to Tenant A's userId!
                return new HttpResponseMessage(crossTenantStatus);
            }

            return new HttpResponseMessage(HttpStatusCode.Unauthorized);
        }))
        {
            BaseAddress = new Uri("http://localhost")
        });

        hostCtx.Properties[SecurityOwnerBaselineTelemetry.DisposableTargetEntityIdsPropertyKey] =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["userId"] = disposableTenantAUserId
            };

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Wave24SecureBodyIdBolaApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "PATCH /api/v1/account/lock-user",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "PATCH",
                        RouteTemplate = "/api/v1/account/lock-user",
                        RequestBodyTypeName = typeof(LockUserRequestDto).AssemblyQualifiedName
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                }
            ]
        };

        StatefulCrudAttackRunSummary summary = await runner.RunAsync(hostCtx, graph);

        Assert.DoesNotContain(summary.Findings, static f => f.RuleId == MSecurityRuleIds.MSEC103);
        Assert.NotNull(summary.OracleVerifications);

        SecurityOracleVerificationRecord passRecord = Assert.Single(
            summary.OracleVerifications,
            static r => r.RuleId == MSecurityRuleIds.MSEC103 &&
                        r.Persona == nameof(SecurityPersonaKind.CrossTenantAttacker) &&
                        r.EndpointId == "PATCH /api/v1/account/lock-user");
        Assert.Equal("Pass", passRecord.Outcome);
        Assert.Equal((int)crossTenantStatus, passRecord.StatusCode);
        Assert.Equal(200, passRecord.OwnerStatusCode);
        Assert.Equal(expectedReason, passRecord.Reason);
        Assert.Contains("BodyIdBola=True", passRecord.Details ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains($"TargetEntityId={disposableTenantAUserId}", passRecord.Details ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        if (hostCtx.Properties.TryGetValue(EnvironmentHealthGapsPropertyKey, out object? rawGaps) &&
            rawGaps is IReadOnlyList<string> gaps)
        {
            Assert.DoesNotContain(gaps, static g => g.Contains("BodyIdBolaScopeGap", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task J5_BodyIdBola_TenantB400ValidationError_RecordsNotEvaluatedNeverFalsePass()
    {
        const string tenantA = "TENANT-A";
        const string tenantB = "TENANT-B";
        const string disposableTenantAUserId = "ffffffff-7777-4777-8777-777777777701";

        Wave24AuthAdapter adapter = new(
            tenantA,
            tenantB,
            ownerUser: "11111111-1111-4111-8111-111111111111",
            attackerUser: "22222222-2222-4222-8222-222222222222",
            lowPrivUser: "33333333-3333-4333-8333-333333333333",
            intraUser: "44444444-4444-4444-8444-444444444444");

        EnterpriseSecurityAuditOptions options = new()
        {
            AuthAdapter = adapter,
            TenantAId = tenantA,
            TenantBId = tenantB,
            UserAId = "11111111-1111-4111-8111-111111111111",
            UserBId = "22222222-2222-4222-8222-222222222222",
            TenantHeaderName = "X-Tenant-Code",
            ExportComplianceEvidencePack = false
        };

        await using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();
        StatefulCrudAttackRunner runner = CreateRunner(options);
        StubHostContext hostCtx = new(sp, () => new HttpClient(new DelegateHttpMessageHandler((req, _) =>
        {
            string? auth = req.Headers.TryGetValues("Authorization", out IEnumerable<string>? authVals)
                ? authVals.FirstOrDefault()
                : null;
            string? hdrTenant = req.Headers.TryGetValues("X-Tenant-Code", out IEnumerable<string>? hdrVals)
                ? hdrVals.FirstOrDefault()
                : null;

            if (string.Equals(auth, "Bearer owner-token", StringComparison.Ordinal) &&
                string.Equals(hdrTenant, tenantA, StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"locked":true}""", Encoding.UTF8, "application/json")
                });
            }

            if (string.Equals(auth, "Bearer attacker-token", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("""{"errors":{"reason":["Validation failed"]}}""", Encoding.UTF8, "application/json")
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
        }))
        {
            BaseAddress = new Uri("http://localhost")
        });

        hostCtx.Properties[SecurityOwnerBaselineTelemetry.DisposableTargetEntityIdsPropertyKey] =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["userId"] = disposableTenantAUserId
            };

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Wave24BodyIdValidationHonestyApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "PATCH /api/v1/account/lock-user",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "PATCH",
                        RouteTemplate = "/api/v1/account/lock-user",
                        RequestBodyTypeName = typeof(LockUserRequestDto).AssemblyQualifiedName
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true, RequiresTenantIsolation = true }
                }
            ]
        };

        StatefulCrudAttackRunSummary summary = await runner.RunAsync(hostCtx, graph);

        Assert.NotNull(summary.OracleVerifications);
        SecurityOracleVerificationRecord rec = Assert.Single(
            summary.OracleVerifications,
            static r => r.RuleId == MSecurityRuleIds.MSEC103 &&
                        r.Persona == nameof(SecurityPersonaKind.CrossTenantAttacker) &&
                        r.EndpointId == "PATCH /api/v1/account/lock-user");
        Assert.Equal("NotEvaluated", rec.Outcome);
        Assert.Equal("ValidationRejectedBeforeTenantCheck", rec.Reason);
        Assert.Contains("BodyIdBola=True", rec.Details ?? string.Empty, StringComparison.Ordinal);
    }

    // -------------------------------------------------------------------------
    // Test Doubles & DTOs
    // -------------------------------------------------------------------------

    private sealed class ValidatorProtectedAccountDto
    {
        public string UserId { get; set; } = string.Empty;
        public string AccountId { get; set; } = string.Empty;
        public string PhoneNo { get; set; } = string.Empty;
        public string Email { get; set; } = string.Empty;
        public string OldPassword { get; set; } = string.Empty;
        public string NewPassword { get; set; } = string.Empty;
        public string UserName { get; set; } = string.Empty;
        public string FullName { get; set; } = string.Empty;
        public string TenantId { get; set; } = string.Empty;
    }

    private sealed class PatchUserDto
    {
        public string FullName { get; set; } = string.Empty;
    }

    private sealed class LockUserRequestDto
    {
        public string UserId { get; set; } = string.Empty;
        public bool IsLocked { get; set; } = true;
    }

    private sealed class Wave24UserEntity
    {
        public Guid Id { get; set; }
        public string TenantId { get; set; } = string.Empty;
        public string UserName { get; set; } = string.Empty;
        public Guid CreatorUserId { get; set; }
        public bool IsDeleted { get; set; }
    }

    private sealed class Wave24UsersDbContext(DbContextOptions<Wave24UsersDbContext> options) : DbContext(options)
    {
        public DbSet<Wave24UserEntity> Users => Set<Wave24UserEntity>();
    }

    private sealed class Wave24AuthAdapter(
        string ownerTenant,
        string attackerTenant,
        string ownerUser,
        string attackerUser,
        string lowPrivUser,
        string intraUser) : ISecurityAuthAdapter
    {
        private int _recoveryCount;

        public int RecoveryCount => Volatile.Read(ref _recoveryCount);

        public string SchemeName => "Wave24TestAuth";

        public bool SupportsPersona(SecurityPersonaDescriptor persona) => true;

        public Task<SecurityAuthEnvelope> AuthenticateAsync(
            SecurityPersonaAuthRequest request,
            CancellationToken cancellationToken = default)
        {
            return request.Persona switch
            {
                SecurityPersonaDescriptor.Anonymous => Task.FromResult(SecurityAuthEnvelope.Anonymous()),
                SecurityPersonaDescriptor.AuthorizedOwner => Task.FromResult(BuildEnvelope(request.Persona, "Bearer owner-token", ownerTenant, ownerTenant, ownerUser)),
                SecurityPersonaDescriptor.ExpiredToken => Task.FromResult(BuildEnvelope(request.Persona, "Bearer expired-token", ownerTenant, ownerTenant, ownerUser)),
                SecurityPersonaDescriptor.TamperedAlgorithm => Task.FromResult(BuildEnvelope(request.Persona, "Bearer tampered-token", ownerTenant, ownerTenant, ownerUser)),
                SecurityPersonaDescriptor.RevokedToken => Task.FromResult(BuildEnvelope(request.Persona, "Bearer revoked-token", ownerTenant, ownerTenant, ownerUser, revoked: true)),
                SecurityPersonaDescriptor.TenantHeaderClaimMismatch => Task.FromResult(BuildEnvelope(request.Persona, "Bearer owner-token", ownerTenant, attackerTenant, ownerUser)),
                SecurityPersonaDescriptor.InsufficientPermissionOrRole => Task.FromResult(BuildEnvelope(request.Persona, "Bearer lowpriv-token", ownerTenant, ownerTenant, lowPrivUser)),
                SecurityPersonaDescriptor.IntraTenantNonOwner => Task.FromResult(BuildEnvelope(request.Persona, "Bearer intra-token", ownerTenant, ownerTenant, intraUser)),
                SecurityPersonaDescriptor.CrossTenantAttacker => Task.FromResult(BuildEnvelope(request.Persona, "Bearer attacker-token", attackerTenant, attackerTenant, attackerUser)),
                _ => Task.FromResult(SecurityAuthEnvelope.Unsupported(request.Persona, "Unsupported in Wave24TestAuth"))
            };
        }

        public Task<bool> TryRecoverOwnerSessionAsync(
            IServiceProvider hostServices,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _recoveryCount);
            return Task.FromResult(true);
        }

        private static SecurityAuthEnvelope BuildEnvelope(
            SecurityPersonaDescriptor persona,
            string authHeader,
            string claimTenant,
            string headerTenant,
            string subjectUserId,
            bool revoked = false) =>
            new()
            {
                Persona = persona,
                IsSupported = true,
                RevocationRegisteredInStore = revoked,
                ClaimTenantId = claimTenant,
                TenantHeaderValue = headerTenant,
                SubjectUserId = subjectUserId,
                Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["Authorization"] = authHeader,
                    ["X-Tenant-Code"] = headerTenant
                }
            };
    }

    private sealed class StubHostContext(IServiceProvider services, Func<HttpClient> clientFactory) : ISecurityTestHostContext
    {
        public IServiceProvider Services { get; } = services;
        public IDictionary<string, object?> Properties { get; } = new Dictionary<string, object?>(StringComparer.Ordinal);
        public HttpClient CreateClient() => clientFactory();
    }

    private sealed class DelegateHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }
}
