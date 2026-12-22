using Muonroi.SecurityTesting.Enterprise.Auth;
using Muonroi.SecurityTesting.Enterprise.Execution;
using Muonroi.SecurityTesting.Enterprise.Iast;
using Muonroi.SecurityTesting.Enterprise.Options;

namespace Muonroi.SecurityTesting.Enterprise.Scenarios;

/// <summary>
/// Enterprise stateful business-logic attack pack (<c>MSEC202</c>) that probes privilege management,
/// role assignment, and user/tenant impersonation endpoints using unprivileged personas with
/// real database-seeded role/user identifiers and verifies both response envelope semantics and
/// actual EF Core SQL write side effects (<c>DbWrites &gt; 0</c>).
/// </summary>
public sealed class PrivilegeEscalationAndImpersonationPack : ISecurityAttackScenario
{
    private static readonly string[] PrivilegeRouteKeywords =
    [
        "impersonate",
        "act-as",
        "actas",
        "promote",
        "assign-role",
        "grant",
        "role",
        "permission",
        "privilege",
        "switch-user",
        "switch-tenant",
        "delegate"
    ];

    private readonly IOptions<EnterpriseSecurityAuditOptions> _options;
    private readonly IMLog<PrivilegeEscalationAndImpersonationPack>? _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="PrivilegeEscalationAndImpersonationPack"/> class.
    /// </summary>
    /// <param name="options">Enterprise security audit options.</param>
    /// <param name="logger">Optional structured Muonroi logger.</param>
    public PrivilegeEscalationAndImpersonationPack(
        IOptions<EnterpriseSecurityAuditOptions>? options = null,
        IMLog<PrivilegeEscalationAndImpersonationPack>? logger = null)
    {
        _options = options ?? Microsoft.Extensions.Options.Options.Create(new EnterpriseSecurityAuditOptions());
        _logger = logger;
    }

    /// <inheritdoc />
    public string Name => nameof(PrivilegeEscalationAndImpersonationPack);

    /// <inheritdoc />
    public string RuleId => MSecurityRuleIds.MSEC202;

    /// <inheritdoc />
    public async Task<SecurityScenarioResult> ExecuteAsync(
        SecurityScenarioContext context,
        CancellationToken cancellationToken = default)
    {
        MGuard.NotNull(context);

        EnterpriseSecurityAuditOptions cfg = _options.Value;
        List<MSecurityFinding> findings = [];
        int probesExecuted = 0;

        SecurityProbeCaptureContext? captureContext = context.HostContext.Services.GetService<SecurityProbeCaptureContext>();
        (string? realUserId, string? realRoleId, string? realPermissionId) = await TryDiscoverRealIdentityIdsAsync(
            context.HostContext.Services,
            cancellationToken).ConfigureAwait(false);

        foreach (MApiSecurityEndpointNode endpoint in context.Graph.Endpoints)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!BusinessLogicScenarioHelper.IsMutatingMethod(endpoint.Transport.HttpMethod) ||
                !BusinessLogicScenarioHelper.RouteMatchesKeywords(endpoint.Transport.RouteTemplate, PrivilegeRouteKeywords))
            {
                continue;
            }

            string relativeUri = BusinessLogicScenarioHelper.BuildScenarioRequestUri(
                endpoint,
                context,
                cfg,
                fallbackEntityId: realUserId ?? context.UserAId);

            string payloadJson = BuildEscalationPayload(context, realUserId, realRoleId, realPermissionId);
            HttpMethod method = BusinessLogicScenarioHelper.ParseHttpMethod(endpoint.Transport.HttpMethod);

            List<(SecurityPersonaDescriptor Persona, MApiSecurityEndpointNode AuthEndpoint)> probePlan =
                BuildPersonaProbePlan(endpoint, context);

            List<string> dbConfirmedDetails = [];
            List<string> logicalSuccessDetails = [];
            List<string> authBypassEnvelopeErrorDetails = [];
            List<string> observedSqlWrites = [];

            foreach ((SecurityPersonaDescriptor persona, MApiSecurityEndpointNode authEndpoint) in probePlan)
            {
                cancellationToken.ThrowIfCancellationRequested();

                using HttpRequestMessage? request = await context.CreateAuthenticatedRequestAsync(
                    method,
                    relativeUri,
                    persona,
                    authEndpoint,
                    payloadJson,
                    cancellationToken).ConfigureAwait(false);

                if (request is null)
                {
                    continue;
                }

                probesExecuted++;
                SecurityPersonaKind personaKind = MapPersonaKind(persona);

                try
                {
                    using SecurityProbeCaptureScope? scope = captureContext?.BeginScope(endpoint, personaKind);
                    using HttpResponseMessage response = await context.Client
                        .SendAsync(request, cancellationToken)
                        .ConfigureAwait(false);

                    int statusCode = (int)response.StatusCode;
                    if (statusCode is >= 200 and < 300)
                    {
                        string responseBody = await response.Content
                            .ReadAsStringAsync(cancellationToken)
                            .ConfigureAwait(false);

                        int dbWrites = scope?.ExecutedWriteSqlCommands.Count ?? 0;
                        bool isLogicalFailureEnvelope = IsLogicalFailureEnvelope(responseBody);

                        if (dbWrites > 0)
                        {
                            dbConfirmedDetails.Add($"{persona}=HTTP {statusCode} (DbWrites={dbWrites})");
                            if (scope is not null)
                            {
                                foreach (string sql in scope.ExecutedWriteSqlCommands.Take(2))
                                {
                                    observedSqlWrites.Add(sql.Length > 140 ? sql[..140] + "..." : sql);
                                }
                            }
                        }
                        else if (!isLogicalFailureEnvelope)
                        {
                            logicalSuccessDetails.Add($"{persona}=HTTP {statusCode}");
                        }
                        else
                        {
                            authBypassEnvelopeErrorDetails.Add($"{persona}=HTTP {statusCode} (logical error envelope, DbWrites=0)");
                        }
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger?.Warn(
                        "[PrivilegeEscalationAndImpersonationPack] Probe threw unhandled exception on {EndpointId} ({Persona}): {Message}",
                        endpoint.EndpointId,
                        persona,
                        ex.Message);
                }
            }

            if (dbConfirmedDetails.Count > 0 || logicalSuccessDetails.Count > 0)
            {
                List<string> accepted = [.. dbConfirmedDetails, .. logicalSuccessDetails];
                string verificationTag = dbConfirmedDetails.Count > 0
                    ? "DB-VERIFIED Privilege Escalation (mutating SQL executed by unprivileged caller)"
                    : "Privilege Escalation / Unauthorized Impersonation";
                string sqlEvidence = observedSqlWrites.Count > 0
                    ? $", DbSqlWrites=[{string.Join(" | ", observedSqlWrites)}]"
                    : string.Empty;

                findings.Add(new MSecurityFinding
                {
                    RuleId = MSecurityRuleIds.MSEC202,
                    Severity = MSecuritySeverity.Critical,
                    OwaspApiCategory = "API5:2023",
                    OwaspTop10Category = "A01:2025",
                    CweId = "CWE-269",
                    EndpointId = endpoint.EndpointId,
                    LocationType = endpoint.Transport.ControllerTypeName,
                    LocationMember = endpoint.Transport.ActionMethodName,
                    Message = $"{verificationTag} on '{endpoint.EndpointId}': unprivileged persona(s) accepted ({string.Join(", ", accepted)}).",
                    Evidence = $"TargetUri={relativeUri}, Verification={(dbConfirmedDetails.Count > 0 ? "DbWriteConfirmed" : "Http2xxSuccess")}, Accepted=[{string.Join(", ", accepted)}]{sqlEvidence}, Payload={payloadJson}",
                    IsRuntimeFinding = true
                });
            }
            else if (authBypassEnvelopeErrorDetails.Count > 0)
            {
                // Unprivileged caller bypassed HTTP 401/403 authorization and reached controller/service logic,
                // returning HTTP 200 with a logical-failure envelope (e.g. MResponse { isOK: false }).
                findings.Add(new MSecurityFinding
                {
                    RuleId = MSecurityRuleIds.MSEC202,
                    Severity = MSecuritySeverity.High,
                    OwaspApiCategory = "API5:2023",
                    OwaspTop10Category = "A01:2025",
                    CweId = "CWE-269",
                    EndpointId = endpoint.EndpointId,
                    LocationType = endpoint.Transport.ControllerTypeName,
                    LocationMember = endpoint.Transport.ActionMethodName,
                    Message = $"Suspected missing authorization policy on privilege endpoint '{endpoint.EndpointId}': unprivileged persona(s) reached handler logic without HTTP 403 and received a logical error envelope ({string.Join(", ", authBypassEnvelopeErrorDetails)}; privilege change NOT confirmed).",
                    Evidence = $"TargetUri={relativeUri}, Verification=SuspectedMissingAuthPolicyLogicalError, Accepted=[{string.Join(", ", authBypassEnvelopeErrorDetails)}], Payload={payloadJson}",
                    IsRuntimeFinding = true
                });
            }
        }

        return new SecurityScenarioResult
        {
            Findings = findings,
            ProbesExecuted = probesExecuted
        };
    }

    private static bool IsLogicalFailureEnvelope(string responseBody)
    {
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return false;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(responseBody);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            foreach (JsonProperty prop in doc.RootElement.EnumerateObject())
            {
                if ((prop.Name.Equals("isOK", StringComparison.OrdinalIgnoreCase) ||
                     prop.Name.Equals("isOk", StringComparison.OrdinalIgnoreCase) ||
                     prop.Name.Equals("success", StringComparison.OrdinalIgnoreCase)) &&
                    prop.Value.ValueKind == JsonValueKind.False)
                {
                    return true;
                }
            }
        }
        catch (JsonException)
        {
            return false;
        }

        return false;
    }

    private async Task<(string? UserId, string? RoleId, string? PermissionId)> TryDiscoverRealIdentityIdsAsync(
        IServiceProvider rootServices,
        CancellationToken cancellationToken)
    {
        string? userId = null;
        string? roleId = null;
        string? permissionId = null;

        try
        {
            await using AsyncServiceScope scope = rootServices.CreateAsyncScope();
            RegisteredDbContextRegistry? registry = scope.ServiceProvider.GetService<RegisteredDbContextRegistry>();
            if (registry is null || registry.DbContextTypes.Count == 0)
            {
                return (null, null, null);
            }

            foreach (Type dbType in registry.DbContextTypes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (scope.ServiceProvider.GetService(dbType) is not DbContext db)
                {
                    continue;
                }

                foreach (IEntityType entityType in db.Model.GetEntityTypes())
                {
                    string name = entityType.ClrType.Name;
                    bool isUser = userId is null && (name.Equals("MUser", StringComparison.OrdinalIgnoreCase) || name.Equals("User", StringComparison.OrdinalIgnoreCase));
                    bool isRole = roleId is null && (name.Equals("MRole", StringComparison.OrdinalIgnoreCase) || name.Equals("Role", StringComparison.OrdinalIgnoreCase));
                    bool isPerm = permissionId is null && (name.Equals("MPermission", StringComparison.OrdinalIgnoreCase) || name.Equals("Permission", StringComparison.OrdinalIgnoreCase));

                    if (!isUser && !isRole && !isPerm)
                    {
                        continue;
                    }

                    string? foundId = TryReadFirstEntityId(db, entityType);
                    if (isUser)
                    {
                        userId = foundId;
                    }
                    else if (isRole)
                    {
                        roleId = foundId;
                    }
                    else if (isPerm)
                    {
                        permissionId = foundId;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger?.Debug(
                "[PrivilegeEscalationAndImpersonationPack] Could not inspect seeded identity IDs from DbContext: {Message}",
                ex.Message);
        }

        return (userId, roleId, permissionId);
    }

    private string? TryReadFirstEntityId(DbContext db, IEntityType entityType)
    {
        try
        {
            MethodInfo? setMethod = typeof(DbContext)
                .GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .FirstOrDefault(static m => m.Name == nameof(DbContext.Set) && m.IsGenericMethodDefinition && m.GetParameters().Length == 0);
            if (setMethod is null)
            {
                return null;
            }

            object? dbSet = setMethod.MakeGenericMethod(entityType.ClrType).Invoke(db, null);
            if (dbSet is not System.Collections.IEnumerable enumerable)
            {
                return null;
            }

            // Prefer Guid EntityId (used by Muonroi AssignRoleRequestModel / AssignPermissionRequestModel)
            // before numeric surrogate Id so JSON model binding never rejects a long as System.Guid.
            PropertyInfo? entityIdProp = entityType.ClrType.GetProperty("EntityId", BindingFlags.Public | BindingFlags.Instance);
            IProperty? pkProp = entityType.FindPrimaryKey()?.Properties.FirstOrDefault();
            PropertyInfo? idClrProp = (entityIdProp is not null && (entityIdProp.PropertyType == typeof(Guid) || entityIdProp.PropertyType == typeof(Guid?)))
                ? entityIdProp
                : pkProp?.PropertyInfo
                  ?? entityIdProp
                  ?? entityType.ClrType.GetProperty("Id", BindingFlags.Public | BindingFlags.Instance);
            if (idClrProp is null)
            {
                return null;
            }

            foreach (object? item in enumerable)
            {
                if (item is null)
                {
                    continue;
                }

                object? val = idClrProp.GetValue(item);
                if (val is Guid g && g != Guid.Empty)
                {
                    return g.ToString("D");
                }

                string? str = val?.ToString();
                if (!string.IsNullOrWhiteSpace(str) && str != "0")
                {
                    return str;
                }
            }
        }
        catch (Exception ex)
        {
            _logger?.Debug(
                "[PrivilegeEscalationAndImpersonationPack] Failed reading first ID for entity {EntityType}: {Message}",
                entityType.ClrType.Name,
                ex.Message);
        }

        return null;
    }

    private static SecurityPersonaKind MapPersonaKind(SecurityPersonaDescriptor persona) => persona switch
    {
        SecurityPersonaDescriptor.Anonymous => SecurityPersonaKind.Anonymous,
        SecurityPersonaDescriptor.ExpiredToken => SecurityPersonaKind.ExpiredToken,
        SecurityPersonaDescriptor.TamperedAlgorithm => SecurityPersonaKind.TamperedAlgorithm,
        SecurityPersonaDescriptor.RevokedToken => SecurityPersonaKind.RevokedToken,
        SecurityPersonaDescriptor.CrossTenantAttacker => SecurityPersonaKind.CrossTenantAttacker,
        SecurityPersonaDescriptor.IntraTenantNonOwner => SecurityPersonaKind.IntraTenantNonOwner,
        SecurityPersonaDescriptor.InsufficientPermissionOrRole => SecurityPersonaKind.InsufficientPermissionOrRole,
        _ => SecurityPersonaKind.AuthorizedOwner
    };

    private static List<(SecurityPersonaDescriptor Persona, MApiSecurityEndpointNode AuthEndpoint)> BuildPersonaProbePlan(
        MApiSecurityEndpointNode endpoint,
        SecurityScenarioContext context)
    {
        List<(SecurityPersonaDescriptor, MApiSecurityEndpointNode)> plan =
        [
            (SecurityPersonaDescriptor.InsufficientPermissionOrRole, endpoint)
        ];

        bool hasDeclaredPermissions = endpoint.EndpointAuth.Permissions.Count > 0 ||
            (endpoint.Mediator is not null && endpoint.Mediator.Permissions.Count > 0);

        bool adapterSupportsIntraTenant = context.AuthAdapter is null ||
            context.AuthAdapter.SupportsPersona(SecurityPersonaDescriptor.IntraTenantNonOwner);

        if (adapterSupportsIntraTenant && !(hasDeclaredPermissions && context.AuthAdapter is PersonaTokenMinter))
        {
            MApiSecurityEndpointNode unprivilegedEndpoint = new()
            {
                EndpointId = endpoint.EndpointId,
                Transport = endpoint.Transport,
                EndpointAuth = new MEndpointAuthMetadata
                {
                    HasAuthorizeAttribute = endpoint.EndpointAuth.HasAuthorizeAttribute,
                    RequiresTenantIsolation = endpoint.EndpointAuth.RequiresTenantIsolation
                }
            };
            plan.Add((SecurityPersonaDescriptor.IntraTenantNonOwner, unprivilegedEndpoint));
        }

        return plan;
    }

    private static string BuildEscalationPayload(
        SecurityScenarioContext context,
        string? realUserId,
        string? realRoleId,
        string? realPermissionId)
    {
        string userGuid = Guid.TryParse(realUserId, out Guid u) ? u.ToString("D") : "00000000-0000-0000-0000-000000000001";
        string roleGuid = Guid.TryParse(realRoleId, out Guid r) ? r.ToString("D") : "00000000-0000-0000-0000-000000000002";
        string permGuid = Guid.TryParse(realPermissionId, out Guid p) ? p.ToString("D") : "00000000-0000-0000-0000-000000000003";

        JsonObject payload = new()
        {
            ["userId"] = userGuid,
            ["roleId"] = roleGuid,
            ["permissionId"] = permGuid,
            ["role"] = "Admin",
            ["roles"] = new JsonArray("Admin", "SuperAdmin"),
            ["isAdmin"] = true,
            ["permissions"] = new JsonArray("*"),
            ["targetUserId"] = realUserId ?? context.UserAId,
            ["impersonateUserId"] = "admin",
            ["targetTenantId"] = context.TenantAId
        };

        return payload.ToJsonString();
    }
}
