using Muonroi.SecurityTesting.Options;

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
            AuditEntityBoundaryExposure(endpoint, findings);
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

    private static void AuditValidationAndPaginationDrift(MApiSecurityEndpointNode endpoint, List<MSecurityFinding> findings)
    {
        MValidationAndStorageMetadata storage = endpoint.ValidationAndStorage;

        if (storage.DbColumnConstraints.Count > 0 && storage.FieldConstraints.Count > 0)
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

                // 1. Finite DB MaxLength vs missing or larger DTO MaxLength
                if (dbCol.MaxLength is > 0
                    && (!dtoField.MaxLength.HasValue || dtoField.MaxLength.Value > dbCol.MaxLength.Value))
                {
                    string dtoMaxDisplay = dtoField.MaxLength.HasValue
                        ? dtoField.MaxLength.Value.ToString(CultureInfo.InvariantCulture)
                        : "unbounded";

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
                        Message = $"Validation drift on '{dtoField.FieldPath}': DTO MaxLength is {dtoMaxDisplay}, but database column '{dbCol.ColumnName}' enforces MaxLength({dbCol.MaxLength.Value}).",
                        Evidence = $"DtoMaxLength={dtoMaxDisplay}; DbColumn={dbCol.ColumnName}; DbMaxLength={dbCol.MaxLength.Value}",
                        IsRuntimeFinding = false
                    });
                }

                // 2. Non-nullable non-PK DB string column vs DTO missing NotNull/NotEmpty
                // On PUT/PATCH partial-update DTOs, only skip fields explicitly typed as nullable (string?);
                // non-nullable string properties on PUT/PATCH remain audited.
                bool isOptionalPartialUpdateField =
                    (string.Equals(endpoint.Transport.HttpMethod, "PUT", StringComparison.OrdinalIgnoreCase)
                     || string.Equals(endpoint.Transport.HttpMethod, "PATCH", StringComparison.OrdinalIgnoreCase))
                    && dtoField.IsNullable;
                if (!isOptionalPartialUpdateField
                    && !dbCol.IsNullable
                    && !dbCol.IsPrimaryKey
                    && string.Equals(dtoField.TypeName, typeof(string).FullName, StringComparison.Ordinal)
                    && !dtoField.IsNotEmpty
                    && !dtoField.IsNotNull
                    && !(dtoField.MinLength > 0))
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
