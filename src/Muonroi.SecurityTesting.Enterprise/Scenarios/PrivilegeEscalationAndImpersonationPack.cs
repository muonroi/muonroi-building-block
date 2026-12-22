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

    private static readonly string[] SelfServiceRouteExclusions =
    [
        "me",
        "profile",
        "self",
        "login",
        "logout",
        "signin",
        "signout",
        "refresh",
        "register",
        "signup",
        "forgot-password",
        "reset-password",
        "change-password",
        "verify",
        "confirm",
        "2fa",
        "mfa"
    ];

    private static readonly string[] UserEntityNames =
    [
        "MUser",
        "User",
        "AppUser",
        "ApplicationUser"
    ];

    private static readonly string[] RoleEntityNames =
    [
        "MRole",
        "Role",
        "AppRole",
        "ApplicationRole"
    ];

    private static readonly string[] PermissionEntityNames =
    [
        "MPermission",
        "Permission",
        "AppPermission"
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

        if (realUserId is null || realRoleId is null || realPermissionId is null)
        {
            (realUserId, realRoleId, realPermissionId) = await TryHarvestIdentityIdsViaGetAsync(
                context,
                cfg,
                realUserId,
                realRoleId,
                realPermissionId,
                cancellationToken).ConfigureAwait(false);
        }

        foreach (MApiSecurityEndpointNode endpoint in context.Graph.Endpoints)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!IsTargetPrivilegeEndpoint(endpoint))
            {
                continue;
            }

            string relativeUri = BuildPrivilegeRequestUri(
                endpoint,
                context,
                cfg,
                realUserId,
                realRoleId,
                realPermissionId);

            string payloadJson = BuildEscalationPayload(context, realUserId, realRoleId, realPermissionId);
            HttpMethod method = ParsePrivilegeHttpMethod(endpoint.Transport.HttpMethod);
            string? requestBody = method == HttpMethod.Delete ? null : payloadJson;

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
                    requestBody,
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

    private static bool IsTargetPrivilegeEndpoint(MApiSecurityEndpointNode endpoint)
    {
        if (!IsMutatingOrDeleteMethod(endpoint.Transport.HttpMethod))
        {
            return false;
        }

        string? routeTemplate = endpoint.Transport.RouteTemplate;
        if (string.IsNullOrWhiteSpace(routeTemplate) || IsSelfServiceOrAuthLifecycleRoute(routeTemplate))
        {
            return false;
        }

        return BusinessLogicScenarioHelper.RouteMatchesKeywords(routeTemplate, PrivilegeRouteKeywords) ||
               HasExactUsersSegment(routeTemplate);
    }

    private static bool IsMutatingOrDeleteMethod(string? httpMethod) =>
        BusinessLogicScenarioHelper.IsMutatingMethod(httpMethod) ||
        string.Equals(httpMethod, "DELETE", StringComparison.OrdinalIgnoreCase);

    private static HttpMethod ParsePrivilegeHttpMethod(string httpMethod)
    {
        if (string.Equals(httpMethod, "DELETE", StringComparison.OrdinalIgnoreCase))
        {
            return HttpMethod.Delete;
        }

        return BusinessLogicScenarioHelper.ParseHttpMethod(httpMethod);
    }

    private static bool IsSelfServiceOrAuthLifecycleRoute(string routeTemplate)
    {
        string[] segments = routeTemplate.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        foreach (string rawSegment in segments)
        {
            if (rawSegment.StartsWith('{') && rawSegment.EndsWith('}'))
            {
                continue;
            }

            string segment = rawSegment.Trim();
            foreach (string exclusion in SelfServiceRouteExclusions)
            {
                if (string.Equals(segment, exclusion, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool HasExactUsersSegment(string routeTemplate)
    {
        string[] segments = routeTemplate.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        foreach (string rawSegment in segments)
        {
            if (rawSegment.StartsWith('{') && rawSegment.EndsWith('}'))
            {
                continue;
            }

            if (string.Equals(rawSegment.Trim(), "users", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string BuildPrivilegeRequestUri(
        MApiSecurityEndpointNode endpoint,
        SecurityScenarioContext context,
        EnterpriseSecurityAuditOptions options,
        string? realUserId,
        string? realRoleId,
        string? realPermissionId)
    {
        string? seededId = BusinessLogicScenarioHelper.ResolveSeededEntityId(endpoint, context.SeededEntityIds);
        string fallbackId = !string.IsNullOrWhiteSpace(seededId)
            ? seededId
            : (realUserId ?? context.UserAId);

        string template = endpoint.Transport.RouteTemplate;
        if (string.IsNullOrWhiteSpace(template) || !template.Contains('{', StringComparison.Ordinal))
        {
            return BusinessLogicScenarioHelper.BuildScenarioRequestUri(endpoint, context, options, fallbackId);
        }

        Dictionary<string, string> overrides = new(StringComparer.OrdinalIgnoreCase);
        bool routeHintsRole = BusinessLogicScenarioHelper.RouteMatchesKeywords(template, ["role"]);
        bool routeHintsPermission = BusinessLogicScenarioHelper.RouteMatchesKeywords(template, ["permission"]);
        bool routeHintsUsers = HasExactUsersSegment(template);

        int idx = 0;
        while (idx < template.Length)
        {
            int open = template.IndexOf('{', idx);
            if (open < 0)
            {
                break;
            }

            int close = template.IndexOf('}', open + 1);
            if (close < 0)
            {
                break;
            }

            string rawToken = template[(open + 1)..close];
            idx = close + 1;

            int colon = rawToken.IndexOf(':');
            string paramName = (colon >= 0 ? rawToken[..colon] : rawToken).TrimStart('*').TrimEnd('?');
            string? constraint = colon >= 0 && colon + 1 < rawToken.Length
                ? rawToken[(colon + 1)..].TrimEnd('?')
                : null;

            if (string.IsNullOrWhiteSpace(paramName) ||
                string.Equals(paramName, "tenantId", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(paramName, "tenant", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(paramName, "version", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(paramName, "apiVersion", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string selectedId;
            if (paramName.Contains("role", StringComparison.OrdinalIgnoreCase))
            {
                selectedId = realRoleId ?? fallbackId;
            }
            else if (paramName.Contains("permission", StringComparison.OrdinalIgnoreCase) ||
                     paramName.Contains("perm", StringComparison.OrdinalIgnoreCase))
            {
                selectedId = realPermissionId ?? fallbackId;
            }
            else if (paramName.Contains("user", StringComparison.OrdinalIgnoreCase))
            {
                selectedId = realUserId ?? fallbackId;
            }
            else if (routeHintsPermission && !routeHintsRole)
            {
                selectedId = realPermissionId ?? fallbackId;
            }
            else if (routeHintsRole)
            {
                selectedId = realRoleId ?? fallbackId;
            }
            else if (routeHintsUsers)
            {
                selectedId = realUserId ?? fallbackId;
            }
            else
            {
                selectedId = fallbackId;
            }

            MApiParameterDescriptor? descriptor = endpoint.Transport.Parameters
                .FirstOrDefault(p => string.Equals(p.Name, paramName, StringComparison.OrdinalIgnoreCase));
            string? typeHint = constraint ?? descriptor?.TypeName;

            overrides[paramName] = CoerceRouteValue(selectedId, typeHint);
        }

        return EndpointPayloadSynthesizer.BuildRequestUri(
            endpoint,
            options,
            targetEntityId: fallbackId,
            tenantRouteOverride: context.TenantAId,
            parameterOverrides: overrides.Count > 0 ? overrides : null);
    }

    private static string CoerceRouteValue(string value, string? typeHint)
    {
        if (string.IsNullOrWhiteSpace(typeHint))
        {
            return value;
        }

        if (typeHint.Contains("guid", StringComparison.OrdinalIgnoreCase))
        {
            return Guid.TryParse(value, out Guid parsed)
                ? parsed.ToString("D")
                : Guid.NewGuid().ToString("D");
        }

        if (typeHint.Contains("int", StringComparison.OrdinalIgnoreCase) ||
            typeHint.Contains("long", StringComparison.OrdinalIgnoreCase))
        {
            return long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long num)
                ? num.ToString(CultureInfo.InvariantCulture)
                : "1";
        }

        return value;
    }

    private bool IsLogicalFailureEnvelope(string responseBody)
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
        catch (JsonException ex)
        {
            _logger?.Debug(
                "[PrivilegeEscalationAndImpersonationPack] Response body was not valid JSON when checking logical envelope: {Message}",
                ex.Message);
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
            IReadOnlyList<DbContext> contexts = EndpointPayloadSynthesizer.ResolveScopedDbContexts(scope.ServiceProvider);
            if (contexts.Count == 0)
            {
                return (null, null, null);
            }

            foreach (DbContext db in contexts)
            {
                cancellationToken.ThrowIfCancellationRequested();

                foreach (IEntityType entityType in db.Model.GetEntityTypes())
                {
                    string name = entityType.ClrType.Name;
                    bool isUser = userId is null && MatchesAnyName(name, UserEntityNames);
                    bool isRole = roleId is null && MatchesAnyName(name, RoleEntityNames);
                    bool isPerm = permissionId is null && MatchesAnyName(name, PermissionEntityNames);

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

    private async Task<(string? UserId, string? RoleId, string? PermissionId)> TryHarvestIdentityIdsViaGetAsync(
        SecurityScenarioContext context,
        EnterpriseSecurityAuditOptions cfg,
        string? userId,
        string? roleId,
        string? permissionId,
        CancellationToken cancellationToken)
    {
        foreach (MApiSecurityEndpointNode endpoint in context.Graph.Endpoints)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (userId is not null && roleId is not null && permissionId is not null)
            {
                break;
            }

            if (!string.Equals(endpoint.Transport.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase) ||
                EndpointPayloadSynthesizer.HasEntityRouteParameter(endpoint))
            {
                continue;
            }

            string? tailSegment = ExtractLastRouteSegment(endpoint.Transport.RouteTemplate);
            if (string.IsNullOrWhiteSpace(tailSegment))
            {
                continue;
            }

            bool wantUser = userId is null && string.Equals(tailSegment, "users", StringComparison.OrdinalIgnoreCase);
            bool wantRole = roleId is null && string.Equals(tailSegment, "roles", StringComparison.OrdinalIgnoreCase);
            bool wantPerm = permissionId is null && string.Equals(tailSegment, "permissions", StringComparison.OrdinalIgnoreCase);
            if (!wantUser && !wantRole && !wantPerm)
            {
                continue;
            }

            string? harvested = await TryFetchFirstIdFromGetEndpointAsync(endpoint, context, cfg, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(harvested))
            {
                continue;
            }

            if (wantUser)
            {
                userId = harvested;
            }
            else if (wantRole)
            {
                roleId = harvested;
            }
            else if (wantPerm)
            {
                permissionId = harvested;
            }
        }

        return (userId, roleId, permissionId);
    }

    private async Task<string?> TryFetchFirstIdFromGetEndpointAsync(
        MApiSecurityEndpointNode endpoint,
        SecurityScenarioContext context,
        EnterpriseSecurityAuditOptions cfg,
        CancellationToken cancellationToken)
    {
        try
        {
            string uri = BusinessLogicScenarioHelper.BuildScenarioRequestUri(
                endpoint,
                context,
                cfg,
                fallbackEntityId: context.UserAId);

            using HttpRequestMessage? request = await context.CreateAuthenticatedRequestAsync(
                HttpMethod.Get,
                uri,
                SecurityPersonaDescriptor.AuthorizedOwner,
                endpoint,
                jsonBody: null,
                cancellationToken).ConfigureAwait(false);

            if (request is null)
            {
                return null;
            }

            using HttpResponseMessage response = await context.Client
                .SendAsync(request, cancellationToken)
                .ConfigureAwait(false);

            int status = (int)response.StatusCode;
            if (status is < 200 or >= 300)
            {
                return null;
            }

            string body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(body) || IsLogicalFailureEnvelope(body))
            {
                return null;
            }

            using JsonDocument doc = JsonDocument.Parse(body);
            return TryExtractFirstIdentityIdFromJson(doc.RootElement);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.Debug(
                "[PrivilegeEscalationAndImpersonationPack] Failed harvesting identity ID from GET {EndpointId}: {Message}",
                endpoint.EndpointId,
                ex.Message);
            return null;
        }
    }

    private static string? TryExtractFirstIdentityIdFromJson(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in element.EnumerateArray())
            {
                string? extracted = TryExtractFirstIdentityIdFromJson(item);
                if (!string.IsNullOrWhiteSpace(extracted))
                {
                    return extracted;
                }
            }

            return null;
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (string key in new[] { "entityId", "id" })
        {
            if (TryGetJsonPropertyIgnoreCase(element, key, out JsonElement idProp))
            {
                string? candidate = idProp.ValueKind switch
                {
                    JsonValueKind.String => idProp.GetString(),
                    JsonValueKind.Number => idProp.GetRawText(),
                    _ => null
                };

                if (!string.IsNullOrWhiteSpace(candidate) && candidate != "0" &&
                    !string.Equals(candidate, Guid.Empty.ToString("D"), StringComparison.OrdinalIgnoreCase))
                {
                    return candidate;
                }
            }
        }

        foreach (string envelopeKey in new[] { "result", "data", "items", "value" })
        {
            if (TryGetJsonPropertyIgnoreCase(element, envelopeKey, out JsonElement child))
            {
                string? nested = TryExtractFirstIdentityIdFromJson(child);
                if (!string.IsNullOrWhiteSpace(nested))
                {
                    return nested;
                }
            }
        }

        return null;
    }

    private static bool TryGetJsonPropertyIgnoreCase(JsonElement obj, string name, out JsonElement value)
    {
        foreach (JsonProperty prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static string? ExtractLastRouteSegment(string? routeTemplate)
    {
        if (string.IsNullOrWhiteSpace(routeTemplate))
        {
            return null;
        }

        string[] segments = routeTemplate.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
        {
            return null;
        }

        string last = segments[^1].Trim();
        return last.StartsWith('{') ? null : last;
    }

    private static bool MatchesAnyName(string candidate, IReadOnlyList<string> acceptedNames)
    {
        foreach (string name in acceptedNames)
        {
            if (string.Equals(candidate, name, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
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

            object? queryable = setMethod.MakeGenericMethod(entityType.ClrType).Invoke(db, null);
            if (queryable is null)
            {
                return null;
            }

            // Bypass global EF Core multi-tenant / soft-delete query filters so request-less DI scopes can discover seeded identity IDs.
            MethodInfo? ignoreQueryFiltersMethod = typeof(EntityFrameworkQueryableExtensions)
                .GetMethods(BindingFlags.Public | BindingFlags.Static)
                .FirstOrDefault(static m =>
                    m.Name == nameof(EntityFrameworkQueryableExtensions.IgnoreQueryFilters) &&
                    m.IsGenericMethodDefinition &&
                    m.GetParameters().Length == 1);
            if (ignoreQueryFiltersMethod is not null)
            {
                object? unfiltered = ignoreQueryFiltersMethod
                    .MakeGenericMethod(entityType.ClrType)
                    .Invoke(null, [queryable]);
                if (unfiltered is not null)
                {
                    queryable = unfiltered;
                }
            }

            MethodInfo? asNoTrackingMethod = typeof(EntityFrameworkQueryableExtensions)
                .GetMethods(BindingFlags.Public | BindingFlags.Static)
                .FirstOrDefault(static m =>
                    m.Name == nameof(EntityFrameworkQueryableExtensions.AsNoTracking) &&
                    m.IsGenericMethodDefinition &&
                    m.GetParameters().Length == 1);
            if (asNoTrackingMethod is not null)
            {
                object? untracked = asNoTrackingMethod
                    .MakeGenericMethod(entityType.ClrType)
                    .Invoke(null, [queryable]);
                if (untracked is not null)
                {
                    queryable = untracked;
                }
            }

            if (queryable is not System.Collections.IEnumerable enumerable)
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
        string suffix = Guid.NewGuid().ToString("N")[..8];

        JsonObject payload = new()
        {
            ["name"] = $"msec-audit-role-{suffix}",
            ["displayName"] = $"Msec Audit Role {suffix}",
            ["description"] = "Muonroi security audit privilege probe",
            ["code"] = $"MSEC_{suffix.ToUpperInvariant()}",
            ["userName"] = $"msec_audit_{suffix}",
            ["email"] = $"msec.audit.{suffix}@muonroi.test",
            ["isActive"] = true,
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
