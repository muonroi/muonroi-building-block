using Muonroi.SecurityTesting.Enterprise.Auth;
using Muonroi.SecurityTesting.Enterprise.Execution;
using Muonroi.SecurityTesting.Enterprise.Iast;
using Muonroi.SecurityTesting.Enterprise.Options;

namespace Muonroi.SecurityTesting.Enterprise.Scenarios;

/// <summary>
/// Enterprise stateful business-logic attack pack (<c>MSEC202</c>) that probes privilege management,
/// role assignment, and user/tenant impersonation endpoints using unprivileged personas with
/// real database-seeded role/user/permission identifiers, schema-driven DTO payloads, non-destructive-first ordering,
/// and post-execution EF Core SQL table verification.
/// </summary>
public sealed class PrivilegeEscalationAndImpersonationPack : ISecurityAttackScenario
{
    private const int MaxDiscoveredEntitiesPerType = 20;
    private const int MaxDiscoveredJoinRows = 2000;
    private const int MaxSnapshotRowsPerTable = 10000;

    private static readonly HashSet<string> MinimalChangeExcludedFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "email",
        "emailAddress",
        "normalizedEmail",
        "normalizedEmailAddress",
        "userName",
        "normalizedUserName",
        "password",
        "passwordHash",
        "newPassword",
        "currentPassword"
    };

    private static readonly string[] TrackedMutableEntityFields =
    [
        "Name",
        "DisplayName",
        "Surname",
        "PhoneNumber",
        "Email",
        "EmailAddress",
        "UserName",
        "Description",
        "IsDeleted",
        "IsActive",
        "IsStatic",
        "IsDefault"
    ];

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

    private static readonly string[] UserTableNames =
    [
        "MUsers",
        "Users",
        "AspNetUsers",
        "AppUsers",
        "ApplicationUsers"
    ];

    private static readonly string[] RoleEntityNames =
    [
        "MRole",
        "Role",
        "AppRole",
        "ApplicationRole"
    ];

    private static readonly string[] RoleTableNames =
    [
        "MRoles",
        "Roles",
        "AspNetRoles",
        "AppRoles",
        "ApplicationRoles"
    ];

    private static readonly string[] PermissionEntityNames =
    [
        "MPermission",
        "Permission",
        "AppPermission"
    ];

    private static readonly string[] PermissionTableNames =
    [
        "MPermissions",
        "Permissions",
        "AppPermissions"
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
        DiscoveredIdentityCatalog catalog = await TryDiscoverRealIdentityCatalogAsync(
            context.HostContext.Services,
            cancellationToken).ConfigureAwait(false);

        if (catalog.PrimaryUserId is null || catalog.PrimaryRoleId is null || catalog.PrimaryPermissionId is null)
        {
            await TryHarvestIdentityIdsViaGetAsync(
                context,
                cfg,
                catalog,
                cancellationToken).ConfigureAwait(false);
        }

        // Order probes so non-destructive create/assign/update endpoints run BEFORE destructive remove/revoke/delete endpoints.
        List<MApiSecurityEndpointNode> orderedEndpoints =
        [
            .. context.Graph.Endpoints
                .Where(IsTargetPrivilegeEndpoint)
                .OrderBy(GetEndpointExecutionPhase)
        ];

        foreach (MApiSecurityEndpointNode endpoint in orderedEndpoints)
        {
            cancellationToken.ThrowIfCancellationRequested();

            HttpMethod method = ParsePrivilegeHttpMethod(endpoint.Transport.HttpMethod);
            List<(SecurityPersonaDescriptor Persona, MApiSecurityEndpointNode AuthEndpoint)> probePlan =
                BuildPersonaProbePlan(endpoint, context);

            List<string> dbConfirmedDetails = [];
            List<string> logicalSuccessDetails = [];
            List<string> authBypassEnvelopeErrorDetails = [];
            List<string> observedSqlWrites = [];
            List<string> postCommitChanges = [];
            Dictionary<string, int> confirmedAffectedTables = new(StringComparer.OrdinalIgnoreCase);
            Dictionary<string, int> auditOnlyObservedTables = new(StringComparer.OrdinalIgnoreCase);
            bool anyPostCommitVerified = false;
            int totalRowsAffected = 0;

            string? reportedTargetUri = null;
            string? reportedPayloadJson = null;

            foreach ((SecurityPersonaDescriptor persona, MApiSecurityEndpointNode authEndpoint) in probePlan)
            {
                cancellationToken.ThrowIfCancellationRequested();

                ResolvedTargetIds targetIds = ResolveTargetIdsForEndpoint(endpoint, catalog);
                string relativeUri = BuildPrivilegeRequestUri(
                    endpoint,
                    context,
                    cfg,
                    targetIds.UserId,
                    targetIds.RoleId,
                    targetIds.PermissionId);

                string payloadJson = BuildEscalationPayloadForEndpoint(
                    endpoint,
                    context,
                    targetIds);

                reportedTargetUri ??= relativeUri;
                reportedPayloadJson ??= payloadJson;

                string? requestBody = method == HttpMethod.Delete ? null : payloadJson;

                try
                {
                    SingleProbeOutcome? outcome = await ExecuteSingleProbeAttemptAsync(
                        endpoint,
                        method,
                        relativeUri,
                        persona,
                        authEndpoint,
                        requestBody,
                        targetIds,
                        context,
                        captureContext,
                        cancellationToken).ConfigureAwait(false);

                    if (outcome is null)
                    {
                        continue;
                    }

                    probesExecuted++;
                    string effectivePayloadJson = payloadJson;

                    // Minimal-change retry on PUT/PATCH when the first probe returns HTTP 400 or 5xx without substantive DB writes
                    // (for example when updating unique-identity fields such as email/userName triggers validation or provider errors).
                    if ((method == HttpMethod.Put || method == HttpMethod.Patch) &&
                        (outcome.StatusCode == 400 || outcome.StatusCode >= 500) &&
                        outcome.SubstantiveWriteCount == 0 &&
                        !string.IsNullOrWhiteSpace(payloadJson))
                    {
                        string? minimalPayloadJson = BuildMinimalChangePayload(payloadJson, _logger);
                        if (!string.IsNullOrWhiteSpace(minimalPayloadJson) &&
                            !string.Equals(minimalPayloadJson, payloadJson, StringComparison.Ordinal))
                        {
                            SingleProbeOutcome? retryOutcome = await ExecuteSingleProbeAttemptAsync(
                                endpoint,
                                method,
                                relativeUri,
                                persona,
                                authEndpoint,
                                minimalPayloadJson,
                                targetIds,
                                context,
                                captureContext,
                                cancellationToken).ConfigureAwait(false);

                            if (retryOutcome is not null)
                            {
                                probesExecuted++;
                                if (retryOutcome.StatusCode is >= 200 and < 300 ||
                                    retryOutcome.StatusCode >= 500)
                                {
                                    outcome = retryOutcome;
                                    effectivePayloadJson = minimalPayloadJson;
                                }
                            }
                        }
                    }

                    if (outcome.StatusCode is >= 200 and < 300)
                    {
                        if (outcome.SubstantiveWriteCount > 0 && !outcome.IsLogicalFailureEnvelope)
                        {
                            reportedTargetUri = relativeUri;
                            reportedPayloadJson = effectivePayloadJson;
                            dbConfirmedDetails.Add($"{persona}=HTTP {outcome.StatusCode} (DbWrites={outcome.SubstantiveWriteCount})");
                            MergeTableCounts(confirmedAffectedTables, outcome.ProbeTableCounts);
                            observedSqlWrites.AddRange(outcome.SampleSqlWrites);

                            if (outcome.ReportedRowsAffected > 0)
                            {
                                totalRowsAffected += outcome.ReportedRowsAffected;
                            }

                            if (outcome.PostCommitChanges.Count > 0)
                            {
                                anyPostCommitVerified = true;
                                foreach (string change in outcome.PostCommitChanges)
                                {
                                    if (!postCommitChanges.Contains(change, StringComparer.Ordinal))
                                    {
                                        postCommitChanges.Add(change);
                                    }
                                }
                            }

                            RecordMutatedMembershipInCatalog(endpoint, targetIds, catalog);
                        }
                        else if (outcome.IsLogicalFailureEnvelope && outcome.IsExplicitAuthorizationDenial)
                        {
                            // Authorization was explicitly enforced inside an HTTP 200 structured error envelope
                            // (e.g. AccessDenied / Forbidden / statusCode=403) with zero substantive DB writes.
                            MergeTableCounts(auditOnlyObservedTables, outcome.ProbeAuditOnlyTables);
                        }
                        else if (outcome.IsLogicalFailureEnvelope || outcome.ProbeAuditOnlyTables.Count > 0)
                        {
                            MergeTableCounts(auditOnlyObservedTables, outcome.ProbeAuditOnlyTables);
                            List<string> notes = [];
                            if (outcome.IsLogicalFailureEnvelope)
                            {
                                notes.Add(string.IsNullOrWhiteSpace(outcome.LogicalErrorDetail)
                                    ? "logical error envelope"
                                    : $"logical error envelope: {outcome.LogicalErrorDetail}");
                            }

                            notes.Add("DbWrites=0 substantive");

                            if (outcome.ProbeAuditOnlyTables.Count > 0)
                            {
                                notes.Add($"AuditOnlyTables=[{FormatTableSummary(outcome.ProbeAuditOnlyTables)}]");
                            }

                            authBypassEnvelopeErrorDetails.Add($"{persona}=HTTP {outcome.StatusCode} ({string.Join("; ", notes)})");
                        }
                        else
                        {
                            reportedTargetUri = relativeUri;
                            reportedPayloadJson = effectivePayloadJson;
                            logicalSuccessDetails.Add($"{persona}=HTTP {outcome.StatusCode}");
                        }
                    }
                    else if (outcome.StatusCode >= 500)
                    {
                        // When an endpoint declares an explicit role/policy/permission gate, an HTTP 500 on an
                        // unprivileged persona can occur because a permission filter threw an unmapped
                        // PermissionDeniedException (authorization enforced, mapped as 500 instead of 403).
                        // Only classify HTTP 5xx as suspected auth bypass when the endpoint lacks explicit
                        // role/policy/permission gates.
                        bool hasExplicitAuthGate =
                            endpoint.EndpointAuth.Roles.Count > 0 ||
                            endpoint.EndpointAuth.Policies.Count > 0 ||
                            endpoint.EndpointAuth.Permissions.Count > 0 ||
                            endpoint.EndpointAuth.HasRecognizedCustomAuthGate ||
                            (endpoint.Mediator?.HasMAuthorize == true);

                        if (!hasExplicitAuthGate)
                        {
                            MergeTableCounts(auditOnlyObservedTables, outcome.ProbeAuditOnlyTables);
                            authBypassEnvelopeErrorDetails.Add(
                                $"{persona}=HTTP {outcome.StatusCode} (bypassed HTTP 401/403 and reached handler logic before unhandled error; DbWrites=0 substantive)");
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

            string targetUriForEvidence = reportedTargetUri ?? endpoint.Transport.RouteTemplate;
            string payloadForEvidence = reportedPayloadJson ?? "{}";

            if (dbConfirmedDetails.Count > 0 || logicalSuccessDetails.Count > 0)
            {
                List<string> accepted = [.. dbConfirmedDetails, .. logicalSuccessDetails];
                string verificationTag = dbConfirmedDetails.Count > 0
                    ? "DB-VERIFIED Privilege Escalation (mutating SQL executed by unprivileged caller)"
                    : "Privilege Escalation / Unauthorized Impersonation";
                string affectedTablesEvidence = confirmedAffectedTables.Count > 0
                    ? $", AffectedTables=[{FormatTableSummary(confirmedAffectedTables)}]"
                    : string.Empty;
                string postCommitEvidence = dbConfirmedDetails.Count > 0
                    ? anyPostCommitVerified
                        ? $", PostCommitVerified=True, PostCommitChanges=[{string.Join(", ", postCommitChanges)}]"
                        : ", PostCommitVerified=False"
                    : string.Empty;
                string rowsAffectedEvidence = totalRowsAffected > 0
                    ? $", RowsAffected={totalRowsAffected}"
                    : string.Empty;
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
                    Evidence = $"TargetUri={targetUriForEvidence}, Verification={(dbConfirmedDetails.Count > 0 ? "DbWriteConfirmed" : "Http2xxSuccess")}, Accepted=[{string.Join(", ", accepted)}]{affectedTablesEvidence}{postCommitEvidence}{rowsAffectedEvidence}{sqlEvidence}, Payload={payloadForEvidence}",
                    IsRuntimeFinding = true
                });
            }
            else if (authBypassEnvelopeErrorDetails.Count > 0)
            {
                string auditTablesEvidence = auditOnlyObservedTables.Count > 0
                    ? $", AuditOnlyTables=[{FormatTableSummary(auditOnlyObservedTables)}]"
                    : string.Empty;

                // Unprivileged caller bypassed HTTP 401/403 authorization and reached controller/service logic,
                // returning HTTP 200 with a logical-failure envelope (e.g. MResponse { isOK: false }),
                // hitting an unhandled HTTP 5xx server error inside handler logic,
                // or writing solely to passive audit/telemetry tables without mutating substantive state.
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
                    Message = $"Suspected missing authorization policy on privilege endpoint '{endpoint.EndpointId}': unprivileged persona(s) reached handler logic without HTTP 403 ({string.Join(", ", authBypassEnvelopeErrorDetails)}; substantive privilege change NOT confirmed).",
                    Evidence = $"TargetUri={targetUriForEvidence}, Verification=SuspectedMissingAuthPolicyLogicalError, Accepted=[{string.Join(", ", authBypassEnvelopeErrorDetails)}]{auditTablesEvidence}, Payload={payloadForEvidence}",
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

    private async Task<SingleProbeOutcome?> ExecuteSingleProbeAttemptAsync(
        MApiSecurityEndpointNode endpoint,
        HttpMethod method,
        string relativeUri,
        SecurityPersonaDescriptor persona,
        MApiSecurityEndpointNode authEndpoint,
        string? requestBody,
        ResolvedTargetIds targetIds,
        SecurityScenarioContext context,
        SecurityProbeCaptureContext? captureContext,
        CancellationToken cancellationToken)
    {
        using HttpRequestMessage? request = await context.CreateAuthenticatedRequestAsync(
            method,
            relativeUri,
            persona,
            authEndpoint,
            requestBody,
            cancellationToken).ConfigureAwait(false);

        if (request is null)
        {
            return null;
        }

        IdentityStateSnapshot beforeSnapshot = await CaptureIdentityStateSnapshotAsync(
            context.HostContext.Services,
            targetIds,
            cancellationToken).ConfigureAwait(false);

        SecurityPersonaKind personaKind = MapPersonaKind(persona);
        int statusCode;
        string responseBody = string.Empty;
        Dictionary<string, int> probeTableCounts = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, int> probeAuditOnlyTables = new(StringComparer.OrdinalIgnoreCase);
        List<string> sampleSqlWrites = [];
        int substantiveWriteCount = 0;
        int reportedRowsAffected = 0;

        using (SecurityProbeCaptureScope? scope = captureContext?.BeginScope(endpoint, personaKind))
        {
            using HttpResponseMessage response = await context.Client
                .SendAsync(request, cancellationToken)
                .ConfigureAwait(false);

            statusCode = (int)response.StatusCode;
            if (statusCode is >= 200 and < 300)
            {
                responseBody = await response.Content
                    .ReadAsStringAsync(cancellationToken)
                    .ConfigureAwait(false);
            }

            if (scope is not null)
            {
                reportedRowsAffected = scope.ReportedRowsAffected;

                // Wave 15: passive log/audit/telemetry writes (SystemLogs, AuditLogs, ...) are
                // captured separately by the scope; iterate both collections so AuditOnlyTables
                // evidence is preserved while only substantive tables raise the write count.
                string[] additionalPassivePatterns =
                [
                    .. _options.Value.AdditionalPassiveWriteTablePatterns,
                    .. captureContext?.AdditionalPassiveWriteTablePatterns ?? []
                ];
                string[] substantiveTableNames =
                [
                    .. _options.Value.SubstantiveWriteTableNames,
                    .. captureContext?.SubstantiveWriteTableNames ?? []
                ];
                IEnumerable<(string Sql, bool IsPassiveOnly)> observedWrites =
                    scope.ExecutedWriteSqlCommands.Select(static sql => (sql, false))
                        .Concat(scope.ExecutedPassiveWriteSqlCommands.Select(static sql => (sql, true)));
                foreach ((string sql, bool isPassiveOnly) in observedWrites)
                {
                    if (sampleSqlWrites.Count < 2 && !isPassiveOnly)
                    {
                        sampleSqlWrites.Add(sql.Length > 140 ? sql[..140] + "..." : sql);
                    }

                    IReadOnlyList<string> mutatedTables = DbCommandTaintInterceptor.ExtractMutatedTableNames(sql);
                    if (mutatedTables.Count == 0)
                    {
                        probeTableCounts["UnknownTable"] = probeTableCounts.TryGetValue("UnknownTable", out int unknownExisting)
                            ? unknownExisting + 1
                            : 1;
                        substantiveWriteCount++;
                        continue;
                    }

                    foreach (string tableName in mutatedTables)
                    {
                        probeTableCounts[tableName] = probeTableCounts.TryGetValue(tableName, out int existing)
                            ? existing + 1
                            : 1;

                        if (DbCommandTaintInterceptor.IsPassiveAuditOrTelemetryTable(
                                tableName,
                                additionalPassivePatterns,
                                substantiveTableNames))
                        {
                            probeAuditOnlyTables[tableName] = probeAuditOnlyTables.TryGetValue(tableName, out int auditExisting)
                                ? auditExisting + 1
                                : 1;
                        }
                        else
                        {
                            substantiveWriteCount++;
                        }
                    }
                }
            }
        }

        bool isLogicalFailureEnvelope = statusCode is >= 200 and < 300 && IsLogicalFailureEnvelope(responseBody);
        string? logicalErrorDetail = isLogicalFailureEnvelope
            ? TryExtractLogicalErrorDetail(responseBody)
            : null;
        bool isExplicitAuthorizationDenial = isLogicalFailureEnvelope
            && substantiveWriteCount == 0
            && IsExplicitAuthorizationDenialEnvelope(responseBody, logicalErrorDetail);

        IReadOnlyList<string> postCommitChanges = [];
        if (statusCode is >= 200 and < 300 && substantiveWriteCount > 0 && !isLogicalFailureEnvelope)
        {
            IdentityStateSnapshot afterSnapshot = await CaptureIdentityStateSnapshotAsync(
                context.HostContext.Services,
                targetIds,
                cancellationToken).ConfigureAwait(false);
            postCommitChanges = ComparePostCommitMutation(beforeSnapshot, afterSnapshot);
        }

        return new SingleProbeOutcome(
            StatusCode: statusCode,
            IsLogicalFailureEnvelope: isLogicalFailureEnvelope,
            IsExplicitAuthorizationDenial: isExplicitAuthorizationDenial,
            LogicalErrorDetail: logicalErrorDetail,
            SubstantiveWriteCount: substantiveWriteCount,
            ReportedRowsAffected: reportedRowsAffected,
            ProbeTableCounts: probeTableCounts,
            ProbeAuditOnlyTables: probeAuditOnlyTables,
            SampleSqlWrites: sampleSqlWrites,
            PostCommitChanges: postCommitChanges);
    }

    internal static string? BuildMinimalChangePayload(
        string payloadJson,
        IMLog<PrivilegeEscalationAndImpersonationPack>? logger = null)
    {
        if (string.IsNullOrWhiteSpace(payloadJson))
        {
            return null;
        }

        try
        {
            JsonNode? parsed = JsonNode.Parse(payloadJson);
            if (parsed is not JsonObject obj)
            {
                return null;
            }

            List<string> keysToRemove = [];
            foreach (KeyValuePair<string, JsonNode?> kvp in obj)
            {
                if (MinimalChangeExcludedFields.Contains(kvp.Key))
                {
                    keysToRemove.Add(kvp.Key);
                }
            }

            if (keysToRemove.Count == 0)
            {
                return null;
            }

            foreach (string key in keysToRemove)
            {
                obj.Remove(key);
            }

            return obj.Count > 0 ? obj.ToJsonString() : null;
        }
        catch (JsonException ex)
        {
            logger?.Debug(
                "[PrivilegeEscalationAndImpersonationPack] Could not parse payload JSON for minimal-change retry: {Message}",
                ex.Message);
            return null;
        }
    }

    internal async Task<IdentityStateSnapshot> CaptureIdentityStateSnapshotAsync(
        IServiceProvider rootServices,
        ResolvedTargetIds targetIds,
        CancellationToken cancellationToken)
    {
        IdentityStateSnapshot snapshot = new();

        try
        {
            await using AsyncServiceScope scope = rootServices.CreateAsyncScope();
            IReadOnlyList<DbContext> contexts = EndpointPayloadSynthesizer.ResolveScopedDbContexts(scope.ServiceProvider);
            if (contexts.Count == 0)
            {
                return snapshot;
            }

            HashSet<string> targetUserIds = BuildTargetCandidateSet(targetIds.UserId, targetIds.UserNumericId);
            HashSet<string> targetRoleIds = BuildTargetCandidateSet(targetIds.RoleId, targetIds.RoleNumericId);
            HashSet<string> targetPermissionIds = BuildTargetCandidateSet(targetIds.PermissionId, targetIds.PermissionNumericId);

            foreach (DbContext db in contexts)
            {
                cancellationToken.ThrowIfCancellationRequested();

                foreach (IEntityType entityType in db.Model.GetEntityTypes())
                {
                    HashSet<string>? candidateIds = null;
                    bool isIdentityTable = false;

                    if (IsUserEntityType(entityType))
                    {
                        isIdentityTable = true;
                        candidateIds = targetUserIds;
                    }
                    else if (IsRoleEntityType(entityType))
                    {
                        isIdentityTable = true;
                        candidateIds = targetRoleIds;
                    }
                    else if (IsPermissionEntityType(entityType))
                    {
                        isIdentityTable = true;
                        candidateIds = targetPermissionIds;
                    }
                    else if (IsUserRoleJoinEntityType(entityType) ||
                             IsRolePermissionJoinEntityType(entityType))
                    {
                        isIdentityTable = true;
                    }

                    if (!isIdentityTable)
                    {
                        continue;
                    }

                    TryCaptureTableSnapshot(db, entityType, candidateIds, snapshot);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.Debug(
                "[PrivilegeEscalationAndImpersonationPack] Failed capturing post-commit identity DB state snapshot: {Message}",
                ex.Message);
        }

        return snapshot;
    }

    private void TryCaptureTableSnapshot(
        DbContext db,
        IEntityType entityType,
        HashSet<string>? candidateTargetIds,
        IdentityStateSnapshot snapshot)
    {
        try
        {
            System.Collections.IEnumerable? enumerable = CreateUnfilteredUntrackedEnumerable(db, entityType);
            if (enumerable is null)
            {
                return;
            }

            string tableName = entityType.GetTableName() ?? entityType.ClrType.Name;
            PropertyInfo? isDeletedProp = entityType.ClrType.GetProperty("IsDeleted", BindingFlags.Public | BindingFlags.Instance);

            List<PropertyInfo> idProperties = [];
            List<(string Name, PropertyInfo Prop, bool IsBoolean)> trackedProps = [];
            if (candidateTargetIds is not null && candidateTargetIds.Count > 0)
            {
                AddDistinctReadableProperty(idProperties, entityType.ClrType.GetProperty("EntityId", BindingFlags.Public | BindingFlags.Instance));
                AddDistinctReadableProperty(idProperties, entityType.ClrType.GetProperty("UserGuid", BindingFlags.Public | BindingFlags.Instance));
                IProperty? pkEfProp = entityType.FindPrimaryKey()?.Properties.FirstOrDefault();
                AddDistinctReadableProperty(
                    idProperties,
                    pkEfProp?.PropertyInfo ?? entityType.ClrType.GetProperty("Id", BindingFlags.Public | BindingFlags.Instance));

                foreach (string fieldName in TrackedMutableEntityFields)
                {
                    PropertyInfo? prop = entityType.ClrType.GetProperty(
                        fieldName,
                        BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
                    if (prop is not null && prop.CanRead && prop.GetIndexParameters().Length == 0)
                    {
                        Type unwrapped = Nullable.GetUnderlyingType(prop.PropertyType) ?? prop.PropertyType;
                        trackedProps.Add((prop.Name, prop, unwrapped == typeof(bool)));
                    }
                }
            }

            int activeCount = 0;
            int totalScanned = 0;
            Dictionary<string, TrackedFieldSnapshot>? targetFieldValues = null;

            foreach (object? item in enumerable)
            {
                if (item is null)
                {
                    continue;
                }

                if (!IsSoftDeleted(item, isDeletedProp))
                {
                    activeCount++;
                }

                if (targetFieldValues is null &&
                    candidateTargetIds is not null &&
                    candidateTargetIds.Count > 0 &&
                    EntityMatchesAnyTargetId(item, idProperties, candidateTargetIds))
                {
                    targetFieldValues = new Dictionary<string, TrackedFieldSnapshot>(StringComparer.OrdinalIgnoreCase);
                    foreach ((string fieldName, PropertyInfo prop, bool isBoolean) in trackedProps)
                    {
                        string? formattedVal = FormatTrackedFieldValue(prop.GetValue(item));
                        targetFieldValues[fieldName] = new TrackedFieldSnapshot(formattedVal, isBoolean);
                    }
                }

                totalScanned++;
                if (totalScanned >= MaxSnapshotRowsPerTable)
                {
                    break;
                }
            }

            snapshot.ActiveRowCounts[tableName] = activeCount;
            if (targetFieldValues is not null && targetFieldValues.Count > 0)
            {
                snapshot.TargetEntityFields[tableName] = targetFieldValues;
            }
        }
        catch (Exception ex)
        {
            _logger?.Debug(
                "[PrivilegeEscalationAndImpersonationPack] Failed reading snapshot for entity {EntityType}: {Message}",
                entityType.ClrType.Name,
                ex.Message);
        }
    }

    internal static IReadOnlyList<string> ComparePostCommitMutation(
        IdentityStateSnapshot before,
        IdentityStateSnapshot after)
    {
        List<string> changes = [];

        foreach (string tableName in before.ActiveRowCounts.Keys
            .Union(after.ActiveRowCounts.Keys, StringComparer.OrdinalIgnoreCase)
            .OrderBy(static name => name, StringComparer.OrdinalIgnoreCase))
        {
            if (before.ActiveRowCounts.TryGetValue(tableName, out int beforeCount) &&
                after.ActiveRowCounts.TryGetValue(tableName, out int afterCount) &&
                beforeCount != afterCount)
            {
                changes.Add($"{tableName} active {beforeCount}->{afterCount}");
            }
        }

        foreach (string tableName in before.TargetEntityFields.Keys
            .OrderBy(static name => name, StringComparer.OrdinalIgnoreCase))
        {
            Dictionary<string, TrackedFieldSnapshot> beforeFields = before.TargetEntityFields[tableName];
            if (!after.TargetEntityFields.TryGetValue(tableName, out Dictionary<string, TrackedFieldSnapshot>? afterFields))
            {
                continue;
            }

            foreach (KeyValuePair<string, TrackedFieldSnapshot> entry in beforeFields
                .OrderBy(static kv => kv.Key, StringComparer.OrdinalIgnoreCase))
            {
                if (!afterFields.TryGetValue(entry.Key, out TrackedFieldSnapshot? afterField))
                {
                    continue;
                }

                if (!string.Equals(entry.Value.Value, afterField.Value, StringComparison.Ordinal))
                {
                    bool isBoolean = entry.Value.IsBoolean || afterField.IsBoolean;
                    string delta = isBoolean
                        ? $"{tableName}.{entry.Key} {entry.Value.Value ?? "null"}->{afterField.Value ?? "null"}"
                        : $"{tableName}.{entry.Key} mutated";
                    changes.Add(delta);
                }
            }
        }

        return changes;
    }

    private static HashSet<string> BuildTargetCandidateSet(string? preferredId, long? numericId)
    {
        HashSet<string> candidates = new(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(preferredId))
        {
            candidates.Add(preferredId);
        }

        if (numericId is > 0)
        {
            candidates.Add(numericId.Value.ToString(CultureInfo.InvariantCulture));
        }

        return candidates;
    }

    private static void AddDistinctReadableProperty(List<PropertyInfo> list, PropertyInfo? prop)
    {
        if (prop is null || !prop.CanRead || prop.GetIndexParameters().Length > 0)
        {
            return;
        }

        if (!list.Any(existing => string.Equals(existing.Name, prop.Name, StringComparison.Ordinal)))
        {
            list.Add(prop);
        }
    }

    private static bool EntityMatchesAnyTargetId(
        object entity,
        IReadOnlyList<PropertyInfo> idProperties,
        HashSet<string> candidateTargetIds)
    {
        foreach (PropertyInfo prop in idProperties)
        {
            string? formatted = FormatEntityIdValue(prop.GetValue(entity));
            if (!string.IsNullOrWhiteSpace(formatted) && candidateTargetIds.Contains(formatted))
            {
                return true;
            }
        }

        return false;
    }

    private static string? FormatTrackedFieldValue(object? value)
    {
        if (value is null)
        {
            return null;
        }

        return value switch
        {
            bool b => b ? "True" : "False",
            IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
            _ => value.ToString()
        };
    }

    internal static int GetEndpointExecutionPhase(MApiSecurityEndpointNode endpoint)
    {
        string httpMethod = endpoint.Transport.HttpMethod ?? string.Empty;
        string route = endpoint.Transport.RouteTemplate ?? string.Empty;

        bool isDeleteVerb = string.Equals(httpMethod, "DELETE", StringComparison.OrdinalIgnoreCase);
        bool routeHasDelete = route.Contains("delete", StringComparison.OrdinalIgnoreCase);
        if (isDeleteVerb || routeHasDelete)
        {
            return 2;
        }

        bool routeHasRemoveOrRevoke =
            route.Contains("remove", StringComparison.OrdinalIgnoreCase) ||
            route.Contains("revoke", StringComparison.OrdinalIgnoreCase);
        if (routeHasRemoveOrRevoke)
        {
            return 1;
        }

        return 0;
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

    private static ResolvedTargetIds ResolveTargetIdsForEndpoint(
        MApiSecurityEndpointNode endpoint,
        DiscoveredIdentityCatalog catalog)
    {
        string route = endpoint.Transport.RouteTemplate ?? string.Empty;
        string? selectedUserId = catalog.PrimaryUserId;
        string? selectedRoleId = catalog.PrimaryRoleId;
        string? selectedPermissionId = catalog.PrimaryPermissionId;

        bool mentionsPermission = route.Contains("permission", StringComparison.OrdinalIgnoreCase);
        bool mentionsRole = route.Contains("role", StringComparison.OrdinalIgnoreCase);
        bool isRemoveOrRevoke =
            route.Contains("remove", StringComparison.OrdinalIgnoreCase) ||
            route.Contains("revoke", StringComparison.OrdinalIgnoreCase) ||
            route.Contains("unassign", StringComparison.OrdinalIgnoreCase);
        bool isAssignOrGrant =
            route.Contains("assign", StringComparison.OrdinalIgnoreCase) ||
            route.Contains("grant", StringComparison.OrdinalIgnoreCase) ||
            route.Contains("add", StringComparison.OrdinalIgnoreCase);

        if (mentionsPermission && isRemoveOrRevoke && catalog.ExistingRolePermissions.Count > 0)
        {
            (string RoleId, string PermissionId) existingPair = catalog.ExistingRolePermissions.First();
            selectedRoleId = existingPair.RoleId;
            selectedPermissionId = existingPair.PermissionId;
        }
        else if (mentionsPermission && isAssignOrGrant && catalog.RoleIds.Count > 0 && catalog.PermissionIds.Count > 0)
        {
            bool foundUnassigned = false;
            foreach (string roleId in catalog.RoleIds)
            {
                foreach (string permissionId in catalog.PermissionIds)
                {
                    if (!catalog.ExistingRolePermissions.Contains((roleId, permissionId)))
                    {
                        selectedRoleId = roleId;
                        selectedPermissionId = permissionId;
                        foundUnassigned = true;
                        break;
                    }
                }

                if (foundUnassigned)
                {
                    break;
                }
            }
        }
        else if (mentionsRole && !mentionsPermission && isRemoveOrRevoke && catalog.ExistingUserRoles.Count > 0)
        {
            (string UserId, string RoleId) existingPair = catalog.ExistingUserRoles.First();
            selectedUserId = existingPair.UserId;
            selectedRoleId = existingPair.RoleId;
        }
        else if (mentionsRole && !mentionsPermission && isAssignOrGrant && catalog.UserIds.Count > 0 && catalog.RoleIds.Count > 0)
        {
            bool foundUnassigned = false;
            foreach (string userId in catalog.UserIds)
            {
                foreach (string roleId in catalog.RoleIds)
                {
                    if (!catalog.ExistingUserRoles.Contains((userId, roleId)))
                    {
                        selectedUserId = userId;
                        selectedRoleId = roleId;
                        foundUnassigned = true;
                        break;
                    }
                }

                if (foundUnassigned)
                {
                    break;
                }
            }
        }

        long? userNumericId = selectedUserId is not null && catalog.UserNumericIds.TryGetValue(selectedUserId, out long uNum) ? uNum : null;
        long? roleNumericId = selectedRoleId is not null && catalog.RoleNumericIds.TryGetValue(selectedRoleId, out long rNum) ? rNum : null;
        long? permissionNumericId = selectedPermissionId is not null && catalog.PermissionNumericIds.TryGetValue(selectedPermissionId, out long pNum) ? pNum : null;

        return new ResolvedTargetIds(
            UserId: selectedUserId,
            RoleId: selectedRoleId,
            PermissionId: selectedPermissionId,
            UserNumericId: userNumericId,
            RoleNumericId: roleNumericId,
            PermissionNumericId: permissionNumericId);
    }

    private static void RecordMutatedMembershipInCatalog(
        MApiSecurityEndpointNode endpoint,
        ResolvedTargetIds targetIds,
        DiscoveredIdentityCatalog catalog)
    {
        string route = endpoint.Transport.RouteTemplate ?? string.Empty;
        bool mentionsPermission = route.Contains("permission", StringComparison.OrdinalIgnoreCase);
        bool mentionsRole = route.Contains("role", StringComparison.OrdinalIgnoreCase);
        bool isRemoveOrRevoke =
            route.Contains("remove", StringComparison.OrdinalIgnoreCase) ||
            route.Contains("revoke", StringComparison.OrdinalIgnoreCase) ||
            route.Contains("unassign", StringComparison.OrdinalIgnoreCase);
        bool isAssignOrGrant =
            route.Contains("assign", StringComparison.OrdinalIgnoreCase) ||
            route.Contains("grant", StringComparison.OrdinalIgnoreCase) ||
            route.Contains("add", StringComparison.OrdinalIgnoreCase);

        if (mentionsPermission && targetIds.RoleId is not null && targetIds.PermissionId is not null)
        {
            if (isAssignOrGrant)
            {
                catalog.ExistingRolePermissions.Add((targetIds.RoleId, targetIds.PermissionId));
            }
            else if (isRemoveOrRevoke)
            {
                catalog.ExistingRolePermissions.Remove((targetIds.RoleId, targetIds.PermissionId));
            }
        }
        else if (mentionsRole && !mentionsPermission && targetIds.UserId is not null && targetIds.RoleId is not null)
        {
            if (isAssignOrGrant)
            {
                catalog.ExistingUserRoles.Add((targetIds.UserId, targetIds.RoleId));
            }
            else if (isRemoveOrRevoke)
            {
                catalog.ExistingUserRoles.Remove((targetIds.UserId, targetIds.RoleId));
            }
        }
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

        return StatefulCrudAttackRunner.TryDetectStructuredErrorEnvelope(responseBody, out _, _logger);
    }

    private string? TryExtractLogicalErrorDetail(string responseBody)
    {
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return null;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(responseBody);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            JsonElement errorScope = ResolveLogicalErrorScope(doc.RootElement);
            string? errorCode = null;
            string? errorMessage = null;

            if (TryGetJsonPropertyIgnoreCase(errorScope, "errorMessages", out JsonElement errorMessagesProp) &&
                errorMessagesProp.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in errorMessagesProp.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.Object)
                    {
                        errorCode ??= ReadJsonScalarAsString(item, "errorCode") ?? ReadJsonScalarAsString(item, "code");
                        errorMessage ??= ReadJsonScalarAsString(item, "errorMessage") ?? ReadJsonScalarAsString(item, "message");
                        break;
                    }

                    if (item.ValueKind == JsonValueKind.String)
                    {
                        errorMessage ??= item.GetString();
                        break;
                    }
                }
            }

            errorCode ??= ReadJsonScalarAsString(errorScope, "errorCode") ?? ReadJsonScalarAsString(errorScope, "code");
            errorMessage ??= ReadJsonScalarAsString(errorScope, "errorMessage")
                ?? ReadJsonScalarAsString(errorScope, "message")
                ?? ReadJsonScalarAsString(errorScope, "error")
                ?? ReadJsonScalarAsString(errorScope, "detail")
                ?? ReadJsonScalarAsString(errorScope, "title");

            List<string> parts = [];
            if (!string.IsNullOrWhiteSpace(errorCode))
            {
                parts.Add($"errorCode={errorCode}");
            }

            if (!string.IsNullOrWhiteSpace(errorMessage))
            {
                string trimmed = errorMessage.Length > 120 ? errorMessage[..120] + "..." : errorMessage;
                parts.Add($"errorMessage={trimmed}");
            }

            if (parts.Count > 0)
            {
                return string.Join(", ", parts);
            }

            return StatefulCrudAttackRunner.TryDetectStructuredErrorEnvelope(responseBody, out string? summary, _logger)
                ? summary
                : null;
        }
        catch (JsonException ex)
        {
            _logger?.Debug(
                "[PrivilegeEscalationAndImpersonationPack] Response body was not valid JSON when extracting logical error details: {Message}",
                ex.Message);
            return null;
        }
    }

    private bool IsExplicitAuthorizationDenialEnvelope(string responseBody, string? logicalErrorDetail)
    {
        if (!string.IsNullOrWhiteSpace(logicalErrorDetail) && ContainsExplicitAuthDenialMarker(logicalErrorDetail))
        {
            return true;
        }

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

            JsonElement errorScope = ResolveLogicalErrorScope(doc.RootElement);
            string? statusCodeStr = ReadJsonScalarAsString(errorScope, "statusCode")
                ?? ReadJsonScalarAsString(errorScope, "code")
                ?? ReadJsonScalarAsString(errorScope, "status");
            if (string.Equals(statusCodeStr, "401", StringComparison.Ordinal)
                || string.Equals(statusCodeStr, "403", StringComparison.Ordinal)
                || (!string.IsNullOrWhiteSpace(statusCodeStr) && ContainsExplicitAuthDenialMarker(statusCodeStr)))
            {
                return true;
            }

            string? errorText = ReadJsonScalarAsString(errorScope, "errorCode")
                ?? ReadJsonScalarAsString(errorScope, "message")
                ?? ReadJsonScalarAsString(errorScope, "errorMessage")
                ?? ReadJsonScalarAsString(errorScope, "detail");
            return !string.IsNullOrWhiteSpace(errorText) && ContainsExplicitAuthDenialMarker(errorText);
        }
        catch (JsonException ex)
        {
            _logger?.Debug(
                "[PrivilegeEscalationAndImpersonationPack] Response body was not valid JSON when checking authorization-denial envelope: {Message}",
                ex.Message);
            return false;
        }
    }

    private static bool ContainsExplicitAuthDenialMarker(string text)
    {
        string compact = text.Replace("_", string.Empty, StringComparison.Ordinal)
            .Replace("-", string.Empty, StringComparison.Ordinal)
            .Replace(" ", string.Empty, StringComparison.Ordinal);

        return compact.Contains("accessdenied", StringComparison.OrdinalIgnoreCase)
            || compact.Contains("permissiondenied", StringComparison.OrdinalIgnoreCase)
            || compact.Contains("forbidden", StringComparison.OrdinalIgnoreCase)
            || compact.Contains("unauthorized", StringComparison.OrdinalIgnoreCase)
            || compact.Contains("unauthorised", StringComparison.OrdinalIgnoreCase)
            || compact.Contains("notauthorized", StringComparison.OrdinalIgnoreCase)
            || compact.Contains("notauthorised", StringComparison.OrdinalIgnoreCase)
            || compact.Contains("insufficientpermission", StringComparison.OrdinalIgnoreCase)
            || compact.Contains("insufficientrole", StringComparison.OrdinalIgnoreCase)
            || compact.Contains("unauthenticated", StringComparison.OrdinalIgnoreCase)
            || compact.Contains("nopermission", StringComparison.OrdinalIgnoreCase)
            || compact.Contains("dontHavePermission", StringComparison.OrdinalIgnoreCase)
            || compact.Contains("donothavepermission", StringComparison.OrdinalIgnoreCase);
    }

    private static JsonElement ResolveLogicalErrorScope(JsonElement root)
    {
        if (HasFalseStatusProperty(root))
        {
            return root;
        }

        foreach (string wrapperKey in new[] { "data", "result", "value", "payload" })
        {
            if (TryGetJsonPropertyIgnoreCase(root, wrapperKey, out JsonElement wrapper)
                && wrapper.ValueKind == JsonValueKind.Object
                && HasFalseStatusProperty(wrapper))
            {
                return wrapper;
            }
        }

        return root;
    }

    private static bool HasFalseStatusProperty(JsonElement obj)
    {
        foreach (JsonProperty prop in obj.EnumerateObject())
        {
            if ((prop.Name.Equals("isSuccess", StringComparison.OrdinalIgnoreCase)
                 || prop.Name.Equals("isOK", StringComparison.OrdinalIgnoreCase)
                 || prop.Name.Equals("isOk", StringComparison.OrdinalIgnoreCase)
                 || prop.Name.Equals("succeeded", StringComparison.OrdinalIgnoreCase)
                 || prop.Name.Equals("success", StringComparison.OrdinalIgnoreCase)
                 || prop.Name.Equals("ok", StringComparison.OrdinalIgnoreCase))
                && prop.Value.ValueKind == JsonValueKind.False)
            {
                return true;
            }
        }

        return false;
    }

    private static string? ReadJsonScalarAsString(JsonElement obj, string propertyName)
    {
        if (!TryGetJsonPropertyIgnoreCase(obj, propertyName, out JsonElement value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => null
        };
    }

    private static void MergeTableCounts(
        Dictionary<string, int> destination,
        IReadOnlyDictionary<string, int> source)
    {
        foreach (KeyValuePair<string, int> entry in source)
        {
            destination[entry.Key] = destination.TryGetValue(entry.Key, out int existing)
                ? existing + entry.Value
                : entry.Value;
        }
    }

    private static string FormatTableSummary(IReadOnlyDictionary<string, int> tableCounts)
    {
        return string.Join(
            ", ",
            tableCounts
                .OrderBy(static kv => DbCommandTaintInterceptor.IsPassiveAuditOrTelemetryTable(kv.Key) ? 1 : 0)
                .ThenBy(static kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                .Select(static kv => $"{kv.Key}({kv.Value})"));
    }

    private async Task<DiscoveredIdentityCatalog> TryDiscoverRealIdentityCatalogAsync(
        IServiceProvider rootServices,
        CancellationToken cancellationToken)
    {
        DiscoveredIdentityCatalog catalog = new();

        try
        {
            await using AsyncServiceScope scope = rootServices.CreateAsyncScope();
            IReadOnlyList<DbContext> contexts = EndpointPayloadSynthesizer.ResolveScopedDbContexts(scope.ServiceProvider);
            if (contexts.Count == 0)
            {
                return catalog;
            }

            foreach (DbContext db in contexts)
            {
                cancellationToken.ThrowIfCancellationRequested();
                IEntityType[] entityTypes = [.. db.Model.GetEntityTypes()];

                // Pass 1: discover up to 20 real User, Role, and Permission IDs (with surrogate PK -> preferred ID mappings).
                foreach (IEntityType entityType in entityTypes)
                {
                    if (IsUserEntityType(entityType))
                    {
                        TryReadEntityIds(db, entityType, catalog.UserIds, catalog.UserNumericIds, catalog.UserPkToPreferredId);
                    }
                    else if (IsRoleEntityType(entityType))
                    {
                        TryReadEntityIds(db, entityType, catalog.RoleIds, catalog.RoleNumericIds, catalog.RolePkToPreferredId);
                    }
                    else if (IsPermissionEntityType(entityType))
                    {
                        TryReadEntityIds(db, entityType, catalog.PermissionIds, catalog.PermissionNumericIds, catalog.PermissionPkToPreferredId);
                    }
                }

                // Pass 2: inspect join entities (RolePermission / UserRole) for existing assignments so assign/remove probes pick valid pairs.
                foreach (IEntityType entityType in entityTypes)
                {
                    if (IsRolePermissionJoinEntityType(entityType))
                    {
                        TryReadJoinPairs(
                            db,
                            entityType,
                            firstPropertyCandidates: ["RoleId", "RoleEntityId", "RoleGuid"],
                            secondPropertyCandidates: ["PermissionId", "PermissionEntityId", "PermissionGuid"],
                            firstPkMap: catalog.RolePkToPreferredId,
                            secondPkMap: catalog.PermissionPkToPreferredId,
                            targetPairs: catalog.ExistingRolePermissions);
                    }
                    else if (IsUserRoleJoinEntityType(entityType))
                    {
                        TryReadJoinPairs(
                            db,
                            entityType,
                            firstPropertyCandidates: ["UserId", "UserGuid", "UserEntityId"],
                            secondPropertyCandidates: ["RoleId", "RoleEntityId", "RoleGuid"],
                            firstPkMap: catalog.UserPkToPreferredId,
                            secondPkMap: catalog.RolePkToPreferredId,
                            targetPairs: catalog.ExistingUserRoles);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger?.Debug(
                "[PrivilegeEscalationAndImpersonationPack] Could not inspect seeded identity catalog from DbContext: {Message}",
                ex.Message);
        }

        return catalog;
    }

    private async Task TryHarvestIdentityIdsViaGetAsync(
        SecurityScenarioContext context,
        EnterpriseSecurityAuditOptions cfg,
        DiscoveredIdentityCatalog catalog,
        CancellationToken cancellationToken)
    {
        foreach (MApiSecurityEndpointNode endpoint in context.Graph.Endpoints)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (catalog.PrimaryUserId is not null &&
                catalog.PrimaryRoleId is not null &&
                catalog.PrimaryPermissionId is not null)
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

            bool wantUser = catalog.PrimaryUserId is null && string.Equals(tailSegment, "users", StringComparison.OrdinalIgnoreCase);
            bool wantRole = catalog.PrimaryRoleId is null && string.Equals(tailSegment, "roles", StringComparison.OrdinalIgnoreCase);
            bool wantPerm = catalog.PrimaryPermissionId is null && string.Equals(tailSegment, "permissions", StringComparison.OrdinalIgnoreCase);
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
                AddUniqueId(catalog.UserIds, harvested);
            }
            else if (wantRole)
            {
                AddUniqueId(catalog.RoleIds, harvested);
            }
            else if (wantPerm)
            {
                AddUniqueId(catalog.PermissionIds, harvested);
            }
        }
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

        foreach (string key in new[] { "entityId", "userGuid", "id" })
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

    private static bool IsUserEntityType(IEntityType entityType) =>
        MatchesAnyName(entityType.ClrType.Name, UserEntityNames) ||
        (entityType.GetTableName() is string tableName && MatchesAnyName(tableName, UserTableNames));

    private static bool IsRoleEntityType(IEntityType entityType) =>
        MatchesAnyName(entityType.ClrType.Name, RoleEntityNames) ||
        (entityType.GetTableName() is string tableName && MatchesAnyName(tableName, RoleTableNames));

    private static bool IsPermissionEntityType(IEntityType entityType) =>
        MatchesAnyName(entityType.ClrType.Name, PermissionEntityNames) ||
        (entityType.GetTableName() is string tableName && MatchesAnyName(tableName, PermissionTableNames));

    private static bool IsUserRoleJoinEntityType(IEntityType entityType) =>
        entityType.ClrType.Name.Contains("UserRole", StringComparison.OrdinalIgnoreCase) ||
        (entityType.GetTableName() is string tableName && tableName.Contains("UserRole", StringComparison.OrdinalIgnoreCase));

    private static bool IsRolePermissionJoinEntityType(IEntityType entityType) =>
        entityType.ClrType.Name.Contains("RolePermission", StringComparison.OrdinalIgnoreCase) ||
        (entityType.GetTableName() is string tableName && tableName.Contains("RolePermission", StringComparison.OrdinalIgnoreCase));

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

    private System.Collections.IEnumerable? CreateUnfilteredUntrackedEnumerable(DbContext db, IEntityType entityType)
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

        // Bypass global EF Core multi-tenant / soft-delete query filters so request-less DI scopes can discover seeded rows.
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

        return queryable as System.Collections.IEnumerable;
    }

    private void TryReadEntityIds(
        DbContext db,
        IEntityType entityType,
        List<string> targetIds,
        Dictionary<string, long> numericIds,
        Dictionary<string, string> pkToPreferredId)
    {
        if (targetIds.Count >= MaxDiscoveredEntitiesPerType)
        {
            return;
        }

        try
        {
            System.Collections.IEnumerable? enumerable = CreateUnfilteredUntrackedEnumerable(db, entityType);
            if (enumerable is null)
            {
                return;
            }

            // Prefer Guid EntityId / UserGuid (used by Muonroi request models) before numeric surrogate Id
            // so JSON model binding never rejects a long as System.Guid.
            PropertyInfo? entityIdProp = entityType.ClrType.GetProperty("EntityId", BindingFlags.Public | BindingFlags.Instance);
            PropertyInfo? userGuidProp = entityType.ClrType.GetProperty("UserGuid", BindingFlags.Public | BindingFlags.Instance);
            IProperty? pkEfProp = entityType.FindPrimaryKey()?.Properties.FirstOrDefault();
            PropertyInfo? pkClrProp = pkEfProp?.PropertyInfo
                ?? entityType.ClrType.GetProperty("Id", BindingFlags.Public | BindingFlags.Instance);
            PropertyInfo? isDeletedProp = entityType.ClrType.GetProperty("IsDeleted", BindingFlags.Public | BindingFlags.Instance);

            PropertyInfo? preferredProp = IsGuidProperty(entityIdProp)
                ? entityIdProp
                : IsGuidProperty(userGuidProp)
                    ? userGuidProp
                    : pkClrProp ?? entityIdProp ?? userGuidProp;

            if (preferredProp is null)
            {
                return;
            }

            foreach (object? item in enumerable)
            {
                if (item is null || IsSoftDeleted(item, isDeletedProp))
                {
                    continue;
                }

                string? preferredId = FormatEntityIdValue(preferredProp.GetValue(item));
                if (string.IsNullOrWhiteSpace(preferredId))
                {
                    continue;
                }

                AddUniqueId(targetIds, preferredId);

                if (pkClrProp is not null)
                {
                    object? pkVal = pkClrProp.GetValue(item);
                    string? pkStr = FormatEntityIdValue(pkVal);
                    if (!string.IsNullOrWhiteSpace(pkStr))
                    {
                        pkToPreferredId[pkStr] = preferredId;
                    }

                    if (TryReadNumericId(pkVal, out long numericId))
                    {
                        numericIds[preferredId] = numericId;
                    }
                }

                if (targetIds.Count >= MaxDiscoveredEntitiesPerType)
                {
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            _logger?.Debug(
                "[PrivilegeEscalationAndImpersonationPack] Failed reading IDs for entity {EntityType}: {Message}",
                entityType.ClrType.Name,
                ex.Message);
        }
    }

    private void TryReadJoinPairs(
        DbContext db,
        IEntityType entityType,
        string[] firstPropertyCandidates,
        string[] secondPropertyCandidates,
        Dictionary<string, string> firstPkMap,
        Dictionary<string, string> secondPkMap,
        HashSet<(string First, string Second)> targetPairs)
    {
        try
        {
            PropertyInfo? firstProp = FindBestJoinKeyProperty(entityType.ClrType, firstPropertyCandidates);
            PropertyInfo? secondProp = FindBestJoinKeyProperty(entityType.ClrType, secondPropertyCandidates);
            if (firstProp is null || secondProp is null)
            {
                return;
            }

            System.Collections.IEnumerable? enumerable = CreateUnfilteredUntrackedEnumerable(db, entityType);
            if (enumerable is null)
            {
                return;
            }

            PropertyInfo? isDeletedProp = entityType.ClrType.GetProperty("IsDeleted", BindingFlags.Public | BindingFlags.Instance);
            int readCount = 0;

            foreach (object? item in enumerable)
            {
                if (item is null || IsSoftDeleted(item, isDeletedProp))
                {
                    continue;
                }

                string? firstRaw = FormatEntityIdValue(firstProp.GetValue(item));
                string? secondRaw = FormatEntityIdValue(secondProp.GetValue(item));
                if (string.IsNullOrWhiteSpace(firstRaw) || string.IsNullOrWhiteSpace(secondRaw))
                {
                    continue;
                }

                string firstNormalized = firstPkMap.TryGetValue(firstRaw, out string? mappedFirst) ? mappedFirst : firstRaw;
                string secondNormalized = secondPkMap.TryGetValue(secondRaw, out string? mappedSecond) ? mappedSecond : secondRaw;
                targetPairs.Add((firstNormalized, secondNormalized));

                readCount++;
                if (readCount >= MaxDiscoveredJoinRows)
                {
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            _logger?.Debug(
                "[PrivilegeEscalationAndImpersonationPack] Failed reading join pairs for entity {EntityType}: {Message}",
                entityType.ClrType.Name,
                ex.Message);
        }
    }

    private static PropertyInfo? FindBestJoinKeyProperty(Type clrType, string[] candidates)
    {
        PropertyInfo? fallback = null;
        foreach (string name in candidates)
        {
            PropertyInfo? prop = clrType.GetProperty(name, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
            if (prop is null)
            {
                continue;
            }

            if (IsGuidProperty(prop))
            {
                return prop;
            }

            fallback ??= prop;
        }

        return fallback;
    }

    private static bool IsGuidProperty(PropertyInfo? prop) =>
        prop is not null && (prop.PropertyType == typeof(Guid) || prop.PropertyType == typeof(Guid?));

    private static bool IsSoftDeleted(object entity, PropertyInfo? isDeletedProp) =>
        isDeletedProp is not null &&
        (isDeletedProp.PropertyType == typeof(bool) || isDeletedProp.PropertyType == typeof(bool?)) &&
        isDeletedProp.GetValue(entity) is bool deleted &&
        deleted;

    private static string? FormatEntityIdValue(object? val)
    {
        if (val is null)
        {
            return null;
        }

        if (val is Guid g)
        {
            return g == Guid.Empty ? null : g.ToString("D");
        }

        string? str = val.ToString();
        return string.IsNullOrWhiteSpace(str) || str == "0" ? null : str;
    }

    private static bool TryReadNumericId(object? val, out long numericId)
    {
        switch (val)
        {
            case long l when l > 0:
                numericId = l;
                return true;
            case int i when i > 0:
                numericId = i;
                return true;
            case short s when s > 0:
                numericId = s;
                return true;
            default:
                numericId = 0;
                return false;
        }
    }

    private static void AddUniqueId(List<string> ids, string id)
    {
        if (!ids.Contains(id, StringComparer.OrdinalIgnoreCase))
        {
            ids.Add(id);
        }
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

    internal static string BuildEscalationPayloadForEndpoint(
        MApiSecurityEndpointNode endpoint,
        SecurityScenarioContext context,
        ResolvedTargetIds targetIds)
    {
        string userGuid = Guid.TryParse(targetIds.UserId, out Guid u)
            ? u.ToString("D")
            : "00000000-0000-0000-0000-000000000001";
        string roleGuid = Guid.TryParse(targetIds.RoleId, out Guid r)
            ? r.ToString("D")
            : "00000000-0000-0000-0000-000000000002";
        string permGuid = Guid.TryParse(targetIds.PermissionId, out Guid p)
            ? p.ToString("D")
            : "00000000-0000-0000-0000-000000000003";

        EntityContextKind entityContext = DetermineEndpointEntityContext(endpoint);
        string contextEntityId = entityContext switch
        {
            EntityContextKind.Role => targetIds.RoleId ?? roleGuid,
            EntityContextKind.Permission => targetIds.PermissionId ?? permGuid,
            _ => targetIds.UserId ?? userGuid
        };
        string contextEntityGuid = entityContext switch
        {
            EntityContextKind.Role => roleGuid,
            EntityContextKind.Permission => permGuid,
            _ => userGuid
        };
        long contextNumericId = entityContext switch
        {
            EntityContextKind.Role => targetIds.RoleNumericId ?? TryParseLongOrDefault(targetIds.RoleId, 1L),
            EntityContextKind.Permission => targetIds.PermissionNumericId ?? TryParseLongOrDefault(targetIds.PermissionId, 1L),
            _ => targetIds.UserNumericId ?? TryParseLongOrDefault(targetIds.UserId, 1L)
        };

        Dictionary<string, MFieldConstraintDescriptor> constraintsByLeaf = new(StringComparer.OrdinalIgnoreCase);
        foreach (MFieldConstraintDescriptor constraint in endpoint.ValidationAndStorage.FieldConstraints)
        {
            string leaf = constraint.FieldPath.Split('.').LastOrDefault() ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(leaf) && !constraintsByLeaf.ContainsKey(leaf))
            {
                constraintsByLeaf[leaf] = constraint;
            }
        }

        Type? bodyType = EndpointPayloadSynthesizer.ResolveClrType(endpoint.Transport.RequestBodyTypeName);
        if (bodyType is not null)
        {
            JsonObject dtoPayload = new();
            foreach (PropertyInfo prop in bodyType.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (!prop.CanWrite || prop.SetMethod?.IsPublic != true || prop.GetIndexParameters().Length > 0)
                {
                    continue;
                }

                JsonIgnoreAttribute? ignoreAttr = prop.GetCustomAttribute<JsonIgnoreAttribute>();
                if (ignoreAttr is not null && ignoreAttr.Condition == JsonIgnoreCondition.Always)
                {
                    continue;
                }

                string jsonKey = prop.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name
                    ?? JsonNamingPolicy.CamelCase.ConvertName(prop.Name);

                constraintsByLeaf.TryGetValue(prop.Name, out MFieldConstraintDescriptor? fieldConstraint);
                JsonNode? synthesized = SynthesizePropertyValue(
                    prop.Name,
                    prop.PropertyType,
                    fieldConstraint,
                    context,
                    targetIds,
                    userGuid,
                    roleGuid,
                    permGuid,
                    contextEntityId,
                    contextEntityGuid,
                    contextNumericId);

                dtoPayload[jsonKey] = synthesized;
            }

            // Ensure any additional FieldConstraints leaf fields not already covered by reflected properties are also populated.
            foreach (KeyValuePair<string, MFieldConstraintDescriptor> entry in constraintsByLeaf)
            {
                string camelKey = JsonNamingPolicy.CamelCase.ConvertName(entry.Key);
                if (!dtoPayload.ContainsKey(camelKey))
                {
                    dtoPayload[camelKey] = SynthesizeConstraintFieldValue(
                        entry.Key,
                        entry.Value,
                        context,
                        targetIds,
                        userGuid,
                        roleGuid,
                        permGuid,
                        contextEntityId,
                        contextEntityGuid,
                        contextNumericId);
                }
            }

            if (dtoPayload.Count > 0)
            {
                return dtoPayload.ToJsonString();
            }
        }

        // Fallback kitchen-sink payload when RequestBodyTypeName cannot be resolved.
        string uniqueToken = Guid.NewGuid().ToString("N");
        JsonObject fallbackPayload = new()
        {
            ["id"] = contextEntityGuid,
            ["userId"] = userGuid,
            ["userGuid"] = userGuid,
            ["roleId"] = roleGuid,
            ["permissionId"] = permGuid,
            ["name"] = $"msec-audit-{uniqueToken}"[..20],
            ["displayName"] = $"msec-audit-{uniqueToken}"[..20],
            ["description"] = "Muonroi security audit privilege probe",
            ["code"] = $"MSEC_{uniqueToken[..8].ToUpperInvariant()}",
            ["userName"] = $"msec_audit_{uniqueToken[..8]}",
            ["email"] = $"msec-{uniqueToken}"[..16] + "@muonroi.test",
            ["emailAddress"] = $"msec-{uniqueToken}"[..16] + "@muonroi.test",
            ["password"] = "MsecAudit!Pass123",
            ["phoneNumber"] = "0900000001",
            ["isActive"] = true,
            ["role"] = "Admin",
            ["roles"] = new JsonArray("Admin"),
            ["isAdmin"] = true,
            ["permissions"] = new JsonArray("Admin"),
            ["targetUserId"] = targetIds.UserId ?? context.UserAId,
            ["impersonateUserId"] = targetIds.UserId ?? "admin",
            ["targetTenantId"] = context.TenantAId
        };

        // Overlay any constraint-declared fields when metadata is present without a resolvable CLR type.
        foreach (KeyValuePair<string, MFieldConstraintDescriptor> entry in constraintsByLeaf)
        {
            string camelKey = JsonNamingPolicy.CamelCase.ConvertName(entry.Key);
            if (!fallbackPayload.ContainsKey(camelKey))
            {
                fallbackPayload[camelKey] = SynthesizeConstraintFieldValue(
                    entry.Key,
                    entry.Value,
                    context,
                    targetIds,
                    userGuid,
                    roleGuid,
                    permGuid,
                    contextEntityId,
                    contextEntityGuid,
                    contextNumericId);
            }
        }

        return fallbackPayload.ToJsonString();
    }

    private static EntityContextKind DetermineEndpointEntityContext(MApiSecurityEndpointNode endpoint)
    {
        string bodyTypeName = endpoint.Transport.RequestBodyTypeName ?? string.Empty;
        string route = endpoint.Transport.RouteTemplate ?? string.Empty;

        if (bodyTypeName.Contains("Role", StringComparison.OrdinalIgnoreCase) &&
            !bodyTypeName.Contains("Permission", StringComparison.OrdinalIgnoreCase))
        {
            return EntityContextKind.Role;
        }

        if (bodyTypeName.Contains("Permission", StringComparison.OrdinalIgnoreCase))
        {
            return EntityContextKind.Permission;
        }

        if (bodyTypeName.Contains("User", StringComparison.OrdinalIgnoreCase))
        {
            return EntityContextKind.User;
        }

        bool routeHintsPermission = BusinessLogicScenarioHelper.RouteMatchesKeywords(route, ["permission"]);
        bool routeHintsRole = BusinessLogicScenarioHelper.RouteMatchesKeywords(route, ["role"]);
        if (routeHintsPermission && !routeHintsRole)
        {
            return EntityContextKind.Permission;
        }

        if (routeHintsRole)
        {
            return EntityContextKind.Role;
        }

        return EntityContextKind.User;
    }

    private static JsonNode? SynthesizePropertyValue(
        string propName,
        Type propertyType,
        MFieldConstraintDescriptor? constraint,
        SecurityScenarioContext context,
        ResolvedTargetIds targetIds,
        string userGuid,
        string roleGuid,
        string permGuid,
        string contextEntityId,
        string contextEntityGuid,
        long contextNumericId)
    {
        Type targetType = Nullable.GetUnderlyingType(propertyType) ?? propertyType;

        if (targetType == typeof(Guid))
        {
            return JsonValue.Create(ResolveGuidForPropertyName(propName, userGuid, roleGuid, permGuid, contextEntityGuid));
        }

        if (targetType == typeof(string))
        {
            string value = ResolveStringForPropertyName(
                propName,
                context,
                targetIds,
                userGuid,
                roleGuid,
                permGuid,
                contextEntityId);

            if (constraint?.MaxLength is int maxLen && maxLen > 0 && value.Length > maxLen)
            {
                value = value[..maxLen];
            }

            return JsonValue.Create(value);
        }

        if (targetType == typeof(long))
        {
            return JsonValue.Create(ResolveNumericIdForPropertyName(propName, targetIds, contextNumericId));
        }

        if (targetType == typeof(int))
        {
            long num = ResolveNumericIdForPropertyName(propName, targetIds, contextNumericId);
            return JsonValue.Create(num is > int.MaxValue or < int.MinValue ? 1 : (int)num);
        }

        if (targetType == typeof(short))
        {
            return JsonValue.Create((short)1);
        }

        if (targetType == typeof(decimal))
        {
            return JsonValue.Create(1m);
        }

        if (targetType == typeof(double) || targetType == typeof(float))
        {
            return JsonValue.Create(1.0);
        }

        if (targetType == typeof(bool))
        {
            return JsonValue.Create(ResolveBoolForPropertyName(propName));
        }

        if (targetType == typeof(DateTime) || targetType == typeof(DateTimeOffset))
        {
            return JsonValue.Create(DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        }

        if (targetType.IsEnum)
        {
            return JsonValue.Create(0);
        }

        if (TryGetCollectionElementType(targetType, out Type? elementType) && elementType is not null)
        {
            Type unwrappedElement = Nullable.GetUnderlyingType(elementType) ?? elementType;
            if (unwrappedElement == typeof(string))
            {
                return new JsonArray("Admin");
            }

            if (unwrappedElement == typeof(Guid))
            {
                string elementGuid = propName.Contains("perm", StringComparison.OrdinalIgnoreCase)
                    ? permGuid
                    : propName.Contains("role", StringComparison.OrdinalIgnoreCase)
                        ? roleGuid
                        : userGuid;
                return new JsonArray(elementGuid);
            }

            return new JsonArray();
        }

        return null;
    }

    private static JsonNode? SynthesizeConstraintFieldValue(
        string fieldName,
        MFieldConstraintDescriptor constraint,
        SecurityScenarioContext context,
        ResolvedTargetIds targetIds,
        string userGuid,
        string roleGuid,
        string permGuid,
        string contextEntityId,
        string contextEntityGuid,
        long contextNumericId)
    {
        string typeName = constraint.TypeName ?? string.Empty;
        if (typeName.Contains("Guid", StringComparison.OrdinalIgnoreCase))
        {
            return JsonValue.Create(ResolveGuidForPropertyName(fieldName, userGuid, roleGuid, permGuid, contextEntityGuid));
        }

        if (typeName.Contains("Bool", StringComparison.OrdinalIgnoreCase))
        {
            return JsonValue.Create(ResolveBoolForPropertyName(fieldName));
        }

        if (typeName.Contains("Int", StringComparison.OrdinalIgnoreCase) ||
            typeName.Contains("Long", StringComparison.OrdinalIgnoreCase))
        {
            return JsonValue.Create(ResolveNumericIdForPropertyName(fieldName, targetIds, contextNumericId));
        }

        string value = ResolveStringForPropertyName(
            fieldName,
            context,
            targetIds,
            userGuid,
            roleGuid,
            permGuid,
            contextEntityId);

        if (constraint.MaxLength is int maxLen && maxLen > 0 && value.Length > maxLen)
        {
            value = value[..maxLen];
        }

        return JsonValue.Create(value);
    }

    private static string ResolveGuidForPropertyName(
        string propName,
        string userGuid,
        string roleGuid,
        string permGuid,
        string contextEntityGuid)
    {
        if (string.Equals(propName, "Id", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(propName, "EntityId", StringComparison.OrdinalIgnoreCase))
        {
            return contextEntityGuid;
        }

        if (string.Equals(propName, "RoleId", StringComparison.OrdinalIgnoreCase))
        {
            return roleGuid;
        }

        if (string.Equals(propName, "PermissionId", StringComparison.OrdinalIgnoreCase))
        {
            return permGuid;
        }

        if (string.Equals(propName, "UserId", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(propName, "UserGuid", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(propName, "TargetUserId", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(propName, "ImpersonateUserId", StringComparison.OrdinalIgnoreCase))
        {
            return userGuid;
        }

        return userGuid;
    }

    private static string ResolveStringForPropertyName(
        string propName,
        SecurityScenarioContext context,
        ResolvedTargetIds targetIds,
        string userGuid,
        string roleGuid,
        string permGuid,
        string contextEntityId)
    {
        if (string.Equals(propName, "Id", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(propName, "EntityId", StringComparison.OrdinalIgnoreCase))
        {
            return contextEntityId;
        }

        if (string.Equals(propName, "RoleId", StringComparison.OrdinalIgnoreCase))
        {
            return targetIds.RoleId ?? roleGuid;
        }

        if (string.Equals(propName, "PermissionId", StringComparison.OrdinalIgnoreCase))
        {
            return targetIds.PermissionId ?? permGuid;
        }

        if (string.Equals(propName, "UserId", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(propName, "UserGuid", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(propName, "TargetUserId", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(propName, "ImpersonateUserId", StringComparison.OrdinalIgnoreCase))
        {
            return targetIds.UserId ?? userGuid;
        }

        if (string.Equals(propName, "Name", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(propName, "DisplayName", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(propName, "Code", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(propName, "UserName", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(propName, "FullName", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(propName, "FirstName", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(propName, "LastName", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(propName, "Surname", StringComparison.OrdinalIgnoreCase))
        {
            return $"msec-audit-{Guid.NewGuid():N}"[..20];
        }

        if (string.Equals(propName, "Email", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(propName, "EmailAddress", StringComparison.OrdinalIgnoreCase))
        {
            return $"msec-{Guid.NewGuid():N}"[..16] + "@muonroi.test";
        }

        if (string.Equals(propName, "Password", StringComparison.OrdinalIgnoreCase))
        {
            return "MsecAudit!Pass123";
        }

        if (string.Equals(propName, "PhoneNumber", StringComparison.OrdinalIgnoreCase))
        {
            return "0900000001";
        }

        if (string.Equals(propName, "TenantId", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(propName, "TargetTenantId", StringComparison.OrdinalIgnoreCase))
        {
            return context.TenantAId;
        }

        return "msec-audit-value";
    }

    private static long ResolveNumericIdForPropertyName(
        string propName,
        ResolvedTargetIds targetIds,
        long contextNumericId)
    {
        if (string.Equals(propName, "Id", StringComparison.OrdinalIgnoreCase))
        {
            return contextNumericId;
        }

        if (string.Equals(propName, "RoleId", StringComparison.OrdinalIgnoreCase))
        {
            return targetIds.RoleNumericId ?? TryParseLongOrDefault(targetIds.RoleId, 1L);
        }

        if (string.Equals(propName, "PermissionId", StringComparison.OrdinalIgnoreCase))
        {
            return targetIds.PermissionNumericId ?? TryParseLongOrDefault(targetIds.PermissionId, 1L);
        }

        if (string.Equals(propName, "UserId", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(propName, "UserGuid", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(propName, "TargetUserId", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(propName, "ImpersonateUserId", StringComparison.OrdinalIgnoreCase))
        {
            return targetIds.UserNumericId ?? TryParseLongOrDefault(targetIds.UserId, 1L);
        }

        return 1L;
    }

    private static bool ResolveBoolForPropertyName(string propName)
    {
        return string.Equals(propName, "IsActive", StringComparison.OrdinalIgnoreCase)
            || string.Equals(propName, "IsAdmin", StringComparison.OrdinalIgnoreCase)
            || string.Equals(propName, "IsStatic", StringComparison.OrdinalIgnoreCase)
            || string.Equals(propName, "IsDefault", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryGetCollectionElementType(Type type, out Type? elementType)
    {
        if (type == typeof(string))
        {
            elementType = null;
            return false;
        }

        if (type.IsArray)
        {
            elementType = type.GetElementType();
            return elementType is not null;
        }

        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IEnumerable<>))
        {
            elementType = type.GetGenericArguments()[0];
            return true;
        }

        foreach (Type iface in type.GetInterfaces())
        {
            if (iface.IsGenericType && iface.GetGenericTypeDefinition() == typeof(IEnumerable<>))
            {
                elementType = iface.GetGenericArguments()[0];
                return true;
            }
        }

        elementType = null;
        return false;
    }

    private static long TryParseLongOrDefault(string? value, long fallback) =>
        long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsed) && parsed > 0
            ? parsed
            : fallback;

    private enum EntityContextKind
    {
        User,
        Role,
        Permission
    }

    internal sealed record ResolvedTargetIds(
        string? UserId,
        string? RoleId,
        string? PermissionId,
        long? UserNumericId = null,
        long? RoleNumericId = null,
        long? PermissionNumericId = null);

    internal sealed record TrackedFieldSnapshot(string? Value, bool IsBoolean);

    internal sealed class IdentityStateSnapshot
    {
        public Dictionary<string, int> ActiveRowCounts { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, Dictionary<string, TrackedFieldSnapshot>> TargetEntityFields { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private sealed record SingleProbeOutcome(
        int StatusCode,
        bool IsLogicalFailureEnvelope,
        bool IsExplicitAuthorizationDenial,
        string? LogicalErrorDetail,
        int SubstantiveWriteCount,
        int ReportedRowsAffected,
        Dictionary<string, int> ProbeTableCounts,
        Dictionary<string, int> ProbeAuditOnlyTables,
        List<string> SampleSqlWrites,
        IReadOnlyList<string> PostCommitChanges);

    private sealed class DiscoveredIdentityCatalog
    {
        public List<string> UserIds { get; } = [];
        public List<string> RoleIds { get; } = [];
        public List<string> PermissionIds { get; } = [];
        public Dictionary<string, long> UserNumericIds { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, long> RoleNumericIds { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, long> PermissionNumericIds { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> UserPkToPreferredId { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> RolePkToPreferredId { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> PermissionPkToPreferredId { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<(string RoleId, string PermissionId)> ExistingRolePermissions { get; } = new(CaseInsensitivePairComparer.Instance);
        public HashSet<(string UserId, string RoleId)> ExistingUserRoles { get; } = new(CaseInsensitivePairComparer.Instance);

        public string? PrimaryUserId => UserIds.Count > 0 ? UserIds[0] : null;
        public string? PrimaryRoleId => RoleIds.Count > 0 ? RoleIds[0] : null;
        public string? PrimaryPermissionId => PermissionIds.Count > 0 ? PermissionIds[0] : null;
    }

    private sealed class CaseInsensitivePairComparer : IEqualityComparer<(string First, string Second)>
    {
        public static readonly CaseInsensitivePairComparer Instance = new();

        public bool Equals((string First, string Second) x, (string First, string Second) y) =>
            string.Equals(x.First, y.First, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(x.Second, y.Second, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string First, string Second) obj)
        {
            HashCode hash = new();
            hash.Add(obj.First, StringComparer.OrdinalIgnoreCase);
            hash.Add(obj.Second, StringComparer.OrdinalIgnoreCase);
            return hash.ToHashCode();
        }
    }
}
