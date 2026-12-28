using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Enterprise.Auth;
using Muonroi.SecurityTesting.Enterprise.Execution;
using Muonroi.SecurityTesting.Enterprise.Iast;
using Muonroi.SecurityTesting.Enterprise.Iast.Probes;
using Muonroi.SecurityTesting.Enterprise.Options;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Enterprise.Tests;

/// <summary>
/// Aspect 3 Wave 3.2 Enterprise regression tests covering:
/// 1. GAP 117-1 (P0 Proof): <c>MSEC109</c> download path traversal requires bound string parameter,
///    response differing from clean control, AND concrete target/planted-canary file marker.
/// 2. GAP 112-3: Per-token rights cache isolation, numeric bitmask permission claim decoding,
///    and <c>TokenPermissionClaims</c> / <c>RequiredEndpointRights</c> evidence.
/// 3. Workstream B: Regex-to-sample synthesis (12-digit ID, <c>dd/MM/yyyy</c>, 20-char key, enum alternation)
///    and 400 validation body self-healing repair loop.
/// 4. Graph-derived <c>ExtractPrimaryResourceSegment</c> using sibling route prefix topology without word lists.
/// </summary>
public sealed class Aspect3Wave32ReachAndProofTests
{
    // =========================================================================
    // GAP 117-1 Variant: ID-only download + unknown query params returning binary PNG containing ".." -> 0 findings
    // =========================================================================

    [Fact]
    public async Task Gap117_1_Variant_IdOnlyDownloadWithBinaryPngContainingDotDot_EmitsZeroFindings_AndTraversalPayloadNotBound()
    {
        FileUploadPathTraversalProbe probe = new();
        // Raw PNG-like bytes deliberately containing 0x2E 0x2E ("..") that previously caused false MSEC109 Critical!
        byte[] fakePngWithDotDot = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x2E, 0x2E, 0x2F, 0x00, 0x49, 0x45, 0x4E, 0x44];

        await using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();
        using HttpClient client = new(new DelegateHandler((_, _) =>
        {
            HttpResponseMessage resp = new(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(fakePngWithDotDot)
            };
            resp.Content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            return Task.FromResult(resp);
        }))
        { BaseAddress = new Uri("http://localhost") };

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "OqtaneFileDownloadVariant",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/File/download/{id}",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/File/download/{id}",
                        ControllerTypeName = "FileController",
                        ActionMethodName = "DownloadInline",
                        Parameters =
                        [
                            new MApiParameterDescriptor { Name = "id", Source = "Route", TypeName = "System.Int32" }
                        ]
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAllowAnonymous = true }
                }
            ]
        };

        SecurityIastProbeResult result = await probe.ProbeAsync(new SecurityScenarioContext
        {
            HostContext = new DelegateHostContext(sp, () => client),
            Graph = graph,
            Client = client,
            SeededEntityIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["File"] = "1" }
        });

        result.Findings.Should().BeEmpty(
            "GAP 117-1: DownloadInline(int id) does not bind any string file/path parameter and must NEVER emit MSEC109");
        result.OracleVerifications.Should().Contain(
            static v => v.RuleId == MSecurityRuleIds.MSEC109
                && v.Outcome == "NotEvaluated"
                && v.Reason == "TraversalPayloadNotBound");
    }

    // =========================================================================
    // GAP 117-1 Variant 2: Bound string param ignoring payload (same response as control) -> 0 findings
    // =========================================================================

    [Fact]
    public async Task Gap117_1_Variant_BoundParamReturningIdenticalResponseToControl_EmitsZeroFindings_AndResponseEqualsControl()
    {
        FileUploadPathTraversalProbe probe = new();
        await using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();
        using HttpClient client = new(new DelegateHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("static-fallback-payload-with..dots", Encoding.UTF8, "text/plain")
            })))
        { BaseAddress = new Uri("http://localhost") };

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "StaticFileControlVariant",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/File/static",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "GET",
                        RouteTemplate = "/api/File/static",
                        ControllerTypeName = "FileController",
                        ActionMethodName = "GetStatic",
                        Parameters =
                        [
                            new MApiParameterDescriptor { Name = "fileName", Source = "Query", TypeName = "System.String" }
                        ]
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAllowAnonymous = true }
                }
            ]
        };

        SecurityIastProbeResult result = await probe.ProbeAsync(new SecurityScenarioContext
        {
            HostContext = new DelegateHostContext(sp, () => client),
            Graph = graph,
            Client = client
        });

        result.Findings.Should().BeEmpty(
            "GAP 117-1: identical response bytes to the clean control request must NEVER emit MSEC109 Critical");
        result.OracleVerifications.Should().Contain(
            static v => v.RuleId == MSecurityRuleIds.MSEC109
                && v.Outcome == "NotEvaluated"
                && v.Reason == "ResponseEqualsControl");
    }

    // =========================================================================
    // GAP 117-1 Control: Vulnerable Path.Combine(root, fileName) reading scanner-planted canary -> MSEC109 Critical
    // =========================================================================

    [Fact]
    public async Task Gap117_1_Control_VulnerablePathCombineEndpoint_ReadsScannerPlantedCanary_EmitsMsec109CriticalWithMarker()
    {
        string tempParent = Path.Combine(Path.GetTempPath(), $"msec109_ctrl_{Guid.NewGuid():N}");
        string appRoot = Path.Combine(tempParent, "app_root");
        Directory.CreateDirectory(appRoot);

        try
        {
            ServiceCollection services = new();
            services.AddSingleton<IWebHostEnvironment>(new StubWebHostEnvironment(appRoot));
            await using ServiceProvider sp = services.BuildServiceProvider();

            using HttpClient client = new(new DelegateHandler((req, _) =>
            {
                string query = req.RequestUri?.Query ?? string.Empty;
                string? fileName = null;
                foreach (string part in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
                {
                    string[] kv = part.Split('=', 2);
                    if (kv.Length == 2 && string.Equals(kv[0], "fileName", StringComparison.OrdinalIgnoreCase))
                    {
                        fileName = Uri.UnescapeDataString(kv[1]);
                    }
                }

                if (string.IsNullOrWhiteSpace(fileName))
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest));
                }

                // Intentionally vulnerable Path.Combine without canonical root-prefix check!
                string fullPath = Path.GetFullPath(Path.Combine(appRoot, fileName));
                if (!File.Exists(fullPath))
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
                }

                string content = File.ReadAllText(fullPath, Encoding.UTF8);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(content, Encoding.UTF8, "text/plain")
                });
            }))
            { BaseAddress = new Uri("http://localhost") };

            MApiSecurityGraph graph = new()
            {
                ApplicationName = "VulnerableDownloadControl",
                Endpoints =
                [
                    new MApiSecurityEndpointNode
                    {
                        EndpointId = "GET /api/File/download",
                        Transport = new MApiTransportMetadata
                        {
                            HttpMethod = "GET",
                            RouteTemplate = "/api/File/download",
                            ControllerTypeName = "FileController",
                            ActionMethodName = "Download",
                            Parameters =
                            [
                                new MApiParameterDescriptor { Name = "fileName", Source = "Query", TypeName = "System.String" }
                            ]
                        },
                        EndpointAuth = new MEndpointAuthMetadata { HasAllowAnonymous = true }
                    }
                ]
            };

            FileUploadPathTraversalProbe probe = new();
            SecurityIastProbeResult result = await probe.ProbeAsync(new SecurityScenarioContext
            {
                HostContext = new DelegateHostContext(sp, () => client),
                Graph = graph,
                Client = client
            });

            MSecurityFinding finding = result.Findings.Should()
                .ContainSingle(static f => f.RuleId == MSecurityRuleIds.MSEC109 && f.Severity == MSecuritySeverity.Critical)
                .Subject;

            finding.Evidence.Should().Contain("DiffersFromControl=True");
            finding.Evidence.Should().Contain("ProofMarker=PlantedCanary:MUONROI_MSEC109_CANARY_");
        }
        finally
        {
            if (Directory.Exists(tempParent))
            {
                Directory.Delete(tempParent, recursive: true);
            }
        }
    }

    // =========================================================================
    // GAP 112-3: Per-Token Rights Isolation + Bitmask JWT Decoding + TokenPermissionClaims vs RequiredEndpointRights
    // =========================================================================

    [Fact]
    public async Task Gap112_3_DecodesNumericBitmaskPerSentToken_SuppressesHeldRight_AndLogsTokenClaimsNextToRequiredRight()
    {
        BitmaskPerEndpointAuthAdapter adapter = new();
        EnterpriseSecurityAuditOptions options = CreateOptions(adapter);
        StatefulCrudAttackRunner runner = CreateRunner(options);

        await using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();
        DelegateHostContext host = new(sp, () => new HttpClient(new DelegateHandler((req, _) =>
        {
            if (req.Headers.Authorization is null)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"ok":true}""", Encoding.UTF8, "application/json")
            });
        }))
        { BaseAddress = new Uri("http://localhost") });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "Gap112_3_BitmaskApp",
            Endpoints =
            [
                // Endpoint 1: token carries permission=8 (Auth_GetRoles) -> populates cache for first token.
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/auth/roles",
                    Transport = new MApiTransportMetadata { HttpMethod = "GET", RouteTemplate = "/api/auth/roles" },
                    EndpointAuth = new MEndpointAuthMetadata
                    {
                        HasAuthorizeAttribute = true,
                        Permissions =
                        [
                            new MPermissionRequirementDescriptor
                            {
                                PermissionName = "Auth_GetRoles",
                                BitmaskValue = 8,
                                SourceAttribute = "PermissionAttribute"
                            }
                        ]
                    }
                },
                // Endpoint 2: token ACTUALLY sent carries permission=16 (CRM_Ticket_Assign) -> MUST suppress!
                new MApiSecurityEndpointNode
                {
                    EndpointId = "PUT /CRM/chatbot/support/tickets/{ticketId:long}/assign",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "PUT",
                        RouteTemplate = "/CRM/chatbot/support/tickets/{ticketId:long}/assign"
                    },
                    EndpointAuth = new MEndpointAuthMetadata
                    {
                        HasAuthorizeAttribute = true,
                        Permissions =
                        [
                            new MPermissionRequirementDescriptor
                            {
                                PermissionName = "CRM_Ticket_Assign",
                                BitmaskValue = 16,
                                SourceAttribute = "PermissionAttribute"
                            }
                        ]
                    }
                },
                // Endpoint 3: token carries permission=8, endpoint requires bit=32 (CRM_Admin_Purge), vulnerable 200 -> MSEC102 with both claims!
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /CRM/admin/purge",
                    Transport = new MApiTransportMetadata { HttpMethod = "POST", RouteTemplate = "/CRM/admin/purge" },
                    EndpointAuth = new MEndpointAuthMetadata
                    {
                        HasAuthorizeAttribute = true,
                        Permissions =
                        [
                            new MPermissionRequirementDescriptor
                            {
                                PermissionName = "CRM_Admin_Purge",
                                BitmaskValue = 32,
                                SourceAttribute = "PermissionAttribute"
                            }
                        ]
                    }
                }
            ]
        };

        StatefulCrudAttackRunSummary summary = await runner.RunAsync(host, graph, CancellationToken.None);

        summary.Findings.Should().NotContain(
            static f => f.RuleId == MSecurityRuleIds.MSEC102
                && f.EndpointId == "PUT /CRM/chatbot/support/tickets/{ticketId:long}/assign",
            "GAP 112-3: sent token carries numeric bitmask 16 matching CRM_Ticket_Assign (bit=16), never poisoned by earlier token bitmask 8");

        summary.OracleVerifications.Should().Contain(
            static v => v.RuleId == MSecurityRuleIds.MSEC102
                && v.EndpointId == "PUT /CRM/chatbot/support/tickets/{ticketId:long}/assign"
                && v.Outcome == "NotEvaluated"
                && v.Reason == "PersonaHoldsRequiredRight"
                && (v.Details ?? string.Empty).Contains("TokenPermissionClaims=[permission=16]", StringComparison.Ordinal)
                && (v.Details ?? string.Empty).Contains("RequiredEndpointRights=[CRM_Ticket_Assign(bit=16)]", StringComparison.Ordinal));

        MSecurityFinding purgeFinding = summary.Findings.Should()
            .Contain(static f => f.RuleId == MSecurityRuleIds.MSEC102 && f.EndpointId == "POST /CRM/admin/purge")
            .Which;

        purgeFinding.Evidence.Should().Contain("TokenPermissionClaims=[permission=8]");
        purgeFinding.Evidence.Should().Contain("RequiredEndpointRights=[CRM_Admin_Purge(bit=32)]");
    }

    // =========================================================================
    // Workstream B: General Regex-to-Sample Synthesizer & 400 Validation Body Repair Loop
    // =========================================================================

    [Theory]
    [InlineData(@"^\d{12}$", 12)]
    [InlineData(@"^[0-9]{12}$", 12)]
    [InlineData(@"^\d{2}/\d{2}/\d{4}$", 10)]
    [InlineData(@"^[A-Z0-9]{20}$", 20)]
    [InlineData(@"^(Male|Female|Other)$", 4)]
    public void WorkstreamB_EnsureMatchesRegexConstraint_SynthesizesValidSamplesForValidatorPatterns(
        string pattern,
        int expectedLength)
    {
        string generated = EndpointPayloadSynthesizer.EnsureMatchesRegexConstraint("bad-value", pattern, null, null);
        Regex.IsMatch(generated, pattern).Should().BeTrue($"generated value '{generated}' must match validator regex '{pattern}'");
        generated.Length.Should().Be(expectedLength);
    }

    [Fact]
    public async Task WorkstreamB_ValidationRepairLoop_Heals12DigitId_DdMmYyyyDate_EnumList_NumericRange_And20CharKeyFrom400Body()
    {
        bool healedRequestSucceeded = false;
        List<string> observedBodies = [];
        string lastObservedErrors = "<none>";
        SimpleOwnerAdapter adapter = new();
        EnterpriseSecurityAuditOptions options = CreateOptions(adapter);
        StatefulCrudAttackRunner runner = CreateRunner(options);

        await using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();
        DelegateHostContext host = new(sp, () => new HttpClient(new DelegateHandler(async (req, ct) =>
        {
            if (!req.Headers.TryGetValues("X-Test-User", out _))
            {
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            }

            string rawBody = req.Content is not null ? await req.Content.ReadAsStringAsync(ct) : "{}";
            observedBodies.Add(rawBody);
            using JsonDocument doc = JsonDocument.Parse(rawBody);
            JsonElement root = doc.RootElement;

            static bool TryGetPropCI(JsonElement obj, string name, out JsonElement value)
            {
                foreach (JsonProperty p in obj.EnumerateObject())
                {
                    if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
                    {
                        value = p.Value;
                        return true;
                    }
                }

                value = default;
                return false;
            }

            Dictionary<string, string[]> errors = new(StringComparer.OrdinalIgnoreCase);

            string? citizenId = TryGetPropCI(root, "citizenId", out JsonElement cEl) && cEl.ValueKind == JsonValueKind.String ? cEl.GetString() : null;
            if (string.IsNullOrWhiteSpace(citizenId) || !Regex.IsMatch(citizenId, @"^\d{12}$"))
            {
                errors["citizenId"] = ["CitizenId must be 12 digits"];
            }

            string? birthDate = TryGetPropCI(root, "birthDate", out JsonElement bEl) && bEl.ValueKind == JsonValueKind.String ? bEl.GetString() : null;
            if (string.IsNullOrWhiteSpace(birthDate) || !Regex.IsMatch(birthDate, @"^\d{2}/\d{2}/\d{4}$"))
            {
                errors["birthDate"] = ["BirthDate must use format dd/MM/yyyy"];
            }

            string? gender = TryGetPropCI(root, "gender", out JsonElement gEl) && gEl.ValueKind == JsonValueKind.String ? gEl.GetString() : null;
            if (gender is not ("Male" or "Female" or "Other"))
            {
                errors["gender"] = ["Gender must be one of: Male, Female, Other"];
            }

            decimal taxRate = TryGetPropCI(root, "taxRate", out JsonElement tEl) && tEl.ValueKind == JsonValueKind.Number && tEl.TryGetDecimal(out decimal tr) ? tr : -1m;
            if (taxRate < 0m || taxRate > 100m)
            {
                errors["taxRate"] = ["TaxRate must be between 0 and 100"];
            }

            string? licenseKey = TryGetPropCI(root, "licenseKey", out JsonElement lEl) && lEl.ValueKind == JsonValueKind.String ? lEl.GetString() : null;
            if (string.IsNullOrWhiteSpace(licenseKey) || licenseKey.Length != 20)
            {
                errors["licenseKey"] = ["LicenseKey must be 20 characters"];
            }

            if (errors.Count > 0)
            {
                string errJson = JsonSerializer.Serialize(new { errors });
                lastObservedErrors = errJson;
                return new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent(errJson, Encoding.UTF8, "application/json")
                };
            }

            healedRequestSucceeded = true;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"id":"11111111-1111-1111-1111-111111111111"}""", Encoding.UTF8, "application/json")
            };
        }))
        { BaseAddress = new Uri("http://localhost") });

        MApiSecurityGraph graph = new()
        {
            ApplicationName = "WorkstreamBRepairApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "POST /api/v1/citizens",
                    Transport = new MApiTransportMetadata
                    {
                        HttpMethod = "POST",
                        RouteTemplate = "/api/v1/citizens",
                        RequestBodyTypeName = typeof(CitizenRepairDto).AssemblyQualifiedName
                    },
                    EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true }
                }
            ]
        };

        _ = await runner.RunAsync(host, graph, CancellationToken.None);

        healedRequestSucceeded.Should().BeTrue(
            $"Workstream B: 400 validation repair loop must heal all 5 fields; BodiesCount={observedBodies.Count}; Bodies=[{string.Join(" | ", observedBodies.Take(4))}]; LastErrors={lastObservedErrors}");
    }

    // =========================================================================
    // Graph-Derived ExtractPrimaryResourceSegment (no static word list!)
    // =========================================================================

    [Fact]
    public void GraphDerived_ExtractPrimaryResourceSegment_StepsBackUsingSiblingRoutePrefixTopologyWithoutWordList()
    {
        MApiSecurityGraph graph = new()
        {
            ApplicationName = "GraphPrefixApp",
            Endpoints =
            [
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/custom/widget-box/alpha",
                    Transport = new MApiTransportMetadata { HttpMethod = "GET", RouteTemplate = "/api/v1/custom/widget-box/alpha" }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/custom/widget-box/beta",
                    Transport = new MApiTransportMetadata { HttpMethod = "GET", RouteTemplate = "/api/v1/custom/widget-box/beta" }
                },
                new MApiSecurityEndpointNode
                {
                    EndpointId = "GET /api/v1/custom/widget-box/{id}",
                    Transport = new MApiTransportMetadata { HttpMethod = "GET", RouteTemplate = "/api/v1/custom/widget-box/{id}" }
                }
            ]
        };

        // "alpha" is NOT in any static word list — stepping back to "widget-box" comes purely from graph sibling topology!
        string? primary = StatefulCrudAttackRunner.ExtractPrimaryResourceSegment("/api/v1/custom/widget-box/alpha", graph);
        primary.Should().Be("widget-box");
    }

    // =========================================================================
    // Helpers
    // =========================================================================

    private sealed class CitizenRepairDto
    {
        public string CitizenId { get; set; } = string.Empty;
        public string BirthDate { get; set; } = string.Empty;
        public string Gender { get; set; } = string.Empty;
        public decimal TaxRate { get; set; } = 500m;
        public string LicenseKey { get; set; } = string.Empty;
    }

    private static string BuildUnsignedJwt(object payload)
    {
        static string B64Url(string text) =>
            Convert.ToBase64String(Encoding.UTF8.GetBytes(text))
                .TrimEnd('=').Replace('+', '-').Replace('/', '_');

        string header = B64Url("""{"alg":"HS256","typ":"JWT"}""");
        string body = B64Url(JsonSerializer.Serialize(payload));
        return $"{header}.{body}.sig";
    }

    private static EnterpriseSecurityAuditOptions CreateOptions(ISecurityAuthAdapter adapter) => new()
    {
        AuthAdapter = adapter,
        AuditProfile = SecurityAuditProfile.SingleTenant,
        TenantAId = "default",
        TenantBId = "default",
        UserAId = "owner-1",
        UserBId = "peer-2",
        ExportComplianceEvidencePack = false
    };

    private static StatefulCrudAttackRunner CreateRunner(EnterpriseSecurityAuditOptions options)
    {
        SecurityProbeCaptureContext captureCtx = new();
        DbCommandTaintInterceptor dbInterceptor = new(captureCtx);
        SsrfHttpSpyStore ssrfStore = new(captureCtx, null, null);
        SensitiveLeakLogSpy leakSpy = new(null, captureCtx);
        InMemoryMessageRouterSpy msgSpy = new(captureCtx, leakSpy);
        InMemoryBackgroundJobSpy jobSpy = new(captureCtx, leakSpy);
        CausalChainLayerOracle oracle = new();
        PersonaTokenMinter minter = new(Microsoft.Extensions.Options.Options.Create(options));

        return new StatefulCrudAttackRunner(
            minter,
            captureCtx,
            dbInterceptor,
            ssrfStore,
            leakSpy,
            msgSpy,
            jobSpy,
            oracle,
            Microsoft.Extensions.Options.Options.Create(options));
    }

    private sealed class BitmaskPerEndpointAuthAdapter : ISecurityAuthAdapter
    {
        public string SchemeName => "Bearer";
        public string TenantHeaderName => "X-Tenant-Id";
        public bool SupportsPersona(SecurityPersonaDescriptor persona) =>
            persona is SecurityPersonaDescriptor.Anonymous
                or SecurityPersonaDescriptor.AuthorizedOwner
                or SecurityPersonaDescriptor.InsufficientPermissionOrRole;

        public Task<SecurityAuthEnvelope> AuthenticateAsync(
            SecurityPersonaAuthRequest request,
            CancellationToken cancellationToken = default)
        {
            if (request.Persona == SecurityPersonaDescriptor.Anonymous)
            {
                return Task.FromResult(SecurityAuthEnvelope.Anonymous());
            }

            if (request.Persona == SecurityPersonaDescriptor.AuthorizedOwner)
            {
                return Task.FromResult(new SecurityAuthEnvelope
                {
                    Persona = request.Persona,
                    SubjectUserId = "owner-1",
                    ClaimTenantId = "default",
                    BearerToken = BuildUnsignedJwt(new { sub = "owner-1", permission = 56L })
                });
            }

            // InsufficientPermissionOrRole: per-endpoint tokens with numeric bitmask claim:
            // - /api/auth/roles -> permission = 8 (Auth_GetRoles)
            // - /CRM/.../assign -> permission = 16 (CRM_Ticket_Assign — holds required right!)
            // - /CRM/admin/purge -> permission = 8 (lacks CRM_Admin_Purge bit=32 -> real BFLA!)
            long mask = request.Endpoint.EndpointId.Contains("assign", StringComparison.OrdinalIgnoreCase)
                ? 16L
                : 8L;

            return Task.FromResult(new SecurityAuthEnvelope
            {
                Persona = request.Persona,
                SubjectUserId = "peer-2",
                ClaimTenantId = "default",
                BearerToken = BuildUnsignedJwt(new { sub = "peer-2", permission = mask })
            });
        }
    }

    private sealed class SimpleOwnerAdapter : ISecurityAuthAdapter
    {
        public string SchemeName => "TestHeader";
        public string TenantHeaderName => "X-Tenant-Id";
        public bool SupportsPersona(SecurityPersonaDescriptor persona) =>
            persona is SecurityPersonaDescriptor.Anonymous or SecurityPersonaDescriptor.AuthorizedOwner;

        public Task<SecurityAuthEnvelope> AuthenticateAsync(
            SecurityPersonaAuthRequest request,
            CancellationToken cancellationToken = default)
        {
            if (request.Persona == SecurityPersonaDescriptor.Anonymous)
            {
                return Task.FromResult(SecurityAuthEnvelope.Anonymous());
            }

            return Task.FromResult(new SecurityAuthEnvelope
            {
                Persona = request.Persona,
                SubjectUserId = "owner-1",
                ClaimTenantId = "default",
                Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["X-Test-User"] = "owner-1"
                }
            });
        }
    }

    private sealed class StubWebHostEnvironment(string contentRoot) : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "StubApp";
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = contentRoot;
        public string EnvironmentName { get; set; } = "Testing";
        public string ContentRootPath { get; set; } = contentRoot;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class DelegateHostContext(IServiceProvider services, Func<HttpClient> clientFactory)
        : ISecurityTestHostContext
    {
        public IServiceProvider Services { get; } = services;
        public IDictionary<string, object?> Properties { get; } = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        public HttpClient CreateClient() => clientFactory();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class DelegateHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }
}
