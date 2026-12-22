using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.StaticAudit;

/// <summary>
/// Evaluates an extracted <see cref="MApiSecurityGraph"/> against OSS OWASP API Security 2023
/// and OWASP Top 10:2025 static policy gates (<c>MSEC001</c> through <c>MSEC004</c>).
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation and SecurityAuditFailedException.")]
[SuppressMessage("Muonroi.CodeStandards", "MSTD0003", Justification = "Standalone OSS SecurityTesting package uses Microsoft.Extensions.Logging.ILogger directly with zero Muonroi.Logging dependency.")]
public sealed class StaticPolicyAuditor
{
    private static readonly HashSet<string> ServerManagedEntityColumns = new(StringComparer.OrdinalIgnoreCase)
    {
        "Id",
        "EntityId",
        "CreatedDateTs",
        "LastModificationTimeTs",
        "DeletedDateTs",
        "IsDeleted",
        "CreationTime",
        "CreatorUserId",
        "LastModificationTime",
        "LastModificationUserId",
        "DeletionTime",
        "DeletedUserId",
        "TenantId"
    };

    private static readonly HashSet<string> PageSizeParamNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "pageSize",
        "limit",
        "take"
    };

    private static readonly HashSet<string> MutatingHttpMethods = new(StringComparer.OrdinalIgnoreCase)
    {
        "POST",
        "PUT",
        "PATCH",
        "DELETE"
    };

    private static readonly string[] PrivilegeManagementKeywords =
    [
        "role",
        "roles",
        "create-role",
        "update-role",
        "delete-role",
        "assign-role",
        "remove-role",
        "permission",
        "permissions",
        "assign-permission",
        "remove-permission",
        "privilege",
        "privileges",
        "grant",
        "revoke",
        "impersonate",
        "act-as",
        "user-roles",
        "role-users",
        "role-permissions"
    ];

    private static readonly HashSet<string> SelfServiceOrAuthLifecycleSegments = new(StringComparer.OrdinalIgnoreCase)
    {
        "me",
        "profile",
        "self",
        "login",
        "logout",
        "signin",
        "signout",
        "refresh",
        "refresh-token",
        "register",
        "signup",
        "sign-up",
        "forgot-password",
        "reset-password",
        "change-password",
        "verify-email",
        "confirm-email",
        "token",
        "revoke-token",
        "2fa",
        "mfa",
        "logout-all"
    };

    private static readonly HashSet<string> AccountRegistrationTerminalSegments = new(StringComparer.OrdinalIgnoreCase)
    {
        "register",
        "signup",
        "sign-up",
        "self-register"
    };

    private static readonly HashSet<string> NonUserRegistrationSegments = new(StringComparer.OrdinalIgnoreCase)
    {
        "device",
        "devices",
        "webhook",
        "webhooks",
        "client",
        "clients",
        "push",
        "fcm",
        "apns",
        "notification",
        "notifications",
        "service",
        "agent",
        "node",
        "connector",
        "runner",
        "plugin",
        "hook"
    };

    private static readonly HashSet<string> PrivilegedRegistrationFieldNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "IsActive",
        "IsAdmin",
        "IsSuperAdmin",
        "Role",
        "Roles",
        "RoleId",
        "RoleIds",
        "Permission",
        "Permissions",
        "EmailConfirmed",
        "IsVerified",
        "IsApproved",
        "TenantId"
    };

    private static readonly HashSet<string> SensitiveIdentityDirectorySegments = new(StringComparer.OrdinalIgnoreCase)
    {
        "users",
        "roles",
        "permissions",
        "role-users",
        "user-roles",
        "user-permissions",
        "role-permissions",
        "menu-metadata",
        "audit-logs",
        "user-sessions"
    };

    private static readonly HashSet<string> SafeIdentityReadSegments = new(StringComparer.OrdinalIgnoreCase)
    {
        "me",
        "profile",
        "self",
        "current",
        "login",
        "logout",
        "refresh",
        "register",
        "health",
        "status",
        "contract-info",
        "ui-engine",
        "options",
        "lookup",
        "public"
    };

    private static readonly string[] DirectAuthResponseTypeTokens =
    [
        "LoginResponse",
        "TokenResponse",
        "AuthResponse",
        "AccessToken",
        "JwtResponse"
    ];

    private readonly ILogger<StaticPolicyAuditor> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="StaticPolicyAuditor"/> class.
    /// </summary>
    /// <param name="logger">Optional structured logger.</param>
    public StaticPolicyAuditor(ILogger<StaticPolicyAuditor>? logger = null)
    {
        _logger = logger ?? NullLogger<StaticPolicyAuditor>.Instance;
    }

    /// <summary>
    /// Audits the specified <paramref name="graph"/> and returns all discovered static security findings.
    /// </summary>
    /// <param name="graph">The scanned API security graph.</param>
    /// <returns>An ordered read-only list of static <see cref="MSecurityFinding"/> entries.</returns>
    public IReadOnlyList<MSecurityFinding> Audit(MApiSecurityGraph graph)
        => Audit(graph, options: null);

    /// <summary>
    /// Audits the specified <paramref name="graph"/> using profile-aware rules from <paramref name="options"/>
    /// and returns all discovered static security findings.
    /// </summary>
    /// <param name="graph">The scanned API security graph.</param>
    /// <param name="options">Optional security test options controlling the active <see cref="SecurityAuditProfile"/>.</param>
    /// <returns>An ordered read-only list of static <see cref="MSecurityFinding"/> entries.</returns>
    public IReadOnlyList<MSecurityFinding> Audit(MApiSecurityGraph graph, MuonroiSecurityTestOptions? options)
    {
        ArgumentNullException.ThrowIfNull(graph);

        SecurityAuditProfile profile = options?.Profile ?? SecurityAuditProfile.MuonroiEnterprise;
        List<MSecurityFinding> findings = [];

        AuditHostPosture(graph, profile, findings);

        foreach (MApiSecurityEndpointNode endpoint in graph.Endpoints)
        {
            AuditEndpointAuthGate(endpoint, profile, findings);
            AuditPrivilegeManagementAuthGates(endpoint, findings);
            AuditAnonymousAccountRegistrationEndpoint(graph, endpoint, findings);
            AuditEntityBoundaryExposure(endpoint, findings);
            AuditUncheckedRecordWithOnBody(endpoint, findings);
            AuditValidationAndPaginationDrift(endpoint, findings);
        }

        _logger.LogInformation(
            "[StaticPolicyAuditor] Evaluated {EndpointCount} endpoints for {AppName} (Profile={Profile}); emitted {FindingCount} static findings.",
            graph.Endpoints.Count,
            graph.ApplicationName,
            profile,
            findings.Count);

        return findings;
    }

    private static void AuditHostPosture(
        MApiSecurityGraph graph,
        SecurityAuditProfile profile,
        List<MSecurityFinding> findings)
    {
        MApiRuntimePostureMetadata posture = graph.Posture;

        if (posture.SwaggerExposedPublicly)
        {
            findings.Add(new MSecurityFinding
            {
                RuleId = MSecurityRuleIds.MSEC004,
                Severity = MSecuritySeverity.Medium,
                OwaspApiCategory = "API8:2023",
                OwaspTop10Category = "A02:2025",
                CweId = "CWE-16",
                EndpointId = "HOST",
                LocationType = graph.ApplicationName,
                LocationMember = nameof(MApiRuntimePostureMetadata.SwaggerExposedPublicly),
                Message = $"Public Swagger/OpenAPI endpoints are exposed without authentication in '{posture.EnvironmentName}' environment.",
                Evidence = $"Environment={posture.EnvironmentName}; SwaggerExposedPublicly=true",
                IsRuntimeFinding = false
            });
        }

        bool shouldEvaluateDeepTrace = profile == SecurityAuditProfile.MuonroiEnterprise || posture.HasMuonroiDiagnostics;
        if (shouldEvaluateDeepTrace && posture.DeepTraceHeaderAllowedInNonDevelopment)
        {
            findings.Add(new MSecurityFinding
            {
                RuleId = MSecurityRuleIds.MSEC004,
                Severity = MSecuritySeverity.Medium,
                OwaspApiCategory = "API8:2023",
                OwaspTop10Category = "A02:2025",
                CweId = "CWE-16",
                EndpointId = "HOST",
                LocationType = graph.ApplicationName,
                LocationMember = nameof(MApiRuntimePostureMetadata.DeepTraceHeaderAllowedInNonDevelopment),
                Message = $"External 'X-Muonroi-Trace' deep diagnostic tracing is permitted in non-Development environment '{posture.EnvironmentName}'.",
                Evidence = $"Environment={posture.EnvironmentName}; DeepTraceHeaderAllowedInNonDevelopment=true",
                IsRuntimeFinding = false
            });
        }

        if (profile != SecurityAuditProfile.SingleTenant && !posture.RequireTenantClaimForAuthenticatedUser)
        {
            findings.Add(new MSecurityFinding
            {
                RuleId = MSecurityRuleIds.MSEC004,
                Severity = MSecuritySeverity.Medium,
                OwaspApiCategory = "API8:2023",
                OwaspTop10Category = "A02:2025",
                CweId = "CWE-16",
                EndpointId = "HOST",
                LocationType = graph.ApplicationName,
                LocationMember = nameof(MApiRuntimePostureMetadata.RequireTenantClaimForAuthenticatedUser),
                Message = "Authenticated requests do not strictly require a tenant claim (RequireTenantClaimForAuthenticatedUser=false).",
                Evidence = "RequireTenantClaimForAuthenticatedUser=false",
                IsRuntimeFinding = false
            });
        }

        if (posture.ExposedConfigSecretLocations.Count > 0)
        {
            IEnumerable<IGrouping<string, string>> groupedByFile = posture.ExposedConfigSecretLocations
                .Where(static loc => !string.IsNullOrWhiteSpace(loc))
                .GroupBy(
                    static loc =>
                    {
                        int separatorIndex = loc.IndexOf(':');
                        return separatorIndex > 0 ? loc[..separatorIndex] : loc;
                    },
                    StringComparer.OrdinalIgnoreCase);

            foreach (IGrouping<string, string> fileGroup in groupedByFile.OrderBy(static g => g.Key, StringComparer.Ordinal))
            {
                string fileName = fileGroup.Key;
                List<string> redactedKeyPaths = fileGroup
                    .Select(static loc =>
                    {
                        int separatorIndex = loc.IndexOf(':');
                        return separatorIndex > 0 && separatorIndex + 1 < loc.Length
                            ? loc[(separatorIndex + 1)..]
                            : loc;
                    })
                    .Distinct(StringComparer.Ordinal)
                    .OrderBy(static path => path, StringComparer.Ordinal)
                    .ToList();

                string joinedPaths = string.Join(", ", redactedKeyPaths);
                findings.Add(new MSecurityFinding
                {
                    RuleId = MSecurityRuleIds.MSEC004,
                    Severity = MSecuritySeverity.Critical,
                    OwaspApiCategory = "API8:2023",
                    OwaspTop10Category = "A02:2025",
                    CweId = "CWE-798",
                    EndpointId = "HOST",
                    LocationType = graph.ApplicationName,
                    LocationMember = fileName,
                    Message = $"Hardcoded secret material detected in configuration file '{fileName}' at redacted key path(s): {joinedPaths}. Move secrets out of checked-in config files.",
                    Evidence = $"ConfigFile={fileName}; RedactedKeyPaths={string.Join(";", redactedKeyPaths)}",
                    IsRuntimeFinding = false
                });
            }
        }

        if (posture.DefaultSigningKeyConfigLocations.Count > 0)
        {
            IEnumerable<IGrouping<string, string>> groupedByFile = posture.DefaultSigningKeyConfigLocations
                .Where(static loc => !string.IsNullOrWhiteSpace(loc))
                .GroupBy(
                    static loc =>
                    {
                        int separatorIndex = loc.IndexOf(':');
                        return separatorIndex > 0 ? loc[..separatorIndex] : loc;
                    },
                    StringComparer.OrdinalIgnoreCase);

            foreach (IGrouping<string, string> fileGroup in groupedByFile.OrderBy(static g => g.Key, StringComparer.Ordinal))
            {
                string fileName = fileGroup.Key;
                List<string> keyPaths = fileGroup
                    .Select(static loc =>
                    {
                        int separatorIndex = loc.IndexOf(':');
                        return separatorIndex > 0 && separatorIndex + 1 < loc.Length
                            ? loc[(separatorIndex + 1)..]
                            : loc;
                    })
                    .Distinct(StringComparer.Ordinal)
                    .OrderBy(static path => path, StringComparer.Ordinal)
                    .ToList();

                string joinedPaths = string.Join(", ", keyPaths);
                findings.Add(new MSecurityFinding
                {
                    RuleId = MSecurityRuleIds.MSEC004,
                    Severity = MSecuritySeverity.High,
                    OwaspApiCategory = "API8:2023",
                    OwaspTop10Category = "A02:2025",
                    CweId = "CWE-798",
                    EndpointId = "HOST",
                    LocationType = graph.ApplicationName,
                    LocationMember = fileName,
                    Message = $"Default or placeholder signing key (>= 32 bytes) committed in '{fileName}' at redacted key path(s): {joinedPaths}. If not overridden in production, ASP.NET Core will sign tokens using this known committed key.",
                    Evidence = $"ConfigFile={fileName}; KeyKind=DefaultSigningKey; RedactedKeyPaths={string.Join(";", keyPaths)}",
                    IsRuntimeFinding = false
                });
            }
        }
    }

    private static void AuditEndpointAuthGate(
        MApiSecurityEndpointNode endpoint,
        SecurityAuditProfile profile,
        List<MSecurityFinding> findings)
    {
        MEndpointAuthMetadata auth = endpoint.EndpointAuth;
        if (auth.HasPublicEndpointAttribute || IsStandardInfrastructurePublicRoute(endpoint.Transport.RouteTemplate))
        {
            return;
        }

        if (auth.HasAllowAnonymous && profile != SecurityAuditProfile.MuonroiEnterprise)
        {
            return;
        }

        if (auth.HasRecognizedCustomAuthGate && !auth.HasAllowAnonymous)
        {
            return;
        }

        bool hasMediatorAuth = endpoint.Mediator?.HasMAuthorize == true;
        bool lacksAllAuthGates = !auth.HasAuthorizeAttribute
            && !auth.HasRecognizedCustomAuthGate
            && auth.Permissions.Count == 0
            && !hasMediatorAuth;

        if (auth.HasAllowAnonymous || lacksAllAuthGates)
        {
            string reasonDetail = auth.HasAllowAnonymous
                ? "Endpoint applies [AllowAnonymous] without a justifying [MPublicEndpoint(\"reason\")] declaration."
                : "Endpoint lacks [Authorize], Muonroi permission attributes, and Mediator [MAuthorize] without [MPublicEndpoint(\"reason\")].";

            findings.Add(new MSecurityFinding
            {
                RuleId = MSecurityRuleIds.MSEC001,
                Severity = MSecuritySeverity.Critical,
                OwaspApiCategory = "API5:2023",
                OwaspTop10Category = "A01:2025",
                CweId = "CWE-306",
                EndpointId = endpoint.EndpointId,
                LocationType = endpoint.Transport.ControllerTypeName,
                LocationMember = endpoint.Transport.ActionMethodName,
                Message = $"{endpoint.EndpointId}: {reasonDetail}",
                Evidence = $"HasAllowAnonymous={auth.HasAllowAnonymous}; HasAuthorize={auth.HasAuthorizeAttribute}; HasRecognizedCustomAuthGate={auth.HasRecognizedCustomAuthGate}; Permissions={auth.Permissions.Count}; MediatorHasMAuthorize={hasMediatorAuth}",
                IsRuntimeFinding = false
            });
        }
    }

    private static void AuditPrivilegeManagementAuthGates(
        MApiSecurityEndpointNode endpoint,
        List<MSecurityFinding> findings)
    {
        bool isMutating = MutatingHttpMethods.Contains(endpoint.Transport.HttpMethod);
        bool isGet = string.Equals(endpoint.Transport.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase);
        if (!isMutating && !isGet)
        {
            return;
        }

        MEndpointAuthMetadata auth = endpoint.EndpointAuth;
        if (!auth.HasAuthorizeAttribute || auth.HasAllowAnonymous || auth.HasPublicEndpointAttribute)
        {
            return;
        }

        bool hasExplicitAuthorizationGate = auth.Roles.Count > 0
            || auth.Policies.Count > 0
            || auth.Permissions.Count > 0
            || auth.HasRecognizedCustomAuthGate
            || endpoint.Mediator?.HasMAuthorize == true;
        if (hasExplicitAuthorizationGate)
        {
            return;
        }

        List<string> staticSegments = ExtractStaticLowercaseRouteSegments(endpoint.Transport.RouteTemplate);
        if (staticSegments.Count == 0)
        {
            return;
        }

        if (isGet)
        {
            string normalizedRoute = (endpoint.Transport.RouteTemplate ?? string.Empty).Trim().TrimEnd('/').ToLowerInvariant();
            if (normalizedRoute is "/auth/me" or "/users/me" or "/users/profile")
            {
                return;
            }

            if (staticSegments.Any(IsSafeIdentityReadSegment))
            {
                return;
            }

            string? matchedDirectorySegment = staticSegments.FirstOrDefault(SensitiveIdentityDirectorySegments.Contains);
            if (matchedDirectorySegment is null)
            {
                return;
            }

            findings.Add(new MSecurityFinding
            {
                RuleId = MSecurityRuleIds.MSEC202,
                Severity = MSecuritySeverity.High,
                OwaspApiCategory = "API5:2023",
                OwaspTop10Category = "A01:2025",
                CweId = "CWE-862",
                EndpointId = endpoint.EndpointId,
                LocationType = endpoint.Transport.ControllerTypeName,
                LocationMember = endpoint.Transport.ActionMethodName,
                Message = $"{endpoint.EndpointId} is a sensitive identity/RBAC directory read endpoint guarded solely by bare [Authorize] with no role, policy, or permission requirement, allowing any authenticated user to enumerate users, roles, or permissions.",
                Evidence = $"HttpMethod={endpoint.Transport.HttpMethod}; MatchedSegment={matchedDirectorySegment}; HasAuthorize=true; Roles=0; Policies=0; Permissions=0; MediatorHasMAuthorize=false",
                IsRuntimeFinding = false
            });
            return;
        }

        if (staticSegments.Any(SelfServiceOrAuthLifecycleSegments.Contains))
        {
            return;
        }

        string? matchedSegment = null;
        foreach (string segment in staticSegments)
        {
            if (string.Equals(segment, "users", StringComparison.OrdinalIgnoreCase)
                || PrivilegeManagementKeywords.Any(kw => segment.Contains(kw, StringComparison.OrdinalIgnoreCase)))
            {
                matchedSegment = segment;
                break;
            }
        }

        if (matchedSegment is null)
        {
            return;
        }

        findings.Add(new MSecurityFinding
        {
            RuleId = MSecurityRuleIds.MSEC202,
            Severity = MSecuritySeverity.High,
            OwaspApiCategory = "API5:2023",
            OwaspTop10Category = "A01:2025",
            CweId = "CWE-862",
            EndpointId = endpoint.EndpointId,
            LocationType = endpoint.Transport.ControllerTypeName,
            LocationMember = endpoint.Transport.ActionMethodName,
            Message = $"{endpoint.EndpointId} is a mutating identity or privilege-management endpoint guarded only by bare [Authorize] with no role, policy, or permission requirement, allowing any authenticated user to invoke it.",
            Evidence = $"HttpMethod={endpoint.Transport.HttpMethod}; MatchedSegment={matchedSegment}; HasAuthorize=true; Roles=0; Policies=0; Permissions=0; MediatorHasMAuthorize=false",
            IsRuntimeFinding = false
        });
    }

    private static bool IsSafeIdentityReadSegment(string segment)
        => SafeIdentityReadSegments.Contains(segment)
           || segment.StartsWith("my-", StringComparison.OrdinalIgnoreCase);

    private static void AuditAnonymousAccountRegistrationEndpoint(
        MApiSecurityGraph graph,
        MApiSecurityEndpointNode endpoint,
        List<MSecurityFinding> findings)
    {
        if (!string.Equals(endpoint.Transport.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        MEndpointAuthMetadata auth = endpoint.EndpointAuth;
        if (!auth.HasAllowAnonymous || auth.HasPublicEndpointAttribute)
        {
            return;
        }

        List<string> staticSegments = ExtractStaticLowercaseRouteSegments(endpoint.Transport.RouteTemplate);
        if (staticSegments.Count == 0)
        {
            return;
        }

        if (!AccountRegistrationTerminalSegments.Contains(staticSegments[^1])
            || staticSegments.Any(NonUserRegistrationSegments.Contains))
        {
            return;
        }

        List<string> privilegedFields = [];
        HashSet<string> seenPrivilegedFields = new(StringComparer.OrdinalIgnoreCase);

        foreach (MFieldConstraintDescriptor field in endpoint.ValidationAndStorage.FieldConstraints)
        {
            string leafName = ExtractLeafPropertyName(field.FieldPath);
            if (PrivilegedRegistrationFieldNames.Contains(leafName) && seenPrivilegedFields.Add(leafName))
            {
                privilegedFields.Add(leafName);
            }
        }

        bool returnsDirectAuthResponse = !string.IsNullOrWhiteSpace(endpoint.Transport.ResponseTypeName)
            && DirectAuthResponseTypeTokens.Any(
                token => endpoint.Transport.ResponseTypeName.Contains(token, StringComparison.OrdinalIgnoreCase));

        bool bypassesOverriddenLogin = HasOverriddenMediatorLoginFlow(graph, endpoint, staticSegments);

        bool hasPrivilegedFields = privilegedFields.Count > 0;
        string responseDetail = returnsDirectAuthResponse
            ? $" and returns a direct authentication/token response ('{endpoint.Transport.ResponseTypeName}')"
            : string.Empty;
        string bypassDetail = bypassesOverriddenLogin
            ? " This endpoint has no Mediator command and may bypass login-handler protections (such as CAPTCHA or account lockout) implemented on the overridden login endpoint."
            : string.Empty;

        string message = hasPrivilegedFields
            ? $"{endpoint.EndpointId} exposes anonymous account self-registration accepting writable privileged/activation field(s) [{string.Join(", ", privilegedFields)}]{responseDetail}, enabling privilege escalation or immediate account activation.{bypassDetail}"
            : $"{endpoint.EndpointId} exposes an unguarded anonymous account self-registration endpoint ([AllowAnonymous] without [MPublicEndpoint]){responseDetail}, enabling unrestricted account creation.{bypassDetail}";

        findings.Add(new MSecurityFinding
        {
            RuleId = MSecurityRuleIds.MSEC202,
            Severity = hasPrivilegedFields ? MSecuritySeverity.Critical : MSecuritySeverity.High,
            OwaspApiCategory = "API6:2023",
            OwaspTop10Category = hasPrivilegedFields ? "A01:2025" : "A07:2025",
            CweId = hasPrivilegedFields ? "CWE-915" : "CWE-306",
            EndpointId = endpoint.EndpointId,
            LocationType = endpoint.Transport.ControllerTypeName,
            LocationMember = endpoint.Transport.ActionMethodName,
            Message = message,
            Evidence = $"HasAllowAnonymous=true; PrivilegedFields={(hasPrivilegedFields ? string.Join(",", privilegedFields) : "none")}; DirectTokenResponse={returnsDirectAuthResponse}; ResponseType={endpoint.Transport.ResponseTypeName ?? "unknown"}; BypassesOverriddenLoginFlow={bypassesOverriddenLogin}",
            IsRuntimeFinding = false
        });
    }

    private static bool HasOverriddenMediatorLoginFlow(
        MApiSecurityGraph graph,
        MApiSecurityEndpointNode registerEndpoint,
        List<string> registerStaticSegments)
    {
        if (registerEndpoint.Mediator is not null)
        {
            return false;
        }

        string? registerController = registerEndpoint.Transport.ControllerTypeName;

        foreach (MApiSecurityEndpointNode candidate in graph.Endpoints)
        {
            if (ReferenceEquals(candidate, registerEndpoint)
                || !string.Equals(candidate.Transport.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase)
                || candidate.Mediator is null)
            {
                continue;
            }

            List<string> candidateSegments = ExtractStaticLowercaseRouteSegments(candidate.Transport.RouteTemplate);
            if (candidateSegments.Count == 0
                || !candidateSegments.Any(static s => string.Equals(s, "login", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(s, "signin", StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            bool sameController = !string.IsNullOrWhiteSpace(registerController)
                && string.Equals(registerController, candidate.Transport.ControllerTypeName, StringComparison.Ordinal);

            bool sameRoutePrefix = HaveSameRoutePrefix(registerStaticSegments, candidateSegments);

            if (sameController || sameRoutePrefix)
            {
                return true;
            }
        }

        return false;
    }

    private static bool HaveSameRoutePrefix(List<string> firstSegments, List<string> secondSegments)
    {
        int firstPrefixLength = firstSegments.Count - 1;
        int secondPrefixLength = secondSegments.Count - 1;
        if (firstPrefixLength <= 0 || firstPrefixLength != secondPrefixLength)
        {
            return false;
        }

        for (int i = 0; i < firstPrefixLength; i++)
        {
            if (!string.Equals(firstSegments[i], secondSegments[i], StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private static List<string> ExtractStaticLowercaseRouteSegments(string? routeTemplate)
    {
        List<string> segments = [];
        if (string.IsNullOrWhiteSpace(routeTemplate))
        {
            return segments;
        }

        foreach (string rawSegment in routeTemplate.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (rawSegment.StartsWith('{') && rawSegment.EndsWith('}'))
            {
                continue;
            }

            segments.Add(rawSegment.ToLowerInvariant());
        }

        return segments;
    }

    private static void AuditEntityBoundaryExposure(MApiSecurityEndpointNode endpoint, List<MSecurityFinding> findings)
    {
        MApiTransportMetadata transport = endpoint.Transport;

        if (transport.BindsEntityDirectly)
        {
            findings.Add(new MSecurityFinding
            {
                RuleId = MSecurityRuleIds.MSEC002,
                Severity = MSecuritySeverity.High,
                OwaspApiCategory = "API3:2023",
                OwaspTop10Category = "A01:2025",
                CweId = "CWE-915",
                EndpointId = endpoint.EndpointId,
                LocationType = transport.ControllerTypeName,
                LocationMember = transport.ActionMethodName,
                Message = $"{endpoint.EndpointId} binds a domain MEntity ('{transport.RequestBodyTypeName ?? "MEntity"}') directly on the HTTP transport boundary, enabling Mass Assignment.",
                Evidence = $"RequestBodyType={transport.RequestBodyTypeName}",
                IsRuntimeFinding = false
            });
        }

        if (transport.ExposesSensitiveEntityDirectly)
        {
            string? member = transport.BindsEntityDirectly && transport.ActionMethodName is not null
                ? $"{transport.ActionMethodName}:Response"
                : transport.ActionMethodName;

            findings.Add(new MSecurityFinding
            {
                RuleId = MSecurityRuleIds.MSEC002,
                Severity = MSecuritySeverity.High,
                OwaspApiCategory = "API3:2023",
                OwaspTop10Category = "A01:2025",
                CweId = "CWE-915",
                EndpointId = endpoint.EndpointId,
                LocationType = transport.ResponseTypeName ?? transport.ControllerTypeName,
                LocationMember = member,
                Message = $"{endpoint.EndpointId} directly returns domain entity '{transport.ResponseTypeName}' containing [MTraceSensitive] members without a redacting response DTO.",
                Evidence = $"ResponseType={transport.ResponseTypeName}; SensitiveMembers={string.Join(",", endpoint.ValidationAndStorage.SensitivePropertyNames)}",
                IsRuntimeFinding = false
            });
        }
    }

    private static void AuditUncheckedRecordWithOnBody(
        MApiSecurityEndpointNode endpoint,
        List<MSecurityFinding> findings)
    {
        if (!endpoint.Transport.HasUncheckedRecordWithOnBody)
        {
            return;
        }

        string paramName = string.IsNullOrWhiteSpace(endpoint.Transport.UncheckedRecordWithBodyParameter)
            ? "body"
            : endpoint.Transport.UncheckedRecordWithBodyParameter;

        findings.Add(new MSecurityFinding
        {
            RuleId = MSecurityRuleIds.MSEC111,
            Severity = MSecuritySeverity.Medium,
            OwaspApiCategory = "API8:2023",
            OwaspTop10Category = "A10:2025",
            CweId = "CWE-476",
            EndpointId = endpoint.EndpointId,
            LocationType = endpoint.Transport.ControllerTypeName,
            LocationMember = endpoint.Transport.ActionMethodName ?? paramName,
            Message = $"Action dereferences [FromBody] record parameter '{paramName}' with a 'with' expression (<Clone>$) without a null guard; null or unbound JSON bodies will throw NullReferenceException (HTTP 500).",
            Evidence = $"ProbeKind=UnboundNullBodyCrash; StaticIlRecordWith=True; BodyParameter={paramName}; RequestBodyType={endpoint.Transport.RequestBodyTypeName ?? "unknown"}",
            IsRuntimeFinding = false
        });
    }

    private static void AuditValidationAndPaginationDrift(MApiSecurityEndpointNode endpoint, List<MSecurityFinding> findings)
    {
        MValidationAndStorageMetadata storage = endpoint.ValidationAndStorage;
        IlBranchSeedExtractor ilAnalyzer = new();

        bool isMutatingMethod =
            string.Equals(endpoint.Transport.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase)
            || string.Equals(endpoint.Transport.HttpMethod, "PUT", StringComparison.OrdinalIgnoreCase)
            || string.Equals(endpoint.Transport.HttpMethod, "PATCH", StringComparison.OrdinalIgnoreCase);

        if (isMutatingMethod && storage.DbColumnConstraints.Count > 0 && storage.FieldConstraints.Count > 0)
        {
            Dictionary<string, MDbColumnConstraintDescriptor> dbColsByProp = storage.DbColumnConstraints
                .Where(static c => !ServerManagedEntityColumns.Contains(c.PropertyName))
                .GroupBy(static c => c.PropertyName, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(static g => g.Key, static g => g.First(), StringComparer.OrdinalIgnoreCase);

            foreach (MFieldConstraintDescriptor dtoField in storage.FieldConstraints)
            {
                string leafName = ExtractLeafPropertyName(dtoField.FieldPath);
                if (!dbColsByProp.TryGetValue(leafName, out MDbColumnConstraintDescriptor? dbCol))
                {
                    continue;
                }

                bool hasMaxLengthDrift = dbCol.MaxLength is > 0
                    && (!dtoField.MaxLength.HasValue || dtoField.MaxLength.Value > dbCol.MaxLength.Value);

                bool isOptionalPartialUpdateField =
                    (string.Equals(endpoint.Transport.HttpMethod, "PUT", StringComparison.OrdinalIgnoreCase)
                     || string.Equals(endpoint.Transport.HttpMethod, "PATCH", StringComparison.OrdinalIgnoreCase))
                    && dtoField.IsNullable;
                bool hasNotNullDrift = !isOptionalPartialUpdateField
                    && !dbCol.IsNullable
                    && !dbCol.IsPrimaryKey
                    && string.Equals(dtoField.TypeName, typeof(string).FullName, StringComparison.Ordinal)
                    && !dtoField.IsNotEmpty
                    && !dtoField.IsNotNull
                    && !(dtoField.MinLength > 0);

                if (!hasMaxLengthDrift && !hasNotNullDrift)
                {
                    continue;
                }

                IlBranchSeedExtractor.FieldHandlingAnalysis handling = ilAnalyzer.AnalyzeFieldNormalizationAndFallback(
                    endpoint,
                    leafName,
                    dbCol.ColumnName);

                // 1. Finite DB MaxLength vs missing or larger DTO MaxLength
                if (hasMaxLengthDrift && dbCol.MaxLength is int dbMaxLength)
                {
                    bool suppressedByAllowlist = !dtoField.MaxLength.HasValue && handling.HasAllowlistValidation;
                    if (!suppressedByAllowlist)
                    {
                        string dtoMaxDisplay = dtoField.MaxLength.HasValue
                            ? dtoField.MaxLength.Value.ToString(CultureInfo.InvariantCulture)
                            : "unbounded";

                        if (handling.HasExplicitTruncation)
                        {
                            findings.Add(new MSecurityFinding
                            {
                                RuleId = MSecurityRuleIds.MSEC003,
                                Severity = MSecuritySeverity.Low,
                                OwaspApiCategory = "API4:2023",
                                OwaspTop10Category = "A10:2025",
                                CweId = "CWE-20",
                                EndpointId = endpoint.EndpointId,
                                LocationType = endpoint.Transport.RequestBodyTypeName ?? endpoint.Transport.ControllerTypeName,
                                LocationMember = dtoField.FieldPath,
                                Message = $"Silent data truncation risk on '{dtoField.FieldPath}': DTO MaxLength is {dtoMaxDisplay}, database column '{dbCol.ColumnName}' enforces MaxLength({dbMaxLength}) (domain normalizer truncates value before persistence).",
                                Evidence = $"DtoMaxLength={dtoMaxDisplay}; DbColumn={dbCol.ColumnName}; DbMaxLength={dbMaxLength}; DomainTruncationDetected=True",
                                IsRuntimeFinding = false
                            });
                        }
                        else
                        {
                            findings.Add(new MSecurityFinding
                            {
                                RuleId = MSecurityRuleIds.MSEC003,
                                Severity = MSecuritySeverity.Medium,
                                OwaspApiCategory = "API4:2023",
                                OwaspTop10Category = "A10:2025",
                                CweId = "CWE-20",
                                EndpointId = endpoint.EndpointId,
                                LocationType = endpoint.Transport.RequestBodyTypeName ?? endpoint.Transport.ControllerTypeName,
                                LocationMember = dtoField.FieldPath,
                                Message = $"Validation drift on '{dtoField.FieldPath}': DTO MaxLength is {dtoMaxDisplay}, but database column '{dbCol.ColumnName}' enforces MaxLength({dbMaxLength}).",
                                Evidence = $"DtoMaxLength={dtoMaxDisplay}; DbColumn={dbCol.ColumnName}; DbMaxLength={dbMaxLength}",
                                IsRuntimeFinding = false
                            });
                        }
                    }
                }

                // 2. Non-nullable non-PK DB string column vs DTO missing NotNull/NotEmpty
                if (hasNotNullDrift && !handling.HasNullFallback && !handling.HasAllowlistValidation)
                {
                    findings.Add(new MSecurityFinding
                    {
                        RuleId = MSecurityRuleIds.MSEC003,
                        Severity = MSecuritySeverity.Medium,
                        OwaspApiCategory = "API4:2023",
                        OwaspTop10Category = "A10:2025",
                        CweId = "CWE-20",
                        EndpointId = endpoint.EndpointId,
                        LocationType = endpoint.Transport.RequestBodyTypeName ?? endpoint.Transport.ControllerTypeName,
                        LocationMember = dtoField.FieldPath,
                        Message = $"Validation drift on '{dtoField.FieldPath}': database column '{dbCol.ColumnName}' is NOT NULL, but DTO lacks [Required]/NotEmpty/NotNull validation.",
                        Evidence = $"DtoIsNotNull={dtoField.IsNotNull}; DtoIsNotEmpty={dtoField.IsNotEmpty}; DbColumn={dbCol.ColumnName}; DbIsNullable=false",
                        IsRuntimeFinding = false
                    });
                }
            }
        }

        // 3. Pagination query parameters without range validation
        foreach (MApiParameterDescriptor param in endpoint.Transport.Parameters)
        {
            if (!param.IsPaginationParameter)
            {
                continue;
            }

            MFieldConstraintDescriptor? constraint = storage.FieldConstraints.FirstOrDefault(
                f => string.Equals(f.FieldPath, param.Name, StringComparison.OrdinalIgnoreCase));

            bool hasLowerBound = constraint is not null
                && (constraint.GreaterThan.HasValue || constraint.GreaterThanOrEqual.HasValue);
            bool requiresUpperBound = PageSizeParamNames.Contains(param.Name);
            bool hasUpperBound = !requiresUpperBound
                || (constraint is not null && (constraint.LessThan.HasValue || constraint.LessThanOrEqual.HasValue));

            if (!hasLowerBound || !hasUpperBound)
            {
                findings.Add(new MSecurityFinding
                {
                    RuleId = MSecurityRuleIds.MSEC003,
                    Severity = MSecuritySeverity.Medium,
                    OwaspApiCategory = "API4:2023",
                    OwaspTop10Category = "A10:2025",
                    CweId = "CWE-20",
                    EndpointId = endpoint.EndpointId,
                    LocationType = endpoint.Transport.ControllerTypeName,
                    LocationMember = param.Name,
                    Message = $"Pagination query parameter '{param.Name}' on {endpoint.EndpointId} lacks explicit numeric bounds validation, risking resource exhaustion or negative-offset crashes.",
                    Evidence = $"Parameter={param.Name}; HasLowerBound={hasLowerBound}; HasUpperBound={hasUpperBound}",
                    IsRuntimeFinding = false
                });
            }
        }
    }

    private static bool IsStandardInfrastructurePublicRoute(string? routeTemplate)
    {
        if (string.IsNullOrWhiteSpace(routeTemplate))
        {
            return false;
        }

        string normalized = routeTemplate.Trim();
        if (!normalized.StartsWith('/'))
        {
            normalized = "/" + normalized;
        }

        return string.Equals(normalized, "/", StringComparison.Ordinal)
            || normalized.StartsWith("/.well-known/", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalized, "/health", StringComparison.OrdinalIgnoreCase)
            || normalized.StartsWith("/health/", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalized, "/grpc/live", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalized, "/grpc/ready", StringComparison.OrdinalIgnoreCase);
    }

    private static string ExtractLeafPropertyName(string fieldPath)
    {
        int dotIndex = fieldPath.LastIndexOf('.');
        return dotIndex >= 0 ? fieldPath[(dotIndex + 1)..] : fieldPath;
    }
}
