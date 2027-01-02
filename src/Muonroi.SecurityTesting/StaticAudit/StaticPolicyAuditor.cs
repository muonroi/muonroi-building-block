using System.Buffers.Binary;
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
        "otp",
        "check-otp",
        "check_otp",
        "verify-otp",
        "verify_otp",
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
        => Audit(graph, options, serviceProvider: null);

    /// <summary>
    /// Audits the specified <paramref name="graph"/> using profile-aware rules from <paramref name="options"/>
    /// and optional host <paramref name="serviceProvider"/> for DI-resolved service IL pagination clamping inspection.
    /// </summary>
    /// <param name="graph">The scanned API security graph.</param>
    /// <param name="options">Optional security test options controlling the active <see cref="SecurityAuditProfile"/>.</param>
    /// <param name="serviceProvider">Optional host service provider used to resolve DI service interfaces during IL clamping analysis.</param>
    /// <returns>An ordered read-only list of static <see cref="MSecurityFinding"/> entries.</returns>
    public IReadOnlyList<MSecurityFinding> Audit(
        MApiSecurityGraph graph,
        MuonroiSecurityTestOptions? options,
        IServiceProvider? serviceProvider)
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
            AuditValidationAndPaginationDrift(endpoint, findings, serviceProvider);
            AuditDeprecatedExposedEndpoint(endpoint, findings);
        }

        _logger.LogInformation(
            "[StaticPolicyAuditor] Evaluated {EndpointCount} endpoints for {AppName} (Profile={Profile}); emitted {FindingCount} static findings.",
            graph.Endpoints.Count,
            graph.ApplicationName,
            profile,
            findings.Count);

        return findings;
    }

    private static void AuditDeprecatedExposedEndpoint(
        MApiSecurityEndpointNode endpoint,
        List<MSecurityFinding> findings)
    {
        if (!endpoint.Transport.IsDeprecated)
        {
            return;
        }

        string detail = string.IsNullOrWhiteSpace(endpoint.Transport.DeprecationMessage)
            ? string.Empty
            : $" ({endpoint.Transport.DeprecationMessage})";

        findings.Add(new MSecurityFinding
        {
            RuleId = MSecurityRuleIds.MSEC005,
            Severity = MSecuritySeverity.Medium,
            OwaspApiCategory = "API9:2023",
            OwaspTop10Category = "A05:2025",
            CweId = "CWE-1059",
            EndpointId = endpoint.EndpointId,
            LocationType = endpoint.Transport.ControllerTypeName ?? endpoint.EndpointId,
            LocationMember = endpoint.Transport.ActionMethodName ?? endpoint.Transport.HttpMethod,
            Message = $"Endpoint '{endpoint.EndpointId}' is marked [Obsolete]/deprecated{detail} yet remains publicly routable (OWASP API9 Shadow/Deprecated API).",
            Evidence = $"IsDeprecated=true; Route={endpoint.Transport.RouteTemplate}",
            IsRuntimeFinding = false
        });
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
        if (auth.HasPublicEndpointAttribute || PublicEndpointRouteClassifier.IsPublicByDesignForMissingAuth(endpoint))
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
                : "Endpoint lacks [Authorize], Muonroi permission attributes, and Mediator [MAuthorize] without [MPublicEndpoint(\"reason\")] (static candidate capped at Medium without runtime proof of sensitive action or data).";

            findings.Add(new MSecurityFinding
            {
                RuleId = MSecurityRuleIds.MSEC001,
                Severity = MSecuritySeverity.Medium,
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
                Severity = MSecuritySeverity.Medium,
                OwaspApiCategory = "API5:2023",
                OwaspTop10Category = "A01:2025",
                CweId = "CWE-862",
                EndpointId = endpoint.EndpointId,
                LocationType = endpoint.Transport.ControllerTypeName,
                LocationMember = endpoint.Transport.ActionMethodName,
                Message = $"{endpoint.EndpointId} is a sensitive identity/RBAC directory read endpoint guarded solely by bare [Authorize] with no role, policy, or permission requirement (static candidate; requires runtime proof of foreign account or RBAC disclosure for High).",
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
            Severity = MSecuritySeverity.Medium,
            OwaspApiCategory = "API5:2023",
            OwaspTop10Category = "A01:2025",
            CweId = "CWE-862",
            EndpointId = endpoint.EndpointId,
            LocationType = endpoint.Transport.ControllerTypeName,
            LocationMember = endpoint.Transport.ActionMethodName,
            Message = $"{endpoint.EndpointId} is a mutating identity or privilege-management endpoint guarded only by bare [Authorize] with no role, policy, or permission requirement (static candidate; requires runtime proof of foreign-row or RBAC mutation for High/Critical).",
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
            Severity = hasPrivilegedFields ? MSecuritySeverity.Critical : MSecuritySeverity.Medium,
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

    private void AuditValidationAndPaginationDrift(
        MApiSecurityEndpointNode endpoint,
        List<MSecurityFinding> findings,
        IServiceProvider? serviceProvider = null)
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

            bool hasConstraintLowerBound = constraint is not null
                && (constraint.GreaterThan.HasValue || constraint.GreaterThanOrEqual.HasValue);
            bool requiresUpperBound = PageSizeParamNames.Contains(param.Name);
            bool hasConstraintUpperBound = !requiresUpperBound
                || (constraint is not null && (constraint.LessThan.HasValue || constraint.LessThanOrEqual.HasValue));

            bool hasHandlerLowerBound = false;
            bool hasHandlerUpperBound = false;
            PaginationBoundsHandling handlerBounds = default;
            if (!hasConstraintLowerBound || !hasConstraintUpperBound)
            {
                handlerBounds = AnalyzePaginationBoundsInHandler(endpoint, param.Name, serviceProvider);
                hasHandlerLowerBound = handlerBounds.HasLowerBoundNormalization;
                hasHandlerUpperBound = handlerBounds.HasUpperBoundNormalization;
            }

            bool hasLowerBound = hasConstraintLowerBound || hasHandlerLowerBound;
            bool hasUpperBound = hasConstraintUpperBound || hasHandlerUpperBound;

            if (!hasLowerBound || !hasUpperBound)
            {
                string lowerBoundEvidence = hasHandlerLowerBound && !hasConstraintLowerBound
                    ? "True (HandlerNormalized)"
                    : hasLowerBound.ToString();
                string upperBoundEvidence = hasHandlerUpperBound && !hasConstraintUpperBound
                    ? "True (HandlerNormalized)"
                    : hasUpperBound.ToString();

                List<string> evidenceParts =
                [
                    $"Parameter={param.Name}",
                    $"HasLowerBound={lowerBoundEvidence}",
                    $"HasUpperBound={upperBoundEvidence}"
                ];

                List<string> normalizedAtParts = [];
                if (hasHandlerLowerBound && !hasConstraintLowerBound && handlerBounds.LowerBoundProof is { } lowerProof)
                {
                    normalizedAtParts.Add($"{lowerProof.MethodLocation} [{lowerProof.Pattern}]");
                }

                if (hasHandlerUpperBound && !hasConstraintUpperBound && handlerBounds.UpperBoundProof is { } upperProof)
                {
                    string upperEntry = $"{upperProof.MethodLocation} [{upperProof.Pattern}]";
                    if (!normalizedAtParts.Contains(upperEntry, StringComparer.OrdinalIgnoreCase))
                    {
                        normalizedAtParts.Add(upperEntry);
                    }
                }

                if (normalizedAtParts.Count > 0)
                {
                    evidenceParts.Add($"NormalizedAt={string.Join(", ", normalizedAtParts)}");
                }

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
                    Evidence = string.Join("; ", evidenceParts),
                    IsRuntimeFinding = false
                });
            }
        }
    }

    internal readonly record struct PaginationBoundProof(
        string MethodLocation,
        string Pattern);

    internal readonly record struct PaginationBoundsHandling(
        bool HasLowerBoundNormalization,
        bool HasUpperBoundNormalization,
        PaginationBoundProof? LowerBoundProof = null,
        PaginationBoundProof? UpperBoundProof = null);

    private readonly record struct DecodedPaginationIlOp(
        ushort OpCode,
        int IntOperand,
        long LongOperand);

    internal PaginationBoundsHandling AnalyzePaginationBoundsInHandler(
        MApiSecurityEndpointNode endpoint,
        string parameterName,
        IServiceProvider? serviceProvider = null)
    {
        if (string.IsNullOrWhiteSpace(parameterName))
        {
            return default;
        }

        List<MethodBase> roots = [];
        HashSet<Type> inspectedDtoTypes = [];

        // 1. Controller action method(s) and complex query DTOs
        if (!string.IsNullOrWhiteSpace(endpoint.Transport.ControllerTypeName)
            && !string.IsNullOrWhiteSpace(endpoint.Transport.ActionMethodName))
        {
            Type? controllerType = IlBranchSeedExtractor.ResolveTypeByFullName(endpoint.Transport.ControllerTypeName);
            if (controllerType is not null)
            {
                List<MethodInfo> actionMethods = controllerType
                    .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                    .Where(m => string.Equals(m.Name, endpoint.Transport.ActionMethodName, StringComparison.Ordinal))
                    .ToList();
                if (actionMethods.Count == 0)
                {
                    actionMethods = controllerType
                        .GetMethods(BindingFlags.Public | BindingFlags.Instance)
                        .Where(m => string.Equals(m.Name, endpoint.Transport.ActionMethodName, StringComparison.Ordinal))
                        .ToList();
                }

                foreach (MethodInfo action in actionMethods)
                {
                    roots.Add(action);
                    foreach (ParameterInfo actionParam in action.GetParameters())
                    {
                        Type pt = Nullable.GetUnderlyingType(actionParam.ParameterType) ?? actionParam.ParameterType;
                        if (pt.IsClass && pt != typeof(string) && inspectedDtoTypes.Add(pt))
                        {
                            CollectDtoPropertyNormalizerMethods(pt, parameterName, roots);
                        }
                    }
                }
            }
        }

        // 2. MediatR / Muonroi Mediator request type & handler Handle/HandleAsync method(s)
        if (!string.IsNullOrWhiteSpace(endpoint.Mediator?.RequestTypeName))
        {
            Type? requestType = IlBranchSeedExtractor.ResolveTypeByFullName(endpoint.Mediator.RequestTypeName);
            if (requestType is not null)
            {
                if (inspectedDtoTypes.Add(requestType))
                {
                    CollectDtoPropertyNormalizerMethods(requestType, parameterName, roots);
                }

                foreach (MethodInfo handlerMethod in ResolveMediatorHandlerMethodsForPagination(requestType))
                {
                    roots.Add(handlerMethod);
                }
            }
        }

        bool hasLower = false;
        bool hasUpper = false;
        PaginationBoundProof? lowerProof = null;
        PaginationBoundProof? upperProof = null;
        HashSet<MethodBase> visited = [];

        foreach (MethodBase root in roots)
        {
            InspectMethodForPaginationBounds(
                root,
                parameterName,
                overrideTargetArgIndex: -1,
                depth: 0,
                visited,
                serviceProvider,
                ref hasLower,
                ref hasUpper,
                ref lowerProof,
                ref upperProof);

            if (hasLower && hasUpper)
            {
                break;
            }
        }

        return new PaginationBoundsHandling(hasLower, hasUpper, lowerProof, upperProof);
    }

    private static void CollectDtoPropertyNormalizerMethods(
        Type dtoType,
        string parameterName,
        List<MethodBase> sink)
    {
        PropertyInfo? prop = dtoType.GetProperty(
            parameterName,
            BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
        if (prop is not null)
        {
            if (prop.GetMethod is not null)
            {
                sink.Add(prop.GetMethod);
            }

            if (prop.SetMethod is not null)
            {
                sink.Add(prop.SetMethod);
            }
        }

        foreach (ConstructorInfo ctor in dtoType.GetConstructors(BindingFlags.Public | BindingFlags.Instance))
        {
            if (ctor.GetParameters().Any(p => string.Equals(p.Name, parameterName, StringComparison.OrdinalIgnoreCase)))
            {
                sink.Add(ctor);
            }
        }
    }

    private IEnumerable<MethodInfo> ResolveMediatorHandlerMethodsForPagination(Type requestType)
    {
        HashSet<Type> handlerTypes = [];

        foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (assembly.IsDynamic)
            {
                continue;
            }

            Type[] types;
            try
            {
                types = assembly.GetTypes();
            }
            catch (ReflectionTypeLoadException ex)
            {
                _logger.LogDebug(
                    ex,
                    "[StaticPolicyAuditor] Partial type load while scanning assembly '{Assembly}' for pagination handler of '{RequestType}': {Message}",
                    assembly.FullName,
                    requestType.FullName,
                    ex.Message);
                types = ex.Types.Where(static t => t is not null).Cast<Type>().ToArray();
            }
            catch (Exception ex)
            {
                _logger.LogDebug(
                    ex,
                    "[StaticPolicyAuditor] Failed scanning assembly '{Assembly}' for pagination handler of '{RequestType}': {Message}",
                    assembly.FullName,
                    requestType.FullName,
                    ex.Message);
                continue;
            }

            foreach (Type candidate in types)
            {
                if (!candidate.IsClass || candidate.IsAbstract || candidate.IsGenericTypeDefinition)
                {
                    continue;
                }

                bool handlesRequest = candidate.GetInterfaces().Any(iface =>
                    iface.IsGenericType
                    && (iface.Name.StartsWith("IRequestHandler`", StringComparison.Ordinal)
                        || iface.Name.StartsWith("IMCommandHandler`", StringComparison.Ordinal)
                        || iface.Name.StartsWith("IMQueryHandler`", StringComparison.Ordinal))
                    && iface.GetGenericArguments().Length > 0
                    && iface.GetGenericArguments()[0] == requestType);

                if (handlesRequest)
                {
                    handlerTypes.Add(candidate);
                }
            }
        }

        foreach (Type handlerType in handlerTypes)
        {
            MethodInfo? handleMethod = handlerType
                .GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .FirstOrDefault(m =>
                    (string.Equals(m.Name, "Handle", StringComparison.Ordinal)
                        || string.Equals(m.Name, "HandleAsync", StringComparison.Ordinal))
                    && m.GetParameters().Length >= 1
                    && m.GetParameters()[0].ParameterType == requestType);

            if (handleMethod is not null)
            {
                yield return handleMethod;
            }
        }
    }

    private void InspectMethodForPaginationBounds(
        MethodBase method,
        string parameterName,
        int overrideTargetArgIndex,
        int depth,
        HashSet<MethodBase> visited,
        IServiceProvider? serviceProvider,
        ref bool hasLowerBound,
        ref bool hasUpperBound,
        ref PaginationBoundProof? lowerBoundProof,
        ref PaginationBoundProof? upperBoundProof)
    {
        if (depth > 2 || !visited.Add(method))
        {
            return;
        }

        // Follow async state-machine MoveNext() when inspecting async controller actions or MediatR handlers.
        if (method is MethodInfo methodInfo)
        {
            AsyncStateMachineAttribute? asyncAttr = methodInfo.GetCustomAttribute<AsyncStateMachineAttribute>();
            if (asyncAttr?.StateMachineType is Type smType)
            {
                Type closedSm = ClosePaginationStateMachineType(smType, method);
                MethodInfo? moveNext = closedSm.GetMethod(
                    "MoveNext",
                    BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                if (moveNext is not null)
                {
                    InspectMethodForPaginationBounds(
                        moveNext,
                        parameterName,
                        overrideTargetArgIndex: -1,
                        depth,
                        visited,
                        serviceProvider,
                        ref hasLowerBound,
                        ref hasUpperBound,
                        ref lowerBoundProof,
                        ref upperBoundProof);
                }
            }
        }

        List<DecodedPaginationIlOp>? ops = DecodePaginationIl(method);
        if (ops is null || ops.Count == 0)
        {
            return;
        }

        Module module = method.Module;
        Type[] genericTypeArgs = method.DeclaringType is { IsGenericType: true } dt ? dt.GetGenericArguments() : [];
        Type[] genericMethodArgs = method is MethodInfo mi && mi.IsGenericMethod ? mi.GetGenericArguments() : [];
        Type? rootOwner = ResolveNonStateMachineOwner(method.DeclaringType);
        string methodLocation = FormatPaginationMethodLocation(method);

        int directParamArgIndex = overrideTargetArgIndex;
        if (directParamArgIndex < 0)
        {
            ParameterInfo[] parameters = method.GetParameters();
            foreach (ParameterInfo p in parameters)
            {
                if (string.Equals(p.Name, parameterName, StringComparison.OrdinalIgnoreCase))
                {
                    directParamArgIndex = method.IsStatic ? p.Position : p.Position + 1;
                    break;
                }
            }

            // For a property setter `set_<ParamName>(T value)`, arg 1 is `value`.
            if (directParamArgIndex < 0
                && !method.IsStatic
                && string.Equals(method.Name, $"set_{parameterName}", StringComparison.OrdinalIgnoreCase)
                && parameters.Length == 1)
            {
                directParamArgIndex = 1;
            }
        }

        string expectedGetterName = $"get_{parameterName}";
        string expectedBackingFieldName = $"<{parameterName}>k__BackingField";
        string expectedUnderscoreFieldName = $"_{parameterName}";

        HashSet<int> taintedLocals = [];
        HashSet<FieldInfo> taintedFields = [];
        HashSet<int> taintedLoadIndices = [];

        // Two-pass taint propagation so locals/hoisted state-machine fields derived from the pagination
        // parameter (including Nullable<T>.GetValueOrDefault / get_Value / Math.Max / Math.Min) stay tracked.
        for (int pass = 0; pass < 2; pass++)
        {
            for (int i = 0; i < ops.Count; i++)
            {
                bool isTaintedLoad = IsDirectPaginationLoad(
                    ops[i],
                    directParamArgIndex,
                    expectedGetterName,
                    expectedBackingFieldName,
                    expectedUnderscoreFieldName,
                    parameterName,
                    taintedLocals,
                    taintedFields,
                    module,
                    genericTypeArgs,
                    genericMethodArgs);

                if (!isTaintedLoad)
                {
                    continue;
                }

                taintedLoadIndices.Add(i);

                // Propagate through Nullable<T>.GetValueOrDefault / get_Value / conv / Math.Max / Math.Min / stloc / stfld
                int scanEnd = Math.Min(ops.Count, i + 7);
                for (int k = i + 1; k < scanEnd; k++)
                {
                    ushort op = ops[k].OpCode;
                    if (op is 0x00 or 0x25 or 0x69 or 0x6A or 0x6D or 0x6E) // nop, dup, conv.i4/i8/u4/u8
                    {
                        continue;
                    }

                    if (TryGetPaginationStlocIndex(ops[k], out int stLocIdx))
                    {
                        taintedLocals.Add(stLocIdx);
                        break;
                    }

                    if (op == 0x7D) // stfld
                    {
                        FieldInfo? storedField = TryResolveFieldForPagination(module, ops[k].IntOperand, genericTypeArgs, genericMethodArgs);
                        if (storedField is not null && storedField.DeclaringType == method.DeclaringType)
                        {
                            taintedFields.Add(storedField);
                        }

                        break;
                    }

                    if (op is 0x28 or 0x6F) // call / callvirt
                    {
                        MethodBase? callee = TryResolveMethodForPagination(module, ops[k].IntOperand, genericTypeArgs, genericMethodArgs);
                        if (callee is null)
                        {
                            break;
                        }

                        if (IsNullableNumericUnwrapCall(callee) || IsMathClampOrBoundCall(callee))
                        {
                            taintedLoadIndices.Add(k);
                            continue;
                        }

                        break;
                    }

                    if (TryReadIntegerConstant(ops[k], module, genericTypeArgs, genericMethodArgs, out _))
                    {
                        continue;
                    }

                    break;
                }
            }
        }

        // Evaluate bounds checks and normalization calls anchored strictly on the immediate expression
        // consuming each tainted load of `parameterName`. Any unrelated opcode (such as `newobj`,
        // unrelated loads, branches, or calls) terminates the window immediately so adjacent
        // state-machine or collection checks can never be misattributed to this parameter.
        foreach (int loadIdx in taintedLoadIndices)
        {
            // Check constant pushed immediately BEFORE the tainted load (e.g. `Math.Max(1, pageIndex)` or `1 > pageIndex`).
            long? precedingConstant = FindPrecedingIntegerConstant(ops, loadIdx, module, genericTypeArgs, genericMethodArgs);
            long? followingConstant = null;
            string? dynamicUpperBoundLabel = null;
            int constantCount = 0;

            int windowEnd = Math.Min(ops.Count, loadIdx + 12);
            for (int k = loadIdx + 1; k < windowEnd; k++)
            {
                ushort op = ops[k].OpCode;
                if (op is 0x00 or 0x25 or 0x69 or 0x6A or 0x6D or 0x6E) // nop, dup, conv.*
                {
                    continue;
                }

                if (TryReadIntegerConstant(ops[k], module, genericTypeArgs, genericMethodArgs, out long constVal))
                {
                    constantCount++;
                    if (constantCount > 2)
                    {
                        break;
                    }

                    followingConstant ??= constVal;
                    continue;
                }

                // Allow loading a dynamic upper-bound variable/field/property (e.g. `pageSize > maxPageSize`,
                // `Math.Clamp(pageSize, 1, maxPageSize)`, `Math.Min(pageSize, _options.MaxPageSize)`).
                if (dynamicUpperBoundLabel is null
                    && TryDescribeDynamicUpperBoundLoad(ops[k], method, module, genericTypeArgs, genericMethodArgs, out string? dynLabel))
                {
                    dynamicUpperBoundLabel = dynLabel;
                    continue;
                }

                if (IsOrderedComparisonOpcode(op))
                {
                    long? boundValue = followingConstant ?? precedingConstant;
                    if (boundValue.HasValue)
                    {
                        if (boundValue.Value is 0L or 1L)
                        {
                            if (!hasLowerBound)
                            {
                                hasLowerBound = true;
                                string pattern = boundValue.Value == 0L ? "<= 0 check" : "< 1 check";
                                lowerBoundProof = new PaginationBoundProof(methodLocation, pattern);
                            }
                        }
                        else if (boundValue.Value > 1L)
                        {
                            if (!hasUpperBound)
                            {
                                hasUpperBound = true;
                                upperBoundProof = new PaginationBoundProof(methodLocation, $"<= {boundValue.Value} check");
                            }
                        }
                    }
                    else if (!string.IsNullOrWhiteSpace(dynamicUpperBoundLabel) && !hasUpperBound)
                    {
                        hasUpperBound = true;
                        upperBoundProof = new PaginationBoundProof(methodLocation, $"<= {dynamicUpperBoundLabel} check");
                    }

                    break;
                }

                if (op is 0x28 or 0x6F) // call / callvirt
                {
                    MethodBase? callee = TryResolveMethodForPagination(module, ops[k].IntOperand, genericTypeArgs, genericMethodArgs);
                    if (callee is null)
                    {
                        break;
                    }

                    if (IsNullableNumericUnwrapCall(callee))
                    {
                        continue;
                    }

                    if (dynamicUpperBoundLabel is null && IsMaxBoundGetterCall(callee, out string? getterLabel))
                    {
                        dynamicUpperBoundLabel = getterLabel;
                        continue;
                    }

                    if (IsMathClampCall(callee))
                    {
                        if (!hasLowerBound)
                        {
                            hasLowerBound = true;
                            lowerBoundProof = new PaginationBoundProof(methodLocation, "Math.Clamp");
                        }

                        if (!hasUpperBound)
                        {
                            hasUpperBound = true;
                            upperBoundProof = new PaginationBoundProof(methodLocation, "Math.Clamp");
                        }

                        break;
                    }

                    if (IsMathMaxCall(callee))
                    {
                        long? boundValue = followingConstant ?? precedingConstant;
                        if (!boundValue.HasValue || boundValue.Value >= 0L)
                        {
                            if (!hasLowerBound)
                            {
                                hasLowerBound = true;
                                string pattern = boundValue.HasValue ? $"Math.Max({boundValue.Value})" : "Math.Max";
                                lowerBoundProof = new PaginationBoundProof(methodLocation, pattern);
                            }
                        }

                        break;
                    }

                    if (IsMathMinCall(callee))
                    {
                        long? boundValue = followingConstant ?? precedingConstant;
                        if (!boundValue.HasValue || boundValue.Value > 1L)
                        {
                            if (!hasUpperBound)
                            {
                                hasUpperBound = true;
                                string pattern = boundValue.HasValue
                                    ? $"Math.Min({boundValue.Value})"
                                    : (!string.IsNullOrWhiteSpace(dynamicUpperBoundLabel) ? $"Math.Min({dynamicUpperBoundLabel})" : "Math.Min");
                                upperBoundProof = new PaginationBoundProof(methodLocation, pattern);
                            }
                        }

                        break;
                    }

                    // Follow same-owner helper call when the tainted pagination value is passed directly
                    if (depth < 2
                        && callee.DeclaringType is not null
                        && rootOwner is not null
                        && ResolveNonStateMachineOwner(callee.DeclaringType) == rootOwner)
                    {
                        ParameterInfo[] helperParams = callee.GetParameters();
                        int helperArgIndex = -1;
                        if (helperParams.Length == 1)
                        {
                            helperArgIndex = callee.IsStatic ? 0 : 1;
                        }

                        InspectMethodForPaginationBounds(
                            callee,
                            parameterName,
                            helperArgIndex,
                            depth + 1,
                            visited,
                            serviceProvider,
                            ref hasLowerBound,
                            ref hasUpperBound,
                            ref lowerBoundProof,
                            ref upperBoundProof);
                    }

                    break;
                }

                // Skip receiver load `ldarg.0` / `ldfld` when immediately followed by a max-bound property getter or field
                if (dynamicUpperBoundLabel is null
                    && op is 0x02 or 0x7B or 0x7C
                    && k + 1 < windowEnd
                    && ops[k + 1].OpCode is 0x28 or 0x6F or 0x7B or 0x7C)
                {
                    continue;
                }

                // Any other opcode (newobj, arithmetic, stloc/stfld, unrelated ldarg/ldloc/ldfld,
                // equality check ceq/beq/bne, br/brtrue/brfalse, ret/throw, etc.) ends the immediate
                // expression consuming `parameterName`.
                break;
            }
        }

        // Also follow same-owner helper calls AND DI-resolved service interface calls (e.g. `NormalizePaging(request)` or `_service.GetDetailsAsync(pageIndex, pageSize)`).
        if (depth < 2 && (!hasLowerBound || !hasUpperBound))
        {
            for (int i = 0; i < ops.Count; i++)
            {
                if (ops[i].OpCode is not (0x28 or 0x6F))
                {
                    continue;
                }

                MethodBase? callee = TryResolveMethodForPagination(module, ops[i].IntOperand, genericTypeArgs, genericMethodArgs);
                if (callee is null || callee.DeclaringType is null)
                {
                    continue;
                }

                if (rootOwner is not null && ResolveNonStateMachineOwner(callee.DeclaringType) == rootOwner)
                {
                    InspectMethodForPaginationBounds(
                        callee,
                        parameterName,
                        overrideTargetArgIndex: -1,
                        depth + 1,
                        visited,
                        serviceProvider,
                        ref hasLowerBound,
                        ref hasUpperBound,
                        ref lowerBoundProof,
                        ref upperBoundProof);
                    continue;
                }

                if (callee.DeclaringType.IsInterface && serviceProvider is not null && callee is MethodInfo ifaceMethod)
                {
                    MethodInfo? implMethod = TryResolveInterfaceImplementationMethod(serviceProvider, callee.DeclaringType, ifaceMethod);
                    if (implMethod is not null)
                    {
                        InspectMethodForPaginationBounds(
                            implMethod,
                            parameterName,
                            overrideTargetArgIndex: -1,
                            depth + 1,
                            visited,
                            serviceProvider,
                            ref hasLowerBound,
                            ref hasUpperBound,
                            ref lowerBoundProof,
                            ref upperBoundProof);
                    }
                }
            }
        }
    }

    private MethodInfo? TryResolveInterfaceImplementationMethod(
        IServiceProvider serviceProvider,
        Type interfaceType,
        MethodInfo interfaceMethod)
    {
        try
        {
            using IServiceScope scope = serviceProvider.CreateScope();
            object? impl = scope.ServiceProvider.GetService(interfaceType);
            if (impl is null)
            {
                return null;
            }

            InterfaceMapping map = impl.GetType().GetInterfaceMap(interfaceType);
            for (int i = 0; i < map.InterfaceMethods.Length; i++)
            {
                if (map.InterfaceMethods[i] == interfaceMethod)
                {
                    return map.TargetMethods[i];
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(
                ex,
                "[StaticPolicyAuditor] Skipped DI interface pagination inspection for '{Interface}.{Method}': {Message}",
                interfaceType.FullName,
                interfaceMethod.Name,
                ex.Message);
        }

        return null;
    }

    private bool TryDescribeDynamicUpperBoundLoad(
        DecodedPaginationIlOp op,
        MethodBase currentMethod,
        Module module,
        Type[] genericTypeArgs,
        Type[] genericMethodArgs,
        out string? label)
    {
        label = null;
        if (TryGetPaginationLdargIndex(op, out int argIdx))
        {
            int paramPos = currentMethod.IsStatic ? argIdx : argIdx - 1;
            ParameterInfo[] parameters = currentMethod.GetParameters();
            if (paramPos >= 0 && paramPos < parameters.Length && IsMaxBoundIdentifier(parameters[paramPos].Name))
            {
                label = parameters[paramPos].Name;
                return true;
            }
        }

        if (op.OpCode is 0x7B or 0x7C or 0x7E)
        {
            FieldInfo? field = TryResolveFieldForPagination(module, op.IntOperand, genericTypeArgs, genericMethodArgs);
            if (field is not null && IsMaxBoundIdentifier(field.Name))
            {
                label = field.Name;
                return true;
            }
        }

        return false;
    }

    private static bool IsMaxBoundGetterCall(MethodBase callee, out string? label)
    {
        label = null;
        if (!callee.Name.StartsWith("get_", StringComparison.Ordinal))
        {
            return false;
        }

        string propName = callee.Name[4..];
        if (!IsMaxBoundIdentifier(propName))
        {
            return false;
        }

        label = propName;
        return true;
    }

    private static bool IsMaxBoundIdentifier(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        return name.Contains("Max", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Limit", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Cap", StringComparison.OrdinalIgnoreCase);
    }

    private static string FormatPaginationMethodLocation(MethodBase method)
    {
        Type? declaringType = method.DeclaringType;
        if (declaringType is null)
        {
            return method.Name;
        }

        string displayMethodName = method.Name;
        Type effectiveType = declaringType;
        if (effectiveType.IsNested && effectiveType.Name.StartsWith('<') && effectiveType.DeclaringType is { } outerType)
        {
            int endAngle = effectiveType.Name.IndexOf('>');
            if (endAngle > 1)
            {
                displayMethodName = effectiveType.Name[1..endAngle];
            }

            effectiveType = outerType;
        }

        while (effectiveType.IsNested && effectiveType.Name.Contains('<', StringComparison.Ordinal) && effectiveType.DeclaringType is { } parentType)
        {
            effectiveType = parentType;
        }

        string typeDisplay = (effectiveType.FullName ?? effectiveType.Name).Replace('+', '.');
        return $"{typeDisplay}.{displayMethodName}";
    }

    private bool IsDirectPaginationLoad(
        DecodedPaginationIlOp op,
        int directParamArgIndex,
        string expectedGetterName,
        string expectedBackingFieldName,
        string expectedUnderscoreFieldName,
        string parameterName,
        HashSet<int> taintedLocals,
        HashSet<FieldInfo> taintedFields,
        Module module,
        Type[] genericTypeArgs,
        Type[] genericMethodArgs)
    {
        if (directParamArgIndex >= 0 && TryGetPaginationLdargIndex(op, out int argIdx) && argIdx == directParamArgIndex)
        {
            return true;
        }

        if (TryGetPaginationLdlocIndex(op, out int locIdx) && taintedLocals.Contains(locIdx))
        {
            return true;
        }

        if (op.OpCode is 0x7B or 0x7C) // ldfld / ldflda
        {
            FieldInfo? field = TryResolveFieldForPagination(module, op.IntOperand, genericTypeArgs, genericMethodArgs);
            if (field is not null)
            {
                if (taintedFields.Contains(field))
                {
                    return true;
                }

                if (string.Equals(field.Name, parameterName, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(field.Name, expectedBackingFieldName, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(field.Name, expectedUnderscoreFieldName, StringComparison.OrdinalIgnoreCase)
                    || field.Name.StartsWith($"<{parameterName}>", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        if (op.OpCode is 0x28 or 0x6F) // call / callvirt
        {
            MethodBase? callee = TryResolveMethodForPagination(module, op.IntOperand, genericTypeArgs, genericMethodArgs);
            if (callee is not null && string.Equals(callee.Name, expectedGetterName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private long? FindPrecedingIntegerConstant(
        List<DecodedPaginationIlOp> ops,
        int loadIdx,
        Module module,
        Type[] genericTypeArgs,
        Type[] genericMethodArgs)
    {
        bool loadHasReceiver = ops[loadIdx].OpCode is 0x28 or 0x6F or 0x7B or 0x7C;
        int start = Math.Max(0, loadIdx - (loadHasReceiver ? 5 : 2));
        for (int j = loadIdx - 1; j >= start; j--)
        {
            ushort op = ops[j].OpCode;
            if (op is 0x00 or 0x69 or 0x6A or 0x6D or 0x6E) // nop, conv.*
            {
                continue;
            }

            // Skip receiver loads ONLY when ops[loadIdx] consumes a receiver (`callvirt get_PageIndex` or `ldfld`)
            if (loadHasReceiver
                && op is 0x02 or 0x03 or 0x04 or 0x05 or 0x0E or 0x0F or 0x7B or 0x7C or 0x06 or 0x07 or 0x08 or 0x09 or 0x11 or 0x12)
            {
                continue;
            }

            if (TryReadIntegerConstant(ops[j], module, genericTypeArgs, genericMethodArgs, out long val))
            {
                return val;
            }

            break;
        }

        return null;
    }

    private bool TryReadIntegerConstant(
        DecodedPaginationIlOp op,
        Module module,
        Type[] genericTypeArgs,
        Type[] genericMethodArgs,
        out long value)
    {
        switch (op.OpCode)
        {
            case 0x15: value = -1; return true;
            case 0x16: value = 0; return true;
            case 0x17: value = 1; return true;
            case 0x18: value = 2; return true;
            case 0x19: value = 3; return true;
            case 0x1A: value = 4; return true;
            case 0x1B: value = 5; return true;
            case 0x1C: value = 6; return true;
            case 0x1D: value = 7; return true;
            case 0x1E: value = 8; return true;
            case 0x1F: // ldc.i4.s
            case 0x20: // ldc.i4
                value = op.IntOperand;
                return true;
            case 0x21: // ldc.i8
                value = op.LongOperand;
                return true;
            case 0x7E: // ldsfld (static readonly int/long threshold constants)
            {
                FieldInfo? staticField = TryResolveFieldForPagination(module, op.IntOperand, genericTypeArgs, genericMethodArgs);
                if (staticField is { IsStatic: true }
                    && (staticField.FieldType == typeof(int) || staticField.FieldType == typeof(long)))
                {
                    try
                    {
                        object? raw = staticField.GetValue(null);
                        if (raw is int intVal)
                        {
                            value = intVal;
                            return true;
                        }

                        if (raw is long longVal)
                        {
                            value = longVal;
                            return true;
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogDebug(
                            ex,
                            "[StaticPolicyAuditor] Unable to read static threshold field '{Type}.{Field}': {Message}",
                            staticField.DeclaringType?.FullName,
                            staticField.Name,
                            ex.Message);
                    }
                }

                break;
            }
        }

        value = 0;
        return false;
    }

    private static bool IsOrderedComparisonOpcode(ushort op)
        => op is 0x2F or 0x30 or 0x31 or 0x32   // bge.s, bgt.s, ble.s, blt.s
            or 0x3C or 0x3D or 0x3E or 0x3F     // bge, bgt, ble, blt
            or 0xFE02 or 0xFE04;                // cgt, clt

    private static bool IsNullableNumericUnwrapCall(MethodBase callee)
        => callee.DeclaringType is { IsGenericType: true } dt
            && dt.GetGenericTypeDefinition() == typeof(Nullable<>)
            && (string.Equals(callee.Name, "GetValueOrDefault", StringComparison.Ordinal)
                || string.Equals(callee.Name, "get_Value", StringComparison.Ordinal));

    private static bool IsMathClampCall(MethodBase callee)
        => (callee.DeclaringType == typeof(Math)
            || callee.DeclaringType == typeof(int)
            || callee.DeclaringType == typeof(long))
            && string.Equals(callee.Name, nameof(Math.Clamp), StringComparison.Ordinal);

    private static bool IsMathMaxCall(MethodBase callee)
        => (callee.DeclaringType == typeof(Math)
            || callee.DeclaringType == typeof(int)
            || callee.DeclaringType == typeof(long))
            && string.Equals(callee.Name, nameof(Math.Max), StringComparison.Ordinal);

    private static bool IsMathMinCall(MethodBase callee)
        => (callee.DeclaringType == typeof(Math)
            || callee.DeclaringType == typeof(int)
            || callee.DeclaringType == typeof(long))
            && string.Equals(callee.Name, nameof(Math.Min), StringComparison.Ordinal);

    private static bool IsMathClampOrBoundCall(MethodBase callee)
        => IsMathClampCall(callee) || IsMathMaxCall(callee) || IsMathMinCall(callee);

    private static bool TryGetPaginationLdargIndex(DecodedPaginationIlOp op, out int index)
    {
        switch (op.OpCode)
        {
            case 0x02: index = 0; return true;
            case 0x03: index = 1; return true;
            case 0x04: index = 2; return true;
            case 0x05: index = 3; return true;
            case 0x0E: // ldarg.s
            case 0x0F: // ldarga.s
            case 0xFE09: // ldarg
            case 0xFE0A: // ldarga
                index = op.IntOperand;
                return true;
            default:
                index = -1;
                return false;
        }
    }

    private static bool TryGetPaginationLdlocIndex(DecodedPaginationIlOp op, out int index)
    {
        switch (op.OpCode)
        {
            case 0x06: index = 0; return true;
            case 0x07: index = 1; return true;
            case 0x08: index = 2; return true;
            case 0x09: index = 3; return true;
            case 0x11: // ldloc.s
            case 0x12: // ldloca.s
            case 0xFE0C: // ldloc
            case 0xFE0D: // ldloca
                index = op.IntOperand;
                return true;
            default:
                index = -1;
                return false;
        }
    }

    private static bool TryGetPaginationStlocIndex(DecodedPaginationIlOp op, out int index)
    {
        switch (op.OpCode)
        {
            case 0x0A: index = 0; return true;
            case 0x0B: index = 1; return true;
            case 0x0C: index = 2; return true;
            case 0x0D: index = 3; return true;
            case 0x13: // stloc.s
            case 0xFE0E: // stloc
                index = op.IntOperand;
                return true;
            default:
                index = -1;
                return false;
        }
    }

    private Type ClosePaginationStateMachineType(Type stateMachineType, MethodBase method)
    {
        if (!stateMachineType.IsGenericTypeDefinition)
        {
            return stateMachineType;
        }

        Type? declaringType = method.DeclaringType;
        if (declaringType is { IsGenericType: true })
        {
            Type[] args = declaringType.GetGenericArguments();
            if (args.Length == stateMachineType.GetGenericArguments().Length)
            {
                try
                {
                    return stateMachineType.MakeGenericType(args);
                }
                catch (ArgumentException ex)
                {
                    _logger.LogDebug(
                        ex,
                        "[StaticPolicyAuditor] Unable to close generic async state machine '{Type}': {Message}",
                        stateMachineType.FullName,
                        ex.Message);
                }
            }
        }

        return stateMachineType;
    }

    private static Type? ResolveNonStateMachineOwner(Type? type)
    {
        Type? current = type;
        while (current is not null && current.IsNested && current.Name.Contains('<', StringComparison.Ordinal))
        {
            current = current.DeclaringType;
        }

        return current;
    }

    private MethodBase? TryResolveMethodForPagination(
        Module module,
        int token,
        Type[] genericTypeArgs,
        Type[] genericMethodArgs)
    {
        try
        {
            return module.ResolveMethod(token, genericTypeArgs, genericMethodArgs);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(
                ex,
                "[StaticPolicyAuditor] Skipping unresolvable method token 0x{Token:X8} during pagination IL scan: {Message}",
                token,
                ex.Message);
            return null;
        }
    }

    private FieldInfo? TryResolveFieldForPagination(
        Module module,
        int token,
        Type[] genericTypeArgs,
        Type[] genericMethodArgs)
    {
        try
        {
            return module.ResolveField(token, genericTypeArgs, genericMethodArgs);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(
                ex,
                "[StaticPolicyAuditor] Skipping unresolvable field token 0x{Token:X8} during pagination IL scan: {Message}",
                token,
                ex.Message);
            return null;
        }
    }

    private List<DecodedPaginationIlOp>? DecodePaginationIl(MethodBase method)
    {
        byte[]? il;
        try
        {
            il = method.GetMethodBody()?.GetILAsByteArray();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(
                ex,
                "[StaticPolicyAuditor] Unable to read IL body of '{Type}.{Method}': {Message}",
                method.DeclaringType?.FullName,
                method.Name,
                ex.Message);
            return null;
        }

        if (il is null || il.Length == 0)
        {
            return null;
        }

        List<DecodedPaginationIlOp> result = new(Math.Min(il.Length, 256));
        int offset = 0;

        while (offset < il.Length)
        {
            byte first = il[offset++];
            ushort op;
            int operandSize;

            if (first == 0xFE)
            {
                if (offset >= il.Length)
                {
                    break;
                }

                byte second = il[offset++];
                op = (ushort)(0xFE00 | second);
                operandSize = GetTwoByteIlOperandSize(second);
            }
            else if (first == 0x45) // switch
            {
                if (offset + 4 > il.Length)
                {
                    break;
                }

                uint count = BinaryPrimitives.ReadUInt32LittleEndian(il.AsSpan(offset, 4));
                offset += 4;
                long jumpBytes = (long)count * 4L;
                if (jumpBytes < 0 || offset + jumpBytes > il.Length)
                {
                    break;
                }

                offset += (int)jumpBytes;
                result.Add(new DecodedPaginationIlOp(first, (int)count, 0L));
                continue;
            }
            else
            {
                op = first;
                operandSize = GetSingleByteIlOperandSize(first);
            }

            if (operandSize < 0 || offset + operandSize > il.Length)
            {
                break;
            }

            int intOperand = 0;
            long longOperand = 0L;
            if (operandSize == 1)
            {
                intOperand = first == 0x1F ? (sbyte)il[offset] : il[offset];
            }
            else if (operandSize == 2)
            {
                intOperand = BinaryPrimitives.ReadUInt16LittleEndian(il.AsSpan(offset, 2));
            }
            else if (operandSize == 4)
            {
                intOperand = BinaryPrimitives.ReadInt32LittleEndian(il.AsSpan(offset, 4));
            }
            else if (operandSize == 8)
            {
                longOperand = BinaryPrimitives.ReadInt64LittleEndian(il.AsSpan(offset, 8));
            }

            offset += operandSize;
            result.Add(new DecodedPaginationIlOp(op, intOperand, longOperand));
        }

        return result;
    }

    private static int GetSingleByteIlOperandSize(byte op) => op switch
    {
        <= 0x0D => 0,
        >= 0x0E and <= 0x13 => 1,
        >= 0x14 and <= 0x1E => 0,
        0x1F => 1,
        0x20 => 4,
        0x21 => 8,
        0x22 => 4,
        0x23 => 8,
        >= 0x25 and <= 0x26 => 0,
        0x27 => 4,
        0x28 => 4,
        0x29 => 4,
        0x2A => 0,
        >= 0x2B and <= 0x37 => 1,
        >= 0x38 and <= 0x44 => 4,
        >= 0x46 and <= 0x6E => 0,
        >= 0x6F and <= 0x75 => 4,
        0x76 => 0,
        >= 0x79 and <= 0x7A => 0,
        0x7B or 0x7C or 0x7D or 0x7E or 0x7F or 0x80 => 4,
        0x81 => 4,
        >= 0x82 and <= 0x8B => 0,
        0x8C or 0x8D => 4,
        0x8E => 0,
        0x8F => 4,
        >= 0x90 and <= 0xA2 => 0,
        0xA3 or 0xA4 or 0xA5 => 4,
        >= 0xB3 and <= 0xC3 => 0,
        0xC6 => 4,
        0xD0 => 4,
        >= 0xD1 and <= 0xDC => 0,
        0xDD => 4,
        0xDE => 1,
        0xDF or 0xE0 => 0,
        _ => -1
    };

    private static int GetTwoByteIlOperandSize(byte second) => second switch
    {
        <= 0x05 => 0,
        0x06 or 0x07 => 4,
        >= 0x09 and <= 0x0E => 2,
        0x0F or 0x11 => 0,
        0x12 => 1,
        0x13 or 0x14 => 0,
        0x15 or 0x16 => 4,
        0x17 or 0x18 => 0,
        0x19 => 1,
        0x1A => 0,
        0x1C => 4,
        0x1D or 0x1E => 0,
        _ => -1
    };

    private static string ExtractLeafPropertyName(string fieldPath)
    {
        int dotIndex = fieldPath.LastIndexOf('.');
        return dotIndex >= 0 ? fieldPath[(dotIndex + 1)..] : fieldPath;
    }
}
