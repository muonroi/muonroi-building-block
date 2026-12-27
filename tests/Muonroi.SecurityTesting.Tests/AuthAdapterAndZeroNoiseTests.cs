using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Muonroi.Core.Abstractions.Diagnostics;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Auth;
using Muonroi.SecurityTesting.Extensions.Muonroi;
using Muonroi.SecurityTesting.Hosting;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Scanner;
using Muonroi.SecurityTesting.StaticAudit;

namespace Muonroi.SecurityTesting.Tests;

public sealed class AuthAdapterAndZeroNoiseTests
{
    [Fact]
    public async Task CustomCookieMiddlewareApp_With_SingleTenant_And_BehavioralVerification_Yields_Zero_Blocking_Findings()
    {
        MSecurityAuditReport report = await AspNetSecurityAudit.RunAndAssertAsync<ProtectedCookieMiddlewareStartup>(
            options =>
            {
                options.Profile = SecurityAuditProfile.SingleTenant;
                options.EnableBehavioralAuthVerification = true;
                options.EnableBoundaryValidationRunner = false;
            });

        report.HasBlockingFailures.Should().BeFalse();
        report.Coverage.TotalEndpoints.Should().Be(3);

        MSecurityFinding[] verifiedFindings = report.Findings
            .Where(static f => f.RuleId == MSecurityRuleIds.MSEC001)
            .ToArray();

        verifiedFindings.Should().HaveCount(2);
        verifiedFindings.Should().OnlyContain(static f =>
            f.Severity == MSecuritySeverity.Info
            && f.IsBehavioralVerified
            && !f.IsSuppressedByBaseline
            && f.Evidence != null
            && f.Evidence.Contains("HTTP 401", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CustomCookieMiddlewareApp_Still_Blocks_On_Truly_Open_Endpoint_While_Downgrading_Middleware_Protected_Endpoints()
    {
        MSecurityAuditReport report = await AspNetSecurityAudit.RunAsync<MixedCookieMiddlewareStartup>(
            options =>
            {
                options.Profile = SecurityAuditProfile.StandardAspNetCore;
                options.EnableBehavioralAuthVerification = true;
                options.EnableBoundaryValidationRunner = false;
            });

        report.HasBlockingFailures.Should().BeTrue();

        MSecurityFinding openFinding = report.Findings.Single(static f =>
            f.RuleId == MSecurityRuleIds.MSEC001
            && f.EndpointId == "GET /api/open/leak");
        openFinding.Severity.Should().Be(MSecuritySeverity.High);
        openFinding.IsRuntimeFinding.Should().BeTrue();
        openFinding.IsBehavioralVerified.Should().BeFalse();

        MSecurityFinding protectedGetFinding = report.Findings.Single(static f =>
            f.RuleId == MSecurityRuleIds.MSEC001
            && f.EndpointId == "GET /api/private/orders/{id:guid}");
        protectedGetFinding.Severity.Should().Be(MSecuritySeverity.Info);
        protectedGetFinding.IsBehavioralVerified.Should().BeTrue();
        protectedGetFinding.Evidence.Should().Contain("HTTP 401");

        MSecurityFinding protectedPostFinding = report.Findings.Single(static f =>
            f.RuleId == MSecurityRuleIds.MSEC001
            && f.EndpointId == "POST /api/private/orders");
        protectedPostFinding.Severity.Should().Be(MSecuritySeverity.Info);
        protectedPostFinding.IsBehavioralVerified.Should().BeTrue();
    }

    [Fact]
    public void RecognizedAuthAttributeNames_And_FilterTypeNames_And_GlobalMiddleware_Suppress_Static_MSEC001()
    {
        // 1. Without RecognizedAuthAttributeNames -> MSEC001 is emitted on [RequireCustomSession]
        using (MuonroiSecurityWebAppFactory<CustomGateStartup> baselineFactory = new())
        {
            IApiAnatomyScanner scanner = baselineFactory.Services.GetRequiredService<IApiAnatomyScanner>();
            StaticPolicyAuditor auditor = baselineFactory.Services.GetRequiredService<StaticPolicyAuditor>();

            MApiSecurityGraph graph = scanner.Scan(baselineFactory.Services);
            MApiSecurityEndpointNode customAttrEndpoint = graph.Endpoints.Single(e => e.EndpointId == "GET /api/custom-gate/session");
            customAttrEndpoint.EndpointAuth.HasRecognizedCustomAuthGate.Should().BeFalse();

            IReadOnlyList<MSecurityFinding> findings = auditor.Audit(graph);
            findings.Should().Contain(f =>
                f.RuleId == MSecurityRuleIds.MSEC001
                && f.EndpointId == "GET /api/custom-gate/session");
        }

        // 2. With RecognizedAuthAttributeNames (short name without "Attribute" suffix) + RecognizedAuthFilterTypeNames
        MuonroiSecurityTestOptions recognizedOpts = new();
        recognizedOpts.RecognizedAuthAttributeNames.Add("RequireCustomSession");
        recognizedOpts.RecognizedAuthFilterTypeNames.Add(nameof(CustomSessionActionFilter));

        using (MuonroiSecurityWebAppFactory<CustomGateStartup> factory = new(recognizedOpts))
        {
            IApiAnatomyScanner scanner = factory.Services.GetRequiredService<IApiAnatomyScanner>();
            StaticPolicyAuditor auditor = factory.Services.GetRequiredService<StaticPolicyAuditor>();

            MApiSecurityGraph graph = scanner.Scan(factory.Services);
            MApiSecurityEndpointNode attrNode = graph.Endpoints.Single(e => e.EndpointId == "GET /api/custom-gate/session");
            attrNode.EndpointAuth.HasRecognizedCustomAuthGate.Should().BeTrue();
            attrNode.EndpointAuth.RecognizedCustomAuthGateName.Should().Be(nameof(RequireCustomSessionAttribute));

            MApiSecurityEndpointNode filterNode = graph.Endpoints.Single(e => e.EndpointId == "GET /api/custom-gate/filtered");
            filterNode.EndpointAuth.HasRecognizedCustomAuthGate.Should().BeTrue();
            filterNode.EndpointAuth.RecognizedCustomAuthGateName.Should().Be(nameof(CustomSessionActionFilter));

            IReadOnlyList<MSecurityFinding> findings = auditor.Audit(graph, recognizedOpts);
            findings.Should().NotContain(f =>
                f.RuleId == MSecurityRuleIds.MSEC001
                && f.EndpointId == "GET /api/custom-gate/session");
            findings.Should().NotContain(f =>
                f.RuleId == MSecurityRuleIds.MSEC001
                && f.EndpointId == "GET /api/custom-gate/filtered");

            // [AllowAnonymous] without [MPublicEndpoint] still triggers MSEC001
            findings.Should().Contain(f =>
                f.RuleId == MSecurityRuleIds.MSEC001
                && f.EndpointId == "GET /api/custom-gate/anon");
        }

        // 3. GlobalAuthMiddlewareEnabled protects standard endpoints but NOT [AllowAnonymous] without [MPublicEndpoint]
        MuonroiSecurityTestOptions globalOpts = new() { GlobalAuthMiddlewareEnabled = true };
        using (MuonroiSecurityWebAppFactory<CustomGateStartup> globalFactory = new(globalOpts))
        {
            IApiAnatomyScanner scanner = globalFactory.Services.GetRequiredService<IApiAnatomyScanner>();
            StaticPolicyAuditor auditor = globalFactory.Services.GetRequiredService<StaticPolicyAuditor>();

            MApiSecurityGraph graph = scanner.Scan(globalFactory.Services);
            MApiSecurityEndpointNode plainNode = graph.Endpoints.Single(e => e.EndpointId == "GET /api/custom-gate/plain");
            plainNode.EndpointAuth.HasRecognizedCustomAuthGate.Should().BeTrue();
            plainNode.EndpointAuth.RecognizedCustomAuthGateName.Should().Be("GlobalAuthMiddleware");

            IReadOnlyList<MSecurityFinding> findings = auditor.Audit(graph, globalOpts);
            findings.Should().NotContain(f =>
                f.RuleId == MSecurityRuleIds.MSEC001
                && f.EndpointId == "GET /api/custom-gate/plain");
            findings.Should().Contain(f =>
                f.RuleId == MSecurityRuleIds.MSEC001
                && f.EndpointId == "GET /api/custom-gate/anon");
        }
    }

    [Fact]
    public async Task SecurityAuditProfiles_Enforce_ProfileAware_Posture_Rules_And_Detect_HasMuonroiDiagnostics()
    {
        StaticPolicyAuditor auditor = new();

        MApiSecurityGraph nonMuonroiGraph = new()
        {
            ApplicationName = "SingleTenantVanillaApi",
            Posture = new MApiRuntimePostureMetadata
            {
                EnvironmentName = Environments.Production,
                SwaggerExposedPublicly = true,
                DeepTraceHeaderAllowedInNonDevelopment = true,
                RequireTenantClaimForAuthenticatedUser = false,
                HasMuonroiDiagnostics = false
            },
            Endpoints = []
        };

        // SingleTenant skips tenant-claim MSEC004 AND skips non-Muonroi deep-trace MSEC004, while keeping Swagger MSEC004
        IReadOnlyList<MSecurityFinding> singleTenantFindings = auditor.Audit(
            nonMuonroiGraph,
            new MuonroiSecurityTestOptions { Profile = SecurityAuditProfile.SingleTenant });
        singleTenantFindings.Should().ContainSingle(f =>
            f.RuleId == MSecurityRuleIds.MSEC004
            && f.LocationMember == nameof(MApiRuntimePostureMetadata.SwaggerExposedPublicly));

        // StandardAspNetCore without Muonroi diagnostics skips deep-trace MSEC004, keeps Swagger + TenantClaim
        IReadOnlyList<MSecurityFinding> standardWithoutDiagFindings = auditor.Audit(
            nonMuonroiGraph,
            new MuonroiSecurityTestOptions { Profile = SecurityAuditProfile.StandardAspNetCore });
        standardWithoutDiagFindings.Select(f => f.LocationMember).Should().BeEquivalentTo(
            new[]
            {
                nameof(MApiRuntimePostureMetadata.SwaggerExposedPublicly),
                nameof(MApiRuntimePostureMetadata.RequireTenantClaimForAuthenticatedUser)
            });

        // StandardAspNetCore WITH Muonroi diagnostics keeps deep-trace MSEC004
        nonMuonroiGraph.Posture.HasMuonroiDiagnostics = true;
        IReadOnlyList<MSecurityFinding> standardWithDiagFindings = auditor.Audit(
            nonMuonroiGraph,
            new MuonroiSecurityTestOptions { Profile = SecurityAuditProfile.StandardAspNetCore });
        standardWithDiagFindings.Should().HaveCount(3);

        // MuonroiEnterprise always evaluates all three posture checks
        nonMuonroiGraph.Posture.HasMuonroiDiagnostics = false;
        IReadOnlyList<MSecurityFinding> enterpriseFindings = auditor.Audit(
            nonMuonroiGraph,
            new MuonroiSecurityTestOptions { Profile = SecurityAuditProfile.MuonroiEnterprise });
        enterpriseFindings.Should().HaveCount(3);

        // Scanner populates HasMuonroiDiagnostics = false on vanilla app, true when real ITraceSessionStore is registered
        ApiAnatomyScanner scanner = new();
        {
            WebApplicationBuilder vanillaBuilder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                EnvironmentName = Environments.Production
            });
            vanillaBuilder.WebHost.UseTestServer();
            await using WebApplication vanillaApp = vanillaBuilder.Build();
            await vanillaApp.StartAsync();
            MApiSecurityGraph scannedVanilla = scanner.Scan(vanillaApp.Services);
            await vanillaApp.StopAsync();

            scannedVanilla.Posture.HasMuonroiDiagnostics.Should().BeFalse();
        }

        {
            WebApplicationBuilder diagBuilder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                EnvironmentName = Environments.Production
            });
            diagBuilder.WebHost.UseTestServer();
            diagBuilder.Services.AddSingleton<ITraceSessionStore, TestActiveTraceSessionStore>();
            await using WebApplication diagApp = diagBuilder.Build();
            await diagApp.StartAsync();
            MApiSecurityGraph scannedDiag = scanner.Scan(diagApp.Services);
            await diagApp.StopAsync();

            scannedDiag.Posture.HasMuonroiDiagnostics.Should().BeTrue();
        }
    }

    [Fact]
    public async Task CookieSessionAuthAdapter_Supports_Configured_Personas_Applies_Cookies_Csrf_And_Returns_Unsupported()
    {
        CookieSessionAuthAdapter adapter = new()
        {
            CookieName = "sid",
            TenantHeaderName = "X-Tenant",
            ValidCookieFactory = req => $"session-{req.TenantId}-{req.UserId}",
            InsufficientRoleCookieValue = "session-low-priv",
            CrossTenantCookieValue = "session-tenant-b",
            IntraTenantOtherUserCookieValue = "session-user-b",
            ExpiredCookieValue = "session-expired",
            RevokedCookieValue = "session-revoked",
            CsrfHeaderName = "X-CSRF-Token",
            CsrfTokenValue = "csrf-123"
        };

        adapter.SchemeName.Should().Be("CookieSession");
        adapter.SupportsPersona(SecurityPersonaDescriptor.Anonymous).Should().BeTrue();
        adapter.SupportsPersona(SecurityPersonaDescriptor.AuthorizedOwner).Should().BeTrue();
        adapter.SupportsPersona(SecurityPersonaDescriptor.InsufficientPermissionOrRole).Should().BeTrue();
        adapter.SupportsPersona(SecurityPersonaDescriptor.CrossTenantAttacker).Should().BeTrue();
        adapter.SupportsPersona(SecurityPersonaDescriptor.IntraTenantNonOwner).Should().BeTrue();
        adapter.SupportsPersona(SecurityPersonaDescriptor.ExpiredToken).Should().BeTrue();
        adapter.SupportsPersona(SecurityPersonaDescriptor.RevokedToken).Should().BeTrue();
        adapter.SupportsPersona(SecurityPersonaDescriptor.TenantHeaderClaimMismatch).Should().BeTrue();
        adapter.SupportsPersona(SecurityPersonaDescriptor.TamperedAlgorithm).Should().BeFalse();

        // Owner cookie + CSRF + Tenant header
        SecurityAuthEnvelope ownerEnv = await adapter.AuthenticateAsync(CreateAuthRequest(SecurityPersonaDescriptor.AuthorizedOwner));
        ownerEnv.IsSupported.Should().BeTrue();
        ownerEnv.Cookies["sid"].Should().Be("session-tenant-a-user-a");
        ownerEnv.Headers["X-CSRF-Token"].Should().Be("csrf-123");
        ownerEnv.TenantHeaderName.Should().Be("X-Tenant");
        ownerEnv.TenantHeaderValue.Should().Be("tenant-a");

        using HttpRequestMessage ownerReq = new(HttpMethod.Post, "http://localhost/api/orders");
        ownerEnv.ApplyTo(ownerReq);
        ownerReq.Headers.GetValues("Cookie").Single().Should().Be("sid=session-tenant-a-user-a");
        ownerReq.Headers.GetValues("X-CSRF-Token").Single().Should().Be("csrf-123");
        ownerReq.Headers.GetValues("X-Tenant").Single().Should().Be("tenant-a");

        // TamperedAlgorithm returns Unsupported when ForgedCookieValue is not set
        SecurityAuthEnvelope tamperedUnsupported = await adapter.AuthenticateAsync(CreateAuthRequest(SecurityPersonaDescriptor.TamperedAlgorithm));
        tamperedUnsupported.IsSupported.Should().BeFalse();
        tamperedUnsupported.UnsupportedReason.Should().NotBeNullOrWhiteSpace();

        // Setting ForgedCookieValue enables TamperedAlgorithm
        adapter.ForgedCookieValue = "forged-cookie-sig";
        adapter.SupportsPersona(SecurityPersonaDescriptor.TamperedAlgorithm).Should().BeTrue();
        SecurityAuthEnvelope forgedEnv = await adapter.AuthenticateAsync(CreateAuthRequest(SecurityPersonaDescriptor.TamperedAlgorithm));
        forgedEnv.IsSupported.Should().BeTrue();
        forgedEnv.Cookies["sid"].Should().Be("forged-cookie-sig");

        // Single-tenant mode disables multi-tenant personas and omits tenant header
        CookieSessionAuthAdapter singleTenantAdapter = new()
        {
            CookieName = "sid",
            IsSingleTenant = true,
            SessionResolverAsync = (req, _) => Task.FromResult<string?>($"async-session-{req.UserId}"),
            CrossTenantCookieValue = "ignored-in-single-tenant"
        };

        singleTenantAdapter.SupportsPersona(SecurityPersonaDescriptor.AuthorizedOwner).Should().BeTrue();
        singleTenantAdapter.SupportsPersona(SecurityPersonaDescriptor.CrossTenantAttacker).Should().BeFalse();
        singleTenantAdapter.SupportsPersona(SecurityPersonaDescriptor.TenantHeaderClaimMismatch).Should().BeFalse();

        SecurityAuthEnvelope stOwner = await singleTenantAdapter.AuthenticateAsync(CreateAuthRequest(SecurityPersonaDescriptor.AuthorizedOwner));
        stOwner.IsSupported.Should().BeTrue();
        stOwner.Cookies["sid"].Should().Be("async-session-user-a");
        stOwner.TenantHeaderValue.Should().BeNull();

        SecurityAuthEnvelope stCross = await singleTenantAdapter.AuthenticateAsync(CreateAuthRequest(SecurityPersonaDescriptor.CrossTenantAttacker));
        stCross.IsSupported.Should().BeFalse();
    }

    [Fact]
    public async Task ApiKeyAuthAdapter_Supports_Header_And_Query_Modes_And_Filters_Unconfigured_Personas()
    {
        // Header mode
        ApiKeyAuthAdapter headerAdapter = new()
        {
            HeaderName = "X-Custom-Api-Key",
            ValidOwnerKey = "owner-key-1",
            InsufficientScopeKey = "readonly-key-1",
            ExpiredKey = "expired-key-1",
            RevokedKey = "revoked-key-1",
            CrossTenantKey = "tenant-b-key-1",
            IntraTenantOtherUserKey = "user-b-key-1"
        };

        headerAdapter.SchemeName.Should().Be("ApiKey");
        headerAdapter.SupportsPersona(SecurityPersonaDescriptor.Anonymous).Should().BeTrue();
        headerAdapter.SupportsPersona(SecurityPersonaDescriptor.AuthorizedOwner).Should().BeTrue();
        headerAdapter.SupportsPersona(SecurityPersonaDescriptor.InsufficientPermissionOrRole).Should().BeTrue();
        headerAdapter.SupportsPersona(SecurityPersonaDescriptor.ExpiredToken).Should().BeTrue();
        headerAdapter.SupportsPersona(SecurityPersonaDescriptor.RevokedToken).Should().BeTrue();
        headerAdapter.SupportsPersona(SecurityPersonaDescriptor.CrossTenantAttacker).Should().BeTrue();
        headerAdapter.SupportsPersona(SecurityPersonaDescriptor.IntraTenantNonOwner).Should().BeTrue();
        headerAdapter.SupportsPersona(SecurityPersonaDescriptor.TamperedAlgorithm).Should().BeFalse();

        SecurityAuthEnvelope ownerEnv = await headerAdapter.AuthenticateAsync(CreateAuthRequest(SecurityPersonaDescriptor.AuthorizedOwner));
        using HttpRequestMessage headerReq = new(HttpMethod.Get, "http://localhost/api/items");
        ownerEnv.ApplyTo(headerReq);
        headerReq.Headers.GetValues("X-Custom-Api-Key").Single().Should().Be("owner-key-1");
        headerReq.Headers.GetValues("X-Tenant-Id").Single().Should().Be("tenant-a");

        SecurityAuthEnvelope tamperedEnv = await headerAdapter.AuthenticateAsync(CreateAuthRequest(SecurityPersonaDescriptor.TamperedAlgorithm));
        tamperedEnv.IsSupported.Should().BeFalse();

        // Query parameter + single-tenant mode with only ValidOwnerKey configured
        ApiKeyAuthAdapter queryAdapter = new()
        {
            QueryParameterName = "api_key",
            ValidOwnerKey = "q-key-99",
            IsSingleTenant = true
        };

        queryAdapter.SupportsPersona(SecurityPersonaDescriptor.AuthorizedOwner).Should().BeTrue();
        queryAdapter.SupportsPersona(SecurityPersonaDescriptor.ExpiredToken).Should().BeFalse();
        queryAdapter.SupportsPersona(SecurityPersonaDescriptor.CrossTenantAttacker).Should().BeFalse();
        queryAdapter.SupportsPersona(SecurityPersonaDescriptor.TenantHeaderClaimMismatch).Should().BeFalse();

        SecurityAuthEnvelope queryEnv = await queryAdapter.AuthenticateAsync(CreateAuthRequest(SecurityPersonaDescriptor.AuthorizedOwner));
        using HttpRequestMessage queryReq = new(HttpMethod.Get, "http://localhost/api/items?page=1");
        queryEnv.ApplyTo(queryReq);
        queryReq.RequestUri!.OriginalString.Should().Be("http://localhost/api/items?page=1&api_key=q-key-99");
        queryReq.Headers.Contains("X-Api-Key").Should().BeFalse();

        SecurityAuthEnvelope missingExpiredEnv = await queryAdapter.AuthenticateAsync(CreateAuthRequest(SecurityPersonaDescriptor.ExpiredToken));
        missingExpiredEnv.IsSupported.Should().BeFalse();
    }

    [Fact]
    public async Task DelegateAuthAdapter_Supports_Sync_And_Async_Constructors_And_Custom_Persona_Predicate()
    {
        DelegateAuthAdapter syncAdapter = new(
            "CustomHmac",
            req => req.Persona == SecurityPersonaDescriptor.Anonymous
                ? SecurityAuthEnvelope.Anonymous()
                : new SecurityAuthEnvelope
                {
                    Persona = req.Persona,
                    Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["X-Hmac-User"] = req.UserId
                    }
                },
            persona => persona is SecurityPersonaDescriptor.Anonymous or SecurityPersonaDescriptor.AuthorizedOwner);

        syncAdapter.SchemeName.Should().Be("CustomHmac");
        syncAdapter.SupportsPersona(SecurityPersonaDescriptor.AuthorizedOwner).Should().BeTrue();
        syncAdapter.SupportsPersona(SecurityPersonaDescriptor.ExpiredToken).Should().BeFalse();

        SecurityAuthEnvelope syncEnv = await syncAdapter.AuthenticateAsync(CreateAuthRequest(SecurityPersonaDescriptor.AuthorizedOwner));
        syncEnv.Headers["X-Hmac-User"].Should().Be("user-a");

        DelegateAuthAdapter asyncAdapter = new(
            "AsyncCustom",
            (req, _) => Task.FromResult(new SecurityAuthEnvelope
            {
                Persona = req.Persona,
                BearerToken = $"custom-token-{req.UserId}"
            }));

        asyncAdapter.SupportsPersona(SecurityPersonaDescriptor.CrossTenantAttacker).Should().BeTrue();
        SecurityAuthEnvelope asyncEnv = await asyncAdapter.AuthenticateAsync(CreateAuthRequest(SecurityPersonaDescriptor.CrossTenantAttacker));
        asyncEnv.BearerToken.Should().Be("custom-token-user-a");
    }

    [Fact]
    public async Task StandardJwtAuthAdapter_Generates_Valid_HS256_Tokens_And_Handles_All_Personas_PureBcl()
    {
        List<(string Jti, DateTimeOffset ExpiresAt)> revokedTokens = [];

        StandardJwtAuthAdapter adapter = new()
        {
            SigningSecret = "SuperSecret-PureBcl-HS256-Signing-Key-2026!",
            Issuer = "https://auth.example.com",
            Audience = "orders-api",
            TenantClaimType = "org_id",
            RoleClaimType = "roles",
            PermissionClaimType = "scope_perms",
            TenantHeaderName = "X-Org-Id",
            RevokeCallback = (jti, exp) => revokedTokens.Add((jti, exp))
        };

        adapter.SchemeName.Should().Be("JwtBearer");
        adapter.SupportsPersona(SecurityPersonaDescriptor.AuthorizedOwner).Should().BeTrue();
        adapter.SupportsPersona(SecurityPersonaDescriptor.ExpiredToken).Should().BeTrue();
        adapter.SupportsPersona(SecurityPersonaDescriptor.RevokedToken).Should().BeTrue();
        adapter.SupportsPersona(SecurityPersonaDescriptor.TamperedAlgorithm).Should().BeTrue();
        adapter.SupportsPersona(SecurityPersonaDescriptor.TenantHeaderClaimMismatch).Should().BeTrue();
        adapter.SupportsPersona(SecurityPersonaDescriptor.InsufficientPermissionOrRole).Should().BeTrue();
        adapter.SupportsPersona(SecurityPersonaDescriptor.CrossTenantAttacker).Should().BeTrue();
        adapter.SupportsPersona(SecurityPersonaDescriptor.IntraTenantNonOwner).Should().BeTrue();

        // 1. AuthorizedOwner -> valid HS256 JWT with verified signature and claims
        SecurityAuthEnvelope ownerEnv = await adapter.AuthenticateAsync(
            CreateAuthRequest(SecurityPersonaDescriptor.AuthorizedOwner, roles: ["Admin", "Manager"], permissions: ["Orders.Write"]));

        ownerEnv.IsSupported.Should().BeTrue();
        ownerEnv.BearerToken.Should().NotBeNullOrWhiteSpace();
        ownerEnv.TenantHeaderName.Should().Be("X-Org-Id");
        ownerEnv.TenantHeaderValue.Should().Be("tenant-a");

        string[] parts = ownerEnv.BearerToken!.Split('.');
        parts.Should().HaveCount(3);

        // Cryptographically verify HS256 signature using pure BCL HMACSHA256
        byte[] expectedSig = HMACSHA256.HashData(
            Encoding.UTF8.GetBytes(adapter.SigningSecret),
            Encoding.UTF8.GetBytes($"{parts[0]}.{parts[1]}"));
        string expectedSigB64Url = Convert.ToBase64String(expectedSig).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        parts[2].Should().Be(expectedSigB64Url);

        using JsonDocument headerDoc = JsonDocument.Parse(Base64UrlDecodeToString(parts[0]));
        headerDoc.RootElement.GetProperty("alg").GetString().Should().Be("HS256");
        headerDoc.RootElement.GetProperty("typ").GetString().Should().Be("JWT");

        using JsonDocument payloadDoc = JsonDocument.Parse(Base64UrlDecodeToString(parts[1]));
        payloadDoc.RootElement.GetProperty("sub").GetString().Should().Be("user-a");
        payloadDoc.RootElement.GetProperty("iss").GetString().Should().Be("https://auth.example.com");
        payloadDoc.RootElement.GetProperty("aud").GetString().Should().Be("orders-api");
        payloadDoc.RootElement.GetProperty("org_id").GetString().Should().Be("tenant-a");
        payloadDoc.RootElement.GetProperty("roles").EnumerateArray().Select(e => e.GetString())
            .Should().BeEquivalentTo(new[] { "Admin", "Manager" });
        payloadDoc.RootElement.GetProperty("scope_perms").GetString().Should().Be("Orders.Write");
        payloadDoc.RootElement.GetProperty("exp").GetInt64().Should().BeGreaterThan(DateTimeOffset.UtcNow.ToUnixTimeSeconds());

        using HttpRequestMessage bearerReq = new(HttpMethod.Get, "http://localhost/api/orders");
        ownerEnv.ApplyTo(bearerReq);
        bearerReq.Headers.Authorization!.Scheme.Should().Be("Bearer");
        bearerReq.Headers.Authorization.Parameter.Should().Be(ownerEnv.BearerToken);
        bearerReq.Headers.GetValues("X-Org-Id").Single().Should().Be("tenant-a");

        // 2. ExpiredToken -> exp in the past
        SecurityAuthEnvelope expiredEnv = await adapter.AuthenticateAsync(CreateAuthRequest(SecurityPersonaDescriptor.ExpiredToken));
        using JsonDocument expiredPayload = JsonDocument.Parse(Base64UrlDecodeToString(expiredEnv.BearerToken!.Split('.')[1]));
        expiredPayload.RootElement.GetProperty("exp").GetInt64().Should().BeLessThan(DateTimeOffset.UtcNow.ToUnixTimeSeconds());

        // 3. TamperedAlgorithm -> alg: none and empty signature
        SecurityAuthEnvelope tamperedEnv = await adapter.AuthenticateAsync(CreateAuthRequest(SecurityPersonaDescriptor.TamperedAlgorithm));
        string[] tamperedParts = tamperedEnv.BearerToken!.Split('.');
        tamperedParts.Should().HaveCount(3);
        tamperedParts[2].Should().BeEmpty();
        using JsonDocument tamperedHeader = JsonDocument.Parse(Base64UrlDecodeToString(tamperedParts[0]));
        tamperedHeader.RootElement.GetProperty("alg").GetString().Should().Be("none");

        // 4. RevokedToken -> invokes RevokeCallback and sets RevocationRegisteredInStore
        SecurityAuthEnvelope revokedEnv = await adapter.AuthenticateAsync(CreateAuthRequest(SecurityPersonaDescriptor.RevokedToken));
        revokedEnv.RevocationRegisteredInStore.Should().BeTrue();
        revokedTokens.Should().ContainSingle(r => r.Jti == revokedEnv.TokenIdentifier);

        // 5. InsufficientPermissionOrRole -> omits required roles and permissions
        SecurityAuthEnvelope lowPrivEnv = await adapter.AuthenticateAsync(
            CreateAuthRequest(SecurityPersonaDescriptor.InsufficientPermissionOrRole, roles: ["Admin"], permissions: ["Orders.Write"]));
        using JsonDocument lowPrivPayload = JsonDocument.Parse(Base64UrlDecodeToString(lowPrivEnv.BearerToken!.Split('.')[1]));
        lowPrivPayload.RootElement.TryGetProperty("roles", out _).Should().BeFalse();
        lowPrivPayload.RootElement.TryGetProperty("scope_perms", out _).Should().BeFalse();

        // 6. TenantHeaderClaimMismatch -> claim TenantA vs header TenantB
        SecurityAuthEnvelope mismatchEnv = await adapter.AuthenticateAsync(
            CreateAuthRequest(SecurityPersonaDescriptor.TenantHeaderClaimMismatch, tenantId: "tenant-a", headerTenantId: "tenant-b"));
        mismatchEnv.ClaimTenantId.Should().Be("tenant-a");
        mismatchEnv.TenantHeaderValue.Should().Be("tenant-b");

        // 7. Single-tenant mode without RevokeCallback and with IncludeAlgNoneProbe=false
        StandardJwtAuthAdapter singleTenantJwt = new()
        {
            IsSingleTenant = true,
            IncludeAlgNoneProbe = false,
            RevokeCallback = null
        };

        singleTenantJwt.SupportsPersona(SecurityPersonaDescriptor.CrossTenantAttacker).Should().BeFalse();
        singleTenantJwt.SupportsPersona(SecurityPersonaDescriptor.TenantHeaderClaimMismatch).Should().BeFalse();
        singleTenantJwt.SupportsPersona(SecurityPersonaDescriptor.RevokedToken).Should().BeFalse();
        singleTenantJwt.SupportsPersona(SecurityPersonaDescriptor.TamperedAlgorithm).Should().BeFalse();

        SecurityAuthEnvelope stOwner = await singleTenantJwt.AuthenticateAsync(CreateAuthRequest(SecurityPersonaDescriptor.AuthorizedOwner));
        stOwner.IsSupported.Should().BeTrue();
        stOwner.TenantHeaderValue.Should().BeNull();
        using JsonDocument stPayload = JsonDocument.Parse(Base64UrlDecodeToString(stOwner.BearerToken!.Split('.')[1]));
        stPayload.RootElement.TryGetProperty("tenant_id", out _).Should().BeFalse();

        (await singleTenantJwt.AuthenticateAsync(CreateAuthRequest(SecurityPersonaDescriptor.RevokedToken))).IsSupported.Should().BeFalse();
        (await singleTenantJwt.AuthenticateAsync(CreateAuthRequest(SecurityPersonaDescriptor.TamperedAlgorithm))).IsSupported.Should().BeFalse();
    }

    [Fact]
    public async Task Orchestrator_Stores_Profile_And_AuthAdapter_Into_HostContext_Properties()
    {
        ApiKeyAuthAdapter adapter = new() { ValidOwnerKey = "k-1", IsSingleTenant = true };
        MuonroiSecurityTestOptions options = new()
        {
            Profile = SecurityAuditProfile.SingleTenant,
            AuthAdapter = adapter,
            EnableBoundaryValidationRunner = false,
            EnableBehavioralAuthVerification = true
        };

        await using MuonroiSecurityWebAppFactory<ProtectedCookieMiddlewareStartup> factory = new(options);
        SecurityAuditOrchestrator orchestrator = factory.Services.GetRequiredService<SecurityAuditOrchestrator>();

        MSecurityAuditReport report = await orchestrator.RunAuditAsync(factory, options);

        report.HasBlockingFailures.Should().BeFalse();
        factory.Properties["Muonroi.SecurityTesting.AuditProfile"].Should().Be(SecurityAuditProfile.SingleTenant);
        factory.Properties["Muonroi.SecurityTesting.AuthAdapter"].Should().BeSameAs(adapter);
    }

    private static SecurityPersonaAuthRequest CreateAuthRequest(
        SecurityPersonaDescriptor persona,
        string tenantId = "tenant-a",
        string? headerTenantId = null,
        string userId = "user-a",
        string[]? roles = null,
        string[]? permissions = null)
    {
        return new SecurityPersonaAuthRequest
        {
            Persona = persona,
            TenantId = tenantId,
            HeaderTenantId = headerTenantId ?? tenantId,
            UserId = userId,
            HostServices = new ServiceCollection().BuildServiceProvider(),
            Endpoint = new MApiSecurityEndpointNode
            {
                EndpointId = "POST /api/orders",
                Transport = new MApiTransportMetadata
                {
                    HttpMethod = "POST",
                    RouteTemplate = "/api/orders"
                },
                EndpointAuth = new MEndpointAuthMetadata
                {
                    HasAuthorizeAttribute = true,
                    Roles = roles ?? [],
                    Permissions = (permissions ?? [])
                        .Select(static p => new MPermissionRequirementDescriptor
                        {
                            PermissionName = p,
                            SourceAttribute = "Test"
                        })
                        .ToArray()
                }
            }
        };
    }

    private static string Base64UrlDecodeToString(string input)
    {
        string padded = input.Replace('-', '+').Replace('_', '/');
        switch (padded.Length % 4)
        {
            case 2:
                padded += "==";
                break;
            case 3:
                padded += "=";
                break;
        }

        return Encoding.UTF8.GetString(Convert.FromBase64String(padded));
    }

    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
    private sealed class RequireCustomSessionAttribute : Attribute
    {
    }

    private sealed class CustomSessionActionFilter : IActionFilter
    {
        public void OnActionExecuting(ActionExecutingContext context)
        {
        }

        public void OnActionExecuted(ActionExecutedContext context)
        {
        }
    }

    [ApiController]
    [Route("api/private/orders")]
    public sealed class PrivateOrdersNoAuthorizeController : ControllerBase
    {
        [HttpGet("{id:guid}")]
        public IActionResult GetOrder(Guid id) => Ok(new { id });

        [HttpPost]
        public IActionResult CreateOrder([FromBody] object? payload) => Ok(new { created = true, payload });
    }

    [ApiController]
    [Route("api/open")]
    public sealed class OpenLeakController : ControllerBase
    {
        [HttpGet("leak")]
        public IActionResult Leak() => Ok(new { leaked = true });
    }

    [ApiController]
    [Route("api/cookie-health")]
    public sealed class CookieAppHealthController : ControllerBase
    {
        [HttpGet]
        [MPublicEndpoint("Health check")]
        public IActionResult Health() => Ok(new { status = "ok" });
    }

    [ApiController]
    [Route("api/custom-gate")]
    public sealed class CustomGateController : ControllerBase
    {
        [HttpGet("session")]
        [RequireCustomSession]
        public IActionResult WithCustomAttribute() => Ok(new { ok = true });

        [HttpGet("filtered")]
        [TypeFilter(typeof(CustomSessionActionFilter))]
        public IActionResult WithCustomFilter() => Ok(new { ok = true });

        [HttpGet("plain")]
        public IActionResult PlainEndpoint() => Ok(new { ok = true });

        [HttpGet("anon")]
        [AllowAnonymous]
        public IActionResult AnonymousWithoutPublicAttr() => Ok(new { ok = true });
    }

    public sealed class ProtectedCookieMiddlewareStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            ConfigureExplicitControllers(
                services,
                typeof(PrivateOrdersNoAuthorizeController),
                typeof(CookieAppHealthController));
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.Use(async (context, next) =>
            {
                if (context.Request.Path.StartsWithSegments("/api/private", StringComparison.OrdinalIgnoreCase)
                    && (!context.Request.Cookies.TryGetValue("sid", out string? sid) || sid != "valid-session"))
                {
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    return;
                }

                await next().ConfigureAwait(false);
            });
            app.UseEndpoints(static endpoints => endpoints.MapControllers());
        }
    }

    public sealed class MixedCookieMiddlewareStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            ConfigureExplicitControllers(
                services,
                typeof(PrivateOrdersNoAuthorizeController),
                typeof(OpenLeakController),
                typeof(CookieAppHealthController));
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.Use(async (context, next) =>
            {
                if (context.Request.Path.StartsWithSegments("/api/private", StringComparison.OrdinalIgnoreCase)
                    && (!context.Request.Cookies.TryGetValue("sid", out string? sid) || sid != "valid-session"))
                {
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    return;
                }

                await next().ConfigureAwait(false);
            });
            app.UseEndpoints(static endpoints => endpoints.MapControllers());
        }
    }

    public sealed class CustomGateStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            ConfigureExplicitControllers(services, typeof(CustomGateController));
            services.AddAuthorization();
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseAuthorization();
            app.UseEndpoints(static endpoints => endpoints.MapControllers());
        }
    }

    private static void ConfigureExplicitControllers(IServiceCollection services, params Type[] controllerTypes)
    {
        IMvcBuilder mvc = services.AddControllers();
        mvc.ConfigureApplicationPartManager(apm =>
        {
            apm.ApplicationParts.Clear();
            apm.ApplicationParts.Add(new AssemblyPart(typeof(AuthAdapterAndZeroNoiseTests).Assembly));

            foreach (ControllerFeatureProvider existing in apm.FeatureProviders.OfType<ControllerFeatureProvider>().ToList())
            {
                apm.FeatureProviders.Remove(existing);
            }

            apm.FeatureProviders.Add(new ScopedControllerFeatureProvider(controllerTypes));
        });
    }

    private sealed class ScopedControllerFeatureProvider(params Type[] controllerTypes) : ControllerFeatureProvider
    {
        private readonly HashSet<Type> _allowed = [.. controllerTypes];

        protected override bool IsController(TypeInfo typeInfo)
            => _allowed.Contains(typeInfo.AsType());
    }

    private sealed class TestActiveTraceSessionStore : ITraceSessionStore
    {
        public Task SaveAsync(MTraceSessionRecord session, TimeSpan? ttl = null, CancellationToken ct = default)
            => Task.CompletedTask;

        public Task<MTraceSessionRecord?> GetAsync(string sessionId, string? tenantId, CancellationToken ct = default)
            => Task.FromResult<MTraceSessionRecord?>(null);

        public Task<IReadOnlyList<MTraceSessionRecord>> QueryByTenantAsync(
            string tenantId,
            DateTime from,
            DateTime to,
            int maxResults = 100,
            CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<MTraceSessionRecord>>([]);
    }

    [Fact]
    public void StaticPolicyAuditor_AllowAnonymousWithoutMPublicEndpoint_IsProfileAware()
    {
        MApiSecurityGraph graph = new()
        {
            ApplicationName = "NonMuonroiEnterpriseApi",
            Posture = new MApiRuntimePostureMetadata
            {
                EnvironmentName = "Production",
                SwaggerExposedPublicly = false,
                DeepTraceHeaderAllowedInNonDevelopment = false,
                RequireTenantClaimForAuthenticatedUser = true,
                HasMuonroiDiagnostics = false
            },
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/catalog/public-feed",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/v1/catalog/public-feed"
                    },
                    EndpointAuth = new MEndpointAuthMetadata
                    {
                        HasAllowAnonymous = true,
                        HasPublicEndpointAttribute = false,
                        HasAuthorizeAttribute = false
                    }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/unprotected",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/v1/unprotected"
                    },
                    EndpointAuth = new MEndpointAuthMetadata
                    {
                        HasAllowAnonymous = false,
                        HasPublicEndpointAttribute = false,
                        HasAuthorizeAttribute = false
                    }
                }
            ]
        };

        StaticPolicyAuditor auditor = new();

        IReadOnlyList<MSecurityFinding> standardFindings = auditor.Audit(
            graph,
            new MuonroiSecurityTestOptions { Profile = SecurityAuditProfile.StandardAspNetCore });
        standardFindings.Where(f => f.RuleId == MSecurityRuleIds.MSEC001).Select(f => f.EndpointId)
            .Should().Equal("GET /api/v1/unprotected");

        IReadOnlyList<MSecurityFinding> singleTenantFindings = auditor.Audit(
            graph,
            new MuonroiSecurityTestOptions { Profile = SecurityAuditProfile.SingleTenant });
        singleTenantFindings.Where(f => f.RuleId == MSecurityRuleIds.MSEC001).Select(f => f.EndpointId)
            .Should().Equal("GET /api/v1/unprotected");

        IReadOnlyList<MSecurityFinding> enterpriseFindings = auditor.Audit(
            graph,
            new MuonroiSecurityTestOptions { Profile = SecurityAuditProfile.MuonroiEnterprise });
        enterpriseFindings.Where(f => f.RuleId == MSecurityRuleIds.MSEC001).Select(f => f.EndpointId)
            .Should().Equal("GET /api/v1/catalog/public-feed", "GET /api/v1/unprotected");
    }

    [Fact]
    public void MuonroiSecurityHostCustomizer_PreservesThirdPartyLogBackgroundProcessor()
    {
        ServiceCollection services = new();
        services.AddSingleton<IHostedService, ExternalVendor.Logging.LogBackgroundProcessor>();

        MuonroiSecurityHostCustomizer customizer = new();
        customizer.ConfigureTestServices(services, new Dictionary<string, object?>());

        services.Should().Contain(
            d => d.ServiceType == typeof(IHostedService)
                && d.ImplementationType == typeof(ExternalVendor.Logging.LogBackgroundProcessor),
            "third-party hosted services named LogBackgroundProcessor outside Muonroi.* namespaces must not be removed");
    }
}
