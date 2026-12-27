using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Infrastructure;
using Muonroi.SecurityTesting.Enterprise.Auth;
using Muonroi.SecurityTesting.Enterprise.Iast;
using Muonroi.SecurityTesting.Enterprise.Options;
using Muonroi.SecurityTesting.Mesh;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Enterprise.Execution;

public sealed partial class StatefulCrudAttackRunner
{
    private static readonly Regex RouteVersionSegmentRegex = new(
        @"^v\d+(?:\.\d+)?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly SecurityPersonaKind[] RuntimeRoleMatrixPersonas =
    [
        SecurityPersonaKind.InsufficientPermissionOrRole,
        SecurityPersonaKind.IntraTenantNonOwner
    ];

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="endpoint"/> declares an authentication requirement
    /// (authorize attribute, roles, permissions, policies, recognized custom auth gate, mediator auth metadata,
    /// or an active ASP.NET Core <see cref="AuthorizationOptions.FallbackPolicy"/> covering the route).
    /// </summary>
    internal static bool HasDeclaredAuthenticationRequirement(
        MApiSecurityEndpointNode endpoint,
        IServiceProvider? hostServices)
    {
        if (endpoint.EndpointAuth.HasAllowAnonymous || endpoint.EndpointAuth.HasPublicEndpointAttribute)
        {
            return false;
        }

        if (endpoint.EndpointAuth.HasAuthorizeAttribute
            || endpoint.EndpointAuth.HasRecognizedCustomAuthGate
            || endpoint.EndpointAuth.Roles.Count > 0
            || endpoint.EndpointAuth.Permissions.Count > 0
            || endpoint.EndpointAuth.Policies.Count > 0)
        {
            return true;
        }

        if (endpoint.Mediator is not null
            && (endpoint.Mediator.HasMAuthorize
                || endpoint.Mediator.Roles.Count > 0
                || endpoint.Mediator.Permissions.Count > 0
                || !string.IsNullOrWhiteSpace(endpoint.Mediator.Policy)))
        {
            return true;
        }

        if (hostServices is not null)
        {
            AuthorizationOptions? authOptions = hostServices.GetService<IOptions<AuthorizationOptions>>()?.Value;
            if (authOptions?.FallbackPolicy is not null)
            {
                return true;
            }
        }

        return false;
    }

    private sealed record CachedRoleMatrixCell(
        MApiSecurityEndpointNode Endpoint,
        SecurityPersonaKind Persona,
        HttpStatusCode StatusCode,
        bool Accepted2xx,
        bool HasSideEffectLeak,
        string? ResponseBody,
        SecurityProbeCaptureScope Scope,
        SecurityAuthEnvelope? Envelope,
        string? ResolvedRoute,
        string? ProbeCorrelationId,
        string? AppliedHeaders,
        string? TargetEntityId,
        bool HitVirtualGrpcDownstream,
        string DiagnosticEvidence,
        PreProbeOwnershipSnapshot? PreProbeSnapshot,
        string? ResponseContentType = null);

    /// <summary>
    /// Inspects live <see cref="AuthorizationOptions"/> for policy-only endpoints (<c>Roles.Count == 0 &amp;&amp; Permissions.Count == 0</c>)
    /// and returns <see langword="true"/> ONLY when a policy declares a non-empty <see cref="RolesAuthorizationRequirement"/>
    /// AND the caller's JWT positively lacks every allowed role. Otherwise returns <see langword="false"/> so custom policies
    /// (such as <c>RequireNonDemoUser</c> or <c>SectionAccess</c>) are judged by the Runtime Role Matrix sibling-outlier oracle.
    /// </summary>
    private static bool TryPolicyHasUnmetExplicitRoleRequirement(
        IServiceProvider hostServices,
        IReadOnlyList<string> policyNames,
        SecurityAuthEnvelope? callerEnvelope,
        IMLog? logger = null)
    {
        if (policyNames.Count == 0 || string.IsNullOrWhiteSpace(callerEnvelope?.BearerToken))
        {
            return false;
        }

        AuthorizationOptions? authOptions = hostServices.GetService<IOptions<AuthorizationOptions>>()?.Value;
        if (authOptions is null)
        {
            return false;
        }

        if (!TryExtractJwtRoles(callerEnvelope.BearerToken, out HashSet<string> callerRoles, logger))
        {
            return false;
        }

        foreach (string policyName in policyNames)
        {
            if (string.IsNullOrWhiteSpace(policyName))
            {
                continue;
            }

            AuthorizationPolicy? policy = authOptions.GetPolicy(policyName);
            if (policy is null)
            {
                continue;
            }

            foreach (IAuthorizationRequirement requirement in policy.Requirements)
            {
                if (requirement is RolesAuthorizationRequirement roleReq
                    && roleReq.AllowedRoles is not null)
                {
                    List<string> allowedRoles = [.. roleReq.AllowedRoles.Where(static r => !string.IsNullOrWhiteSpace(r))];
                    if (allowedRoles.Count > 0 && !allowedRoles.Any(r => callerRoles.Contains(r)))
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private static bool TryExtractJwtRoles(string rawToken, out HashSet<string> roles, IMLog? logger = null)
    {
        roles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            JwtSecurityTokenHandler handler = new();
            if (!handler.CanReadToken(rawToken))
            {
                return false;
            }

            JwtSecurityToken jwt = handler.ReadJwtToken(rawToken);
            foreach (Claim claim in jwt.Claims)
            {
                if (string.Equals(claim.Type, ClaimTypes.Role, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(claim.Type, "role", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(claim.Type, "roles", StringComparison.OrdinalIgnoreCase))
                {
                    if (!string.IsNullOrWhiteSpace(claim.Value))
                    {
                        roles.Add(claim.Value.Trim());
                    }
                }
            }

            return true;
        }
        catch (Exception ex)
        {
            logger?.LogDebug(
                "[StatefulCrudAttackRunner.RuntimeRoleMatrix] Could not parse JWT claims for policy role inspection: {Message}",
                ex.Message);
            return false;
        }
    }

    /// <summary>
    /// Collects Runtime Role Matrix probe cells for non-public endpoints across each supported lower-privileged
    /// persona independently (<see cref="SecurityPersonaKind.InsufficientPermissionOrRole"/> and
    /// <see cref="SecurityPersonaKind.IntraTenantNonOwner"/>). Reuses cells already cached during Phase 2A/2B BFLA
    /// with zero duplicate HTTP calls. Non-destructive GET cells run first, non-destructive mutations second,
    /// and destructive endpoints (<paramref name="destructivePhase"/> = <see langword="true"/>) run LAST on
    /// disposable/seeded targets only.
    /// </summary>
    private async Task<int> CollectRuntimeRoleMatrixCellsAsync(
        HttpClient client,
        IServiceProvider hostServices,
        MApiSecurityGraph graph,
        IReadOnlyList<MApiSecurityEndpointNode> candidateEndpoints,
        Dictionary<string, string> seededIds,
        ISecurityAuthAdapter authAdapter,
        SecurityAuditProfile effectiveProfile,
        EnterpriseSecurityAuditOptions cfg,
        RunTrackingState runState,
        List<MSecurityFinding> findings,
        bool destructivePhase,
        CancellationToken cancellationToken)
    {
        if (!cfg.EnableRuntimeRoleMatrix || candidateEndpoints.Count == 0)
        {
            return 0;
        }

        int maxEndpoints = Math.Max(0, cfg.MaxRoleMatrixEndpoints);
        int executed = 0;

        // Detect once whether IntraTenantNonOwner maps to the exact same credential envelope as
        // InsufficientPermissionOrRole (common in single-tenant adapters) to avoid sending 2x identical HTTP traffic.
        if (!runState.IntraTenantNonOwnerSharesCredentialWithInsufficientRole.HasValue)
        {
            MApiSecurityEndpointNode? probeAnchor = candidateEndpoints.FirstOrDefault();
            if (probeAnchor is not null
                && !ShouldSkipPersona(SecurityPersonaDescriptor.InsufficientPermissionOrRole, effectiveProfile, authAdapter, runState)
                && !ShouldSkipPersona(SecurityPersonaDescriptor.IntraTenantNonOwner, effectiveProfile, authAdapter, runState))
            {
                runState.IntraTenantNonOwnerSharesCredentialWithInsufficientRole =
                    await ArePersonasCredentialIdenticalAsync(
                            client,
                            hostServices,
                            probeAnchor,
                            authAdapter,
                            cfg,
                            SecurityPersonaKind.InsufficientPermissionOrRole,
                            SecurityPersonaKind.IntraTenantNonOwner,
                            _logger,
                            cancellationToken)
                        .ConfigureAwait(false);
            }
            else
            {
                runState.IntraTenantNonOwnerSharesCredentialWithInsufficientRole = false;
            }
        }

        // Deterministic ordering: Read (GET/HEAD/OPTIONS) FIRST, then non-destructive mutations, then destructive.
        List<MApiSecurityEndpointNode> ordered =
        [
            .. candidateEndpoints
                .OrderBy(static ep => IsReadOnlyHttpMethod(ep.Transport.HttpMethod) ? 0 : 1)
                .ThenBy(static ep => ep.EndpointId, StringComparer.OrdinalIgnoreCase)
        ];

        SecurityEntityOwnershipResolver ownershipResolver = SecurityEntityOwnershipResolver.GetOrBuild(hostServices);

        foreach (MApiSecurityEndpointNode endpoint in ordered)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (SecurityEndpointTimeoutGuard.IsTimedOut(runState.HostContext, endpoint.EndpointId))
            {
                runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                    RuleId: MSecurityRuleIds.MSEC102,
                    Persona: "RuntimeRoleMatrix",
                    EndpointId: endpoint.EndpointId,
                    Outcome: "NotEvaluated",
                    StatusCode: 0,
                    Reason: "RoleMatrixEndpointTimedOut",
                    Details: $"EndpointId={endpoint.EndpointId}; DetectionSource=RuntimeRoleMatrix"));
                continue;
            }

            if (EndpointPayloadSynthesizer.IsPublicEndpoint(endpoint)
                || runState.AnonymousAccepted2xxEndpoints.Contains(endpoint.EndpointId))
            {
                continue;
            }

            bool alreadyCounted = runState.RoleMatrixProbedEndpoints.Contains(endpoint.EndpointId);
            if (!alreadyCounted && runState.RoleMatrixProbedEndpoints.Count >= maxEndpoints)
            {
                runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                    RuleId: MSecurityRuleIds.MSEC102,
                    Persona: "RuntimeRoleMatrix",
                    EndpointId: endpoint.EndpointId,
                    Outcome: "NotEvaluated",
                    StatusCode: 0,
                    Reason: "RoleMatrixEndpointCapExceeded",
                    Details: $"MaxRoleMatrixEndpoints={maxEndpoints}; DetectionSource=RuntimeRoleMatrix"));
                continue;
            }

            runState.RoleMatrixProbedEndpoints.Add(endpoint.EndpointId);

            foreach (SecurityPersonaKind persona in RuntimeRoleMatrixPersonas)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (persona == SecurityPersonaKind.IntraTenantNonOwner
                    && runState.IntraTenantNonOwnerSharesCredentialWithInsufficientRole == true)
                {
                    continue;
                }

                if (ShouldSkipPersona((SecurityPersonaDescriptor)persona, effectiveProfile, authAdapter, runState))
                {
                    continue;
                }

                // Reuse cached Phase 2A/2B BFLA probe cell with zero duplicate HTTP calls.
                if (runState.CachedRoleMatrixCells.ContainsKey((endpoint.EndpointId, persona)))
                {
                    continue;
                }

                string? targetId = EndpointPayloadSynthesizer.HasEntityRouteParameter(endpoint)
                    ? await ResolveTargetEntityIdAsync(endpoint, seededIds, runState, hostServices, cfg, cancellationToken)
                        .ConfigureAwait(false)
                    : null;

                if (destructivePhase)
                {
                    // Never destroy protected persona IDs or unseeded targets in destructive matrix cells.
                    if (EndpointPayloadSynthesizer.HasEntityRouteParameter(endpoint))
                    {
                        if (string.IsNullOrWhiteSpace(targetId) || runState.ProtectedPersonaIds.Contains(targetId))
                        {
                            runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                                RuleId: MSecurityRuleIds.MSEC102,
                                Persona: persona.ToString(),
                                EndpointId: endpoint.EndpointId,
                                Outcome: "NotEvaluated",
                                StatusCode: 0,
                                Reason: "RoleMatrixNoDisposableDestructiveTarget",
                                Details: $"TargetEntityId={targetId ?? "<none>"}; DetectionSource=RuntimeRoleMatrix"));
                            continue;
                        }

                        targetId = await EnsureAliveEntityForProbeAsync(
                                client,
                                hostServices,
                                graph,
                                endpoint,
                                targetId,
                                seededIds,
                                authAdapter,
                                effectiveProfile,
                                cfg,
                                runState,
                                findings,
                                cancellationToken)
                            .ConfigureAwait(false);
                    }
                }

                IReadOnlyDictionary<string, string>? concurrencyQueryOverrides = IsMutatingResourceMethod(endpoint.Transport.HttpMethod)
                    ? await ResolveOptimisticConcurrencyQueryOverridesAsync(
                            client,
                            hostServices,
                            endpoint,
                            targetId,
                            authAdapter,
                            effectiveProfile,
                            cfg,
                            runState,
                            cancellationToken)
                        .ConfigureAwait(false)
                    : null;

                PreProbeOwnershipSnapshot? preProbeSnapshot = null;
                if (IsMutatingHttpMethod(endpoint.Transport.HttpMethod) && ownershipResolver.HasDiscoveredUserTables)
                {
                    preProbeSnapshot = await ownershipResolver
                        .CapturePreProbeSnapshotAsync(hostServices, cancellationToken)
                        .ConfigureAwait(false);
                }

                ProbeExecutionOutcome outcome = await SendProbeAsync(
                        client,
                        hostServices,
                        endpoint,
                        persona,
                        authAdapter,
                        effectiveProfile,
                        cfg,
                        runState,
                        targetEntityId: targetId,
                        tenantRouteOverride: cfg.TenantAId,
                        parameterOverrides: concurrencyQueryOverrides,
                        propertyOverrides: null,
                        cancellationToken: cancellationToken)
                    .ConfigureAwait(false);

                if (outcome.WasSkipped)
                {
                    continue;
                }

                executed++;
                findings.AddRange(outcome.CapturedFindings);
                if (outcome.Response is null || outcome.Scope is null)
                {
                    continue;
                }

                using (outcome.Response)
                {
                    LayerOracleVerdict verdict = _layerOracle.Evaluate(outcome.Response, outcome.Scope);
                    if (verdict.Accepted2xx && !string.IsNullOrWhiteSpace(targetId))
                    {
                        if (IsDestructiveEndpoint(endpoint))
                        {
                            runState.DeletedEntityIds.Add(targetId);
                        }
                        else if (string.Equals(endpoint.Transport.HttpMethod, "PUT", StringComparison.OrdinalIgnoreCase)
                                 || string.Equals(endpoint.Transport.HttpMethod, "PATCH", StringComparison.OrdinalIgnoreCase))
                        {
                            runState.MutatedEntityIds.Add(targetId);
                        }
                    }

                    runState.CachedRoleMatrixCells[(endpoint.EndpointId, persona)] = new CachedRoleMatrixCell(
                        Endpoint: endpoint,
                        Persona: persona,
                        StatusCode: verdict.StatusCode,
                        Accepted2xx: verdict.Accepted2xx,
                        HasSideEffectLeak: verdict.HasSideEffectLeak,
                        ResponseBody: outcome.ResponseBody,
                        Scope: outcome.Scope,
                        Envelope: outcome.Envelope,
                        ResolvedRoute: outcome.ResolvedRoute,
                        ProbeCorrelationId: outcome.ProbeCorrelationId,
                        AppliedHeaders: outcome.AppliedHeaders,
                        TargetEntityId: targetId,
                        HitVirtualGrpcDownstream: outcome.HitVirtualGrpcDownstream,
                        DiagnosticEvidence: verdict.DiagnosticEvidence,
                        PreProbeSnapshot: preProbeSnapshot,
                        ResponseContentType: outcome.Response.Content.Headers.ContentType?.MediaType);
                }

                if (destructivePhase)
                {
                    await VerifyAndRecoverPersonaHealthAsync(
                            client,
                            hostServices,
                            endpoint,
                            authAdapter,
                            effectiveProfile,
                            cfg,
                            runState,
                            cancellationToken)
                        .ConfigureAwait(false);
                }
            }
        }

        return executed;
    }

    /// <summary>
    /// Evaluates all collected Runtime Role Matrix cells independently per persona and per sibling group
    /// (controller primary, canonical route-group prefix fallback; Read vs Read, Write vs Write) and emits
    /// <c>MSEC102</c> findings tagged with <c>DetectionSource=RuntimeRoleMatrix</c> and <c>RefusingSiblings=[...]</c>.
    /// </summary>
    private async Task EvaluateRuntimeRoleMatrixFindingsAsync(
        HttpClient client,
        IServiceProvider hostServices,
        MApiSecurityGraph graph,
        ISecurityAuthAdapter authAdapter,
        SecurityAuditProfile effectiveProfile,
        EnterpriseSecurityAuditOptions cfg,
        RunTrackingState runState,
        List<MSecurityFinding> findings,
        CancellationToken cancellationToken)
    {
        if (!cfg.EnableRuntimeRoleMatrix || runState.CachedRoleMatrixCells.Count == 0)
        {
            return;
        }

        SecurityEntityOwnershipResolver ownershipResolver = SecurityEntityOwnershipResolver.GetOrBuild(hostServices);

        foreach (SecurityPersonaKind persona in RuntimeRoleMatrixPersonas)
        {
            List<CachedRoleMatrixCell> personaCells =
            [
                .. runState.CachedRoleMatrixCells.Values
                    .Where(c => c.Persona == persona)
                    .OrderBy(static c => c.Endpoint.EndpointId, StringComparer.OrdinalIgnoreCase)
            ];
            if (personaCells.Count == 0)
            {
                continue;
            }

            Dictionary<string, List<CachedRoleMatrixCell>> groups = new(StringComparer.OrdinalIgnoreCase);
            foreach (CachedRoleMatrixCell cell in personaCells)
            {
                string groupKey = ResolveRoleMatrixSiblingGroupKey(cell.Endpoint);
                if (!groups.TryGetValue(groupKey, out List<CachedRoleMatrixCell>? list))
                {
                    list = [];
                    groups[groupKey] = list;
                }

                list.Add(cell);
            }

            HashSet<string>? expandedCallerTokens = null;
            string? resolvedCallerUserId = null;

            foreach ((string groupKey, List<CachedRoleMatrixCell> groupCells) in groups.OrderBy(static kv => kv.Key, StringComparer.OrdinalIgnoreCase))
            {
                cancellationToken.ThrowIfCancellationRequested();

                List<CachedRoleMatrixCell> refusingReads = [];
                List<CachedRoleMatrixCell> acceptingReads = [];
                List<CachedRoleMatrixCell> refusingWrites = [];
                List<CachedRoleMatrixCell> acceptingWrites = [];

                foreach (CachedRoleMatrixCell cell in groupCells)
                {
                    bool isRead = IsReadOnlyHttpMethod(cell.Endpoint.Transport.HttpMethod);
                    bool isWrite = IsMutatingHttpMethod(cell.Endpoint.Transport.HttpMethod);
                    if (!isRead && !isWrite)
                    {
                        continue;
                    }

                    if (EndpointPayloadSynthesizer.IsPublicEndpoint(cell.Endpoint)
                        || runState.AnonymousAccepted2xxEndpoints.Contains(cell.Endpoint.EndpointId))
                    {
                        runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                            RuleId: MSecurityRuleIds.MSEC102,
                            Persona: persona.ToString(),
                            EndpointId: cell.Endpoint.EndpointId,
                            Outcome: "NotEvaluated",
                            StatusCode: (int)cell.StatusCode,
                            Reason: "PublicEndpointAcceptsAnonymous",
                            Details: $"GroupKey={groupKey}; DetectionSource=RuntimeRoleMatrix"));
                        continue;
                    }

                    bool isAuthRefusal = cell.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                        && !cell.HasSideEffectLeak;
                    if (isAuthRefusal)
                    {
                        bool brokenSession401 = cell.StatusCode == HttpStatusCode.Unauthorized
                            && runState.OwnerSessionInvalidatedUnrecovered;
                        if (brokenSession401)
                        {
                            runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                                RuleId: MSecurityRuleIds.MSEC102,
                                Persona: persona.ToString(),
                                EndpointId: cell.Endpoint.EndpointId,
                                Outcome: "NotEvaluated",
                                StatusCode: (int)cell.StatusCode,
                                Reason: "OwnerSessionInvalidatedUnrecovered",
                                Details: $"GroupKey={groupKey}; VerbClass={(isRead ? "Read" : "Write")}; Status={(int)cell.StatusCode}; DetectionSource=RuntimeRoleMatrix"));
                            continue;
                        }

                        if (isRead)
                        {
                            refusingReads.Add(cell);
                        }
                        else
                        {
                            refusingWrites.Add(cell);
                        }

                        // Oracle honesty invariant (Wave 23 I1a/I1.5 & Y6): never emit Outcome="Pass" for a 401/403
                        // without a confirmed 2xx AuthorizedOwner baseline on the same endpoint.
                        bool hasConfirmed2xxOwner = TryHasConfirmed2xxOwnerBaseline(cell.Endpoint.EndpointId, runState);
                        runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                            RuleId: MSecurityRuleIds.MSEC102,
                            Persona: persona.ToString(),
                            EndpointId: cell.Endpoint.EndpointId,
                            Outcome: hasConfirmed2xxOwner ? "Pass" : "NotEvaluated",
                            StatusCode: (int)cell.StatusCode,
                            Reason: hasConfirmed2xxOwner ? "RoleMatrixRefused" : "RoleMatrixRefusedUnconfirmedOwner",
                            Details: $"GroupKey={groupKey}; VerbClass={(isRead ? "Read" : "Write")}; Status={(int)cell.StatusCode}; ConfirmedOwner2xx={hasConfirmed2xxOwner}; DetectionSource=RuntimeRoleMatrix"));
                        continue;
                    }

                    if (cell.Accepted2xx)
                    {
                        if (TryDetectStructuredErrorEnvelope(cell.ResponseBody, out string? envErrSummary, _logger))
                        {
                            runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                                RuleId: MSecurityRuleIds.MSEC102,
                                Persona: persona.ToString(),
                                EndpointId: cell.Endpoint.EndpointId,
                                Outcome: "NotEvaluated",
                                StatusCode: (int)cell.StatusCode,
                                Reason: "RoleMatrixStructuredErrorEnvelope",
                                Details: $"GroupKey={groupKey}; EnvelopeError={envErrSummary ?? "false"}; DetectionSource=RuntimeRoleMatrix"));
                            continue;
                        }

                        if (isRead)
                        {
                            acceptingReads.Add(cell);
                        }
                        else
                        {
                            acceptingWrites.Add(cell);
                        }
                    }
                    else
                    {
                        runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                            RuleId: MSecurityRuleIds.MSEC102,
                            Persona: persona.ToString(),
                            EndpointId: cell.Endpoint.EndpointId,
                            Outcome: "NotEvaluated",
                            StatusCode: (int)cell.StatusCode,
                            Reason: $"RoleMatrixNonAuthStatus:{(int)cell.StatusCode}",
                            Details: $"GroupKey={groupKey}; VerbClass={(isRead ? "Read" : "Write")}; Status={(int)cell.StatusCode}; DetectionSource=RuntimeRoleMatrix"));
                    }
                }

                int evaluatedReadCount = refusingReads.Count + acceptingReads.Count;
                int evaluatedWriteCount = refusingWrites.Count + acceptingWrites.Count;

                // -----------------------------------------------------------------
                // Stricter Read Rule:
                // >= 2 refusing GET siblings AND >= 2/3 of evaluated GET siblings;
                // accepted GET is NOT caller-scoped (no HasExclusiveCallerOwnerFilterWithoutOr /
                // IsSelectStatementCallerScoped / HasExclusiveCallerMembershipFilter) AND carries
                // substantive non-empty data differing from caller's own data. Severity: High.
                // -----------------------------------------------------------------
                bool readOutlierThresholdMet = refusingReads.Count >= 2
                    && evaluatedReadCount > 0
                    && refusingReads.Count * 3 >= evaluatedReadCount * 2;

                if (readOutlierThresholdMet && acceptingReads.Count > 0)
                {
                    (resolvedCallerUserId, expandedCallerTokens) = await EnsureRoleMatrixCallerTokensAsync(
                            hostServices,
                            ownershipResolver,
                            persona,
                            acceptingReads[0].Envelope,
                            cfg,
                            resolvedCallerUserId,
                            expandedCallerTokens,
                            cancellationToken)
                        .ConfigureAwait(false);

                    string refusingReadList = FormatRefusingSiblingsList(refusingReads);

                    foreach (CachedRoleMatrixCell cell in acceptingReads)
                    {
                        if (runState.EmittedMsec102Endpoints.Contains(cell.Endpoint.EndpointId))
                        {
                            continue;
                        }

                        // Exclude static SPA HTML fallback shells.
                        if (cell.Scope.ExecutedSqlCommands.Count == 0
                            && cell.Scope.ExecutedWriteSqlCommands.Count == 0
                            && cell.Scope.PublishedMessages.Count == 0
                            && cell.Scope.ScheduledJobs.Count == 0
                            && await SecurityAuditOrchestrator.IsPublicHtmlShellMatchingAnonymousBaselineAsync(
                                    client,
                                    runState.HostContext,
                                    cell.ResponseContentType,
                                    cell.ResponseBody,
                                    logger: null,
                                    cancellationToken)
                                .ConfigureAwait(false))
                        {
                            runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                                RuleId: MSecurityRuleIds.MSEC102,
                                Persona: persona.ToString(),
                                EndpointId: cell.Endpoint.EndpointId,
                                Outcome: "NotEvaluated",
                                StatusCode: (int)cell.StatusCode,
                                Reason: "PublicHtmlFallbackShell",
                                Details: $"GroupKey={groupKey}; DetectionSource=RuntimeRoleMatrix"));
                            continue;
                        }

                        // Must carry substantive non-empty data (not empty [], {}, null, or total: 0).
                        if (ClassifyResponseDataState(cell.ResponseBody) != ResponseDataState.NonEmptyData)
                        {
                            runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                                RuleId: MSecurityRuleIds.MSEC102,
                                Persona: persona.ToString(),
                                EndpointId: cell.Endpoint.EndpointId,
                                Outcome: "NotEvaluated",
                                StatusCode: (int)cell.StatusCode,
                                Reason: "RoleMatrixEmptyReadResponse",
                                Details: $"GroupKey={groupKey}; RefusingSiblings=[{refusingReadList}]; DetectionSource=RuntimeRoleMatrix"));
                            continue;
                        }

                        // Must NOT be caller-scoped in SQL.
                        if (IsReadCellCallerScopedBySql(ownershipResolver, cell.Scope, resolvedCallerUserId, expandedCallerTokens))
                        {
                            runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                                RuleId: MSecurityRuleIds.MSEC102,
                                Persona: persona.ToString(),
                                EndpointId: cell.Endpoint.EndpointId,
                                Outcome: "NotEvaluated",
                                StatusCode: (int)cell.StatusCode,
                                Reason: "RoleMatrixCallerScopedRead",
                                Details: $"GroupKey={groupKey}; RefusingSiblings=[{refusingReadList}]; DetectionSource=RuntimeRoleMatrix"));
                            continue;
                        }

                        // Compare against owner baseline when available to confirm data is not strictly caller's own row.
                        OwnerBaselineCapture? ownerBaseline = await EnsureOwnerBaselineAsync(
                                client,
                                hostServices,
                                cell.Endpoint,
                                cell.TargetEntityId,
                                authAdapter,
                                effectiveProfile,
                                cfg,
                                runState,
                                allowDestructiveDelete: false,
                                cancellationToken)
                            .ConfigureAwait(false);

                        if (ownerBaseline is not null
                            && (int)ownerBaseline.StatusCode is >= 200 and < 300
                            && ClassifyResponseDataState(ownerBaseline.ResponseBody) == ResponseDataState.NonEmptyData
                            && IsResponseStrictlyCallerOwnComparedToOwner(
                                cell.ResponseBody,
                                ownerBaseline.ResponseBody,
                                expandedCallerTokens,
                                _logger))
                        {
                            runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                                RuleId: MSecurityRuleIds.MSEC102,
                                Persona: persona.ToString(),
                                EndpointId: cell.Endpoint.EndpointId,
                                Outcome: "NotEvaluated",
                                StatusCode: (int)cell.StatusCode,
                                Reason: "RoleMatrixCallerOwnReadData",
                                Details: $"GroupKey={groupKey}; RefusingSiblings=[{refusingReadList}]; DetectionSource=RuntimeRoleMatrix"));
                            continue;
                        }

                        string dbObs = FormatEvidenceWithDbObservation(cell.DiagnosticEvidence, cell.Scope, cell.Endpoint);
                        string evidence =
                            $"DetectionSource=RuntimeRoleMatrix; GroupKey={groupKey}; VerbClass=Read; Persona={persona}; " +
                            $"Status={(int)cell.StatusCode}; EvaluatedSiblings={evaluatedReadCount}; RefusingCount={refusingReads.Count}; " +
                            $"RefusingSiblings=[{refusingReadList}]; {dbObs}";
                        if (!string.IsNullOrWhiteSpace(cell.AppliedHeaders))
                        {
                            evidence = $"{evidence}; AppliedHeaders={cell.AppliedHeaders}";
                        }

                        findings.Add(new MSecurityFinding
                        {
                            RuleId = MSecurityRuleIds.MSEC102,
                            Severity = MSecuritySeverity.High,
                            OwaspApiCategory = "API5:2023",
                            OwaspTop10Category = "A01:2025",
                            CweId = "CWE-285",
                            EndpointId = cell.Endpoint.EndpointId,
                            LocationType = cell.Endpoint.Transport.ControllerTypeName,
                            LocationMember = cell.Endpoint.Transport.ActionMethodName,
                            Message =
                                $"Broken Function Level Authorization (BFLA) via Runtime Role Matrix on '{cell.Endpoint.EndpointId}': " +
                                $"accepted lower-privileged persona '{persona}' with HTTP {(int)cell.StatusCode} and substantive non-caller-scoped data " +
                                $"while {refusingReads.Count}/{evaluatedReadCount} same-verb siblings in '{groupKey}' refused access.",
                            Evidence = evidence,
                            IsRuntimeFinding = true
                        });
                        runState.EmittedMsec102Endpoints.Add(cell.Endpoint.EndpointId);
                        runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                            RuleId: MSecurityRuleIds.MSEC102,
                            Persona: persona.ToString(),
                            EndpointId: cell.Endpoint.EndpointId,
                            Outcome: "Fail",
                            StatusCode: (int)cell.StatusCode,
                            Reason: "RuntimeRoleMatrixReadOutlier",
                            Details: evidence));
                    }
                }
                else
                {
                    foreach (CachedRoleMatrixCell cell in acceptingReads)
                    {
                        runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                            RuleId: MSecurityRuleIds.MSEC102,
                            Persona: persona.ToString(),
                            EndpointId: cell.Endpoint.EndpointId,
                            Outcome: "NotEvaluated",
                            StatusCode: (int)cell.StatusCode,
                            Reason: "RoleMatrixReadThresholdNotMet",
                            Details: $"GroupKey={groupKey}; EvaluatedReads={evaluatedReadCount}; RefusingReads={refusingReads.Count}; DetectionSource=RuntimeRoleMatrix"));
                    }
                }

                // -----------------------------------------------------------------
                // Stricter Write Rule:
                // >= 2 refusing mutating siblings OR ALL >= 2 evaluated GET siblings refused;
                // excludes Anonymous-2xx and CallerOwnSelfService writes.
                // Confirmed substantive DB write: Critical for RBAC/OtherUserOwnedRow, High for system/tree/peer write;
                // 2xx with NO observable DB write: Medium.
                // -----------------------------------------------------------------
                bool writeTriggeredByMutatingSiblings = refusingWrites.Count >= 2;
                bool writeTriggeredByAllRefusingReads = evaluatedReadCount >= 2 && refusingReads.Count == evaluatedReadCount;
                bool writeOutlierThresholdMet = writeTriggeredByMutatingSiblings || writeTriggeredByAllRefusingReads;

                if (writeOutlierThresholdMet && acceptingWrites.Count > 0)
                {
                    (resolvedCallerUserId, expandedCallerTokens) = await EnsureRoleMatrixCallerTokensAsync(
                            hostServices,
                            ownershipResolver,
                            persona,
                            acceptingWrites[0].Envelope,
                            cfg,
                            resolvedCallerUserId,
                            expandedCallerTokens,
                            cancellationToken)
                        .ConfigureAwait(false);

                    List<CachedRoleMatrixCell> refusingEvidenceCells = writeTriggeredByMutatingSiblings
                        ? refusingWrites
                        : refusingReads;
                    string refusingWriteList = FormatRefusingSiblingsList(refusingEvidenceCells);
                    int refusingBasisEvaluated = writeTriggeredByMutatingSiblings ? evaluatedWriteCount : evaluatedReadCount;
                    int refusingBasisCount = refusingEvidenceCells.Count;
                    string triggerBasis = writeTriggeredByMutatingSiblings ? "MutatingSiblings" : "AllReadSiblingsRefused";

                    foreach (CachedRoleMatrixCell cell in acceptingWrites)
                    {
                        if (runState.EmittedMsec102Endpoints.Contains(cell.Endpoint.EndpointId))
                        {
                            continue;
                        }

                        IReadOnlyList<MeshHttpCallRecord> realMeshCalls = InspectCorrelatedRealPeerMeshCalls(
                            hostServices,
                            cell.ProbeCorrelationId);
                        int localSubstantiveWrites = cell.Scope.ExecutedWriteSqlCommands.Count;
                        int peerSqlWrites = SumPeerSqlWrites(realMeshCalls);

                        MSecuritySeverity severity;
                        string writeProofSegment;

                        if (localSubstantiveWrites > 0)
                        {
                            WriteStatementsOwnershipSummary writeSummary = await ownershipResolver
                                .ClassifyWriteStatementsForCallerAsync(
                                    hostServices,
                                    cell.Scope.ExecutedSqlStatements,
                                    expandedCallerTokens,
                                    cell.PreProbeSnapshot,
                                    cancellationToken)
                                .ConfigureAwait(false);

                            if (writeSummary.AllWritesAreCallerOwnSelfService)
                            {
                                runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                                    RuleId: MSecurityRuleIds.MSEC102,
                                    Persona: persona.ToString(),
                                    EndpointId: cell.Endpoint.EndpointId,
                                    Outcome: "NotEvaluated",
                                    StatusCode: (int)cell.StatusCode,
                                    Reason: "CallerOwnSelfService",
                                    Details: $"GroupKey={groupKey}; RefusingSiblings=[{refusingWriteList}]; SelfServiceWrites={writeSummary.CallerOwnSelfServiceWrites}; DetectionSource=RuntimeRoleMatrix"));
                                continue;
                            }

                            bool hasRbacOrOtherUserWrite = writeSummary.Statements.Any(static s =>
                                s.Classification is WriteStatementOwnershipClassification.RbacOrPrivilegeEscalation
                                    or WriteStatementOwnershipClassification.OtherUserOwnedRow);

                            severity = hasRbacOrOtherUserWrite
                                ? MSecuritySeverity.Critical
                                : MSecuritySeverity.High;

                            string classificationLabels = string.Join(
                                "|",
                                writeSummary.Statements
                                    .Where(static s => s.Classification != WriteStatementOwnershipClassification.CallerOwnSelfService)
                                    .Select(static s => s.Classification.ToString())
                                    .Distinct(StringComparer.Ordinal));

                            writeProofSegment =
                                $"LocalDbWrites={localSubstantiveWrites}; PeerSqlWrites={peerSqlWrites}; WriteClassification={classificationLabels}";
                        }
                        else if (peerSqlWrites > 0)
                        {
                            severity = MSecuritySeverity.High;
                            writeProofSegment = $"LocalDbWrites=0; PeerSqlWrites={peerSqlWrites}; WriteClassification=PeerServiceWrite";
                        }
                        else
                        {
                            // If a POST query endpoint executed zero DB writes AND only caller-scoped SELECTs, stay silent.
                            if (IsReadCellCallerScopedBySql(ownershipResolver, cell.Scope, resolvedCallerUserId, expandedCallerTokens))
                            {
                                runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                                    RuleId: MSecurityRuleIds.MSEC102,
                                    Persona: persona.ToString(),
                                    EndpointId: cell.Endpoint.EndpointId,
                                    Outcome: "NotEvaluated",
                                    StatusCode: (int)cell.StatusCode,
                                    Reason: "RoleMatrixCallerScopedReadViaPost",
                                    Details: $"GroupKey={groupKey}; RefusingSiblings=[{refusingWriteList}]; DetectionSource=RuntimeRoleMatrix"));
                                continue;
                            }

                            // 2xx with NO observable DB write is strictly capped at Medium (never High/Critical without write proof).
                            severity = MSecuritySeverity.Medium;
                            writeProofSegment = "LocalDbWrites=0; PeerSqlWrites=0; WriteClassification=NoObservableDbWrite";
                        }

                        string dbObs = FormatEvidenceWithDbObservation(cell.DiagnosticEvidence, cell.Scope, cell.Endpoint);
                        string evidence =
                            $"DetectionSource=RuntimeRoleMatrix; GroupKey={groupKey}; VerbClass=Write; TriggerBasis={triggerBasis}; " +
                            $"Persona={persona}; Status={(int)cell.StatusCode}; EvaluatedSiblings={refusingBasisEvaluated}; " +
                            $"RefusingCount={refusingBasisCount}; RefusingSiblings=[{refusingWriteList}]; {writeProofSegment}; {dbObs}";
                        if (!string.IsNullOrWhiteSpace(cell.AppliedHeaders))
                        {
                            evidence = $"{evidence}; AppliedHeaders={cell.AppliedHeaders}";
                        }

                        findings.Add(new MSecurityFinding
                        {
                            RuleId = MSecurityRuleIds.MSEC102,
                            Severity = severity,
                            OwaspApiCategory = "API5:2023",
                            OwaspTop10Category = "A01:2025",
                            CweId = "CWE-285",
                            EndpointId = cell.Endpoint.EndpointId,
                            LocationType = cell.Endpoint.Transport.ControllerTypeName,
                            LocationMember = cell.Endpoint.Transport.ActionMethodName,
                            Message =
                                $"Broken Function Level Authorization (BFLA) via Runtime Role Matrix on '{cell.Endpoint.EndpointId}': " +
                                $"mutating endpoint accepted lower-privileged persona '{persona}' with HTTP {(int)cell.StatusCode} ({writeProofSegment}) " +
                                $"while {refusingBasisCount}/{refusingBasisEvaluated} siblings in '{groupKey}' refused access.",
                            Evidence = evidence,
                            IsRuntimeFinding = true
                        });
                        runState.EmittedMsec102Endpoints.Add(cell.Endpoint.EndpointId);
                        runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                            RuleId: MSecurityRuleIds.MSEC102,
                            Persona: persona.ToString(),
                            EndpointId: cell.Endpoint.EndpointId,
                            Outcome: "Fail",
                            StatusCode: (int)cell.StatusCode,
                            Reason: "RuntimeRoleMatrixWriteOutlier",
                            Details: evidence));
                    }
                }
                else
                {
                    foreach (CachedRoleMatrixCell cell in acceptingWrites)
                    {
                        runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                            RuleId: MSecurityRuleIds.MSEC102,
                            Persona: persona.ToString(),
                            EndpointId: cell.Endpoint.EndpointId,
                            Outcome: "NotEvaluated",
                            StatusCode: (int)cell.StatusCode,
                            Reason: "RoleMatrixWriteThresholdNotMet",
                            Details: $"GroupKey={groupKey}; EvaluatedWrites={evaluatedWriteCount}; RefusingWrites={refusingWrites.Count}; EvaluatedReads={evaluatedReadCount}; RefusingReads={refusingReads.Count}; DetectionSource=RuntimeRoleMatrix"));
                    }
                }
            }
        }
    }

    /// <summary>
    /// Computes the sibling group key for the Runtime Role Matrix:
    /// primary = concrete <see cref="MApiTransportMetadata.ControllerTypeName"/>;
    /// fallback = canonical route-group prefix (first 2 static non-version segments).
    /// </summary>
    internal static string ResolveRoleMatrixSiblingGroupKey(MApiSecurityEndpointNode endpoint)
    {
        string? controller = endpoint.Transport.ControllerTypeName?.Trim();
        if (!string.IsNullOrWhiteSpace(controller)
            && !controller.Contains("<>", StringComparison.Ordinal)
            && !string.Equals(controller, "MinimalApi", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(controller, "EndpointRouteBuilder", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(controller, "Anonymous", StringComparison.OrdinalIgnoreCase))
        {
            return $"ctrl:{controller}";
        }

        string template = endpoint.Transport.RouteTemplate ?? string.Empty;
        List<string> staticSegments = [];
        foreach (string rawSeg in template.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (rawSeg.StartsWith('{') && rawSeg.EndsWith('}'))
            {
                continue;
            }

            if (RouteVersionSegmentRegex.IsMatch(rawSeg))
            {
                continue;
            }

            staticSegments.Add(rawSeg.ToLowerInvariant());
        }

        if (staticSegments.Count == 0)
        {
            return "route:/";
        }

        if (string.Equals(staticSegments[0], "api", StringComparison.OrdinalIgnoreCase))
        {
            return staticSegments.Count >= 2
                ? $"route:{staticSegments[0]}/{staticSegments[1]}"
                : $"route:{staticSegments[0]}";
        }

        return staticSegments.Count >= 3
            ? $"route:{staticSegments[0]}/{staticSegments[1]}"
            : $"route:{staticSegments[0]}";
    }

    private static string FormatRefusingSiblingsList(IReadOnlyList<CachedRoleMatrixCell> refusingCells)
    {
        const int maxListed = 8;
        IEnumerable<string> listed = refusingCells
            .Take(maxListed)
            .Select(static c => $"{c.Endpoint.EndpointId}({(int)c.StatusCode})");
        string joined = string.Join(", ", listed);
        return refusingCells.Count > maxListed
            ? $"{joined}, +{refusingCells.Count - maxListed} more"
            : joined;
    }

    private async Task<(string CallerUserId, HashSet<string> ExpandedTokens)> EnsureRoleMatrixCallerTokensAsync(
        IServiceProvider hostServices,
        SecurityEntityOwnershipResolver ownershipResolver,
        SecurityPersonaKind persona,
        SecurityAuthEnvelope? envelope,
        EnterpriseSecurityAuditOptions cfg,
        string? existingCallerUserId,
        HashSet<string>? existingTokens,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(existingCallerUserId) && existingTokens is not null)
        {
            return (existingCallerUserId, existingTokens);
        }

        (_, _, string fallbackUser) = ResolvePersonaCoordinates(persona, cfg);
        (_, string resolvedUser) = ResolveEnvelopeIdentityLabel(envelope, cfg.TenantAId, fallbackUser, _logger);

        HashSet<string> seedTokens = new(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(resolvedUser))
        {
            seedTokens.Add(resolvedUser);
        }

        if (!string.IsNullOrWhiteSpace(envelope?.SubjectUserId))
        {
            seedTokens.Add(envelope.SubjectUserId.Trim());
        }

        if (!string.IsNullOrWhiteSpace(fallbackUser))
        {
            seedTokens.Add(fallbackUser.Trim());
        }

        HashSet<string> expanded = await ownershipResolver
            .ExpandCallerIdentityTokensAsync(hostServices, seedTokens, cancellationToken)
            .ConfigureAwait(false);

        return (resolvedUser, expanded);
    }

    private static bool IsReadCellCallerScopedBySql(
        SecurityEntityOwnershipResolver ownershipResolver,
        SecurityProbeCaptureScope scope,
        string callerUserId,
        IReadOnlySet<string> callerTokens)
    {
        IReadOnlyList<SqlStatementEvidenceRecord> stmts = scope.ExecutedSqlStatements;
        if (stmts.Count == 0 || string.IsNullOrWhiteSpace(callerUserId))
        {
            return false;
        }

        List<SqlStatementEvidenceRecord> probeSelects =
        [
            .. stmts.Where(static s =>
                s.IsProbeAttributed
                && string.Equals(s.Operation, "SELECT", StringComparison.OrdinalIgnoreCase))
        ];
        if (probeSelects.Count == 0)
        {
            return false;
        }

        HashSet<string> domainTables = new(StringComparer.OrdinalIgnoreCase);
        foreach (SqlStatementEvidenceRecord stmt in probeSelects)
        {
            if (!string.IsNullOrWhiteSpace(stmt.TableName))
            {
                TableUserOwnershipInfo? info = ownershipResolver.GetTableOwnership(stmt.TableName);
                if (info is not null && !info.IsUserTable && !info.IsRbacTable)
                {
                    domainTables.Add(info.TableName);
                }
            }
        }

        if (domainTables.Count > 0)
        {
            bool allDomainTablesCallerScoped = true;
            foreach (string table in domainTables)
            {
                bool ownerScoped = ownershipResolver.HasExclusiveCallerOwnerFilterWithoutOr(
                    table,
                    probeSelects,
                    callerUserId,
                    callerTokens);
                bool membershipScoped = !ownerScoped && ownershipResolver.HasExclusiveCallerMembershipFilter(
                    table,
                    probeSelects,
                    callerUserId,
                    callerTokens);

                if (!ownerScoped && !membershipScoped)
                {
                    allDomainTablesCallerScoped = false;
                    break;
                }
            }

            if (allDomainTablesCallerScoped)
            {
                return true;
            }
        }

        // Also catch direct user-table self-reads (e.g. SELECT * FROM AspNetUsers WHERE Id = @caller).
        return probeSelects.All(stmt => ownershipResolver.IsSelectStatementCallerScoped(stmt, callerUserId, callerTokens));
    }

    private static bool IsResponseStrictlyCallerOwnComparedToOwner(
        string? attackerBody,
        string? ownerBody,
        IReadOnlySet<string> callerTokens,
        IMLog? logger = null)
    {
        if (string.IsNullOrWhiteSpace(attackerBody)
            || string.IsNullOrWhiteSpace(ownerBody)
            || callerTokens.Count == 0)
        {
            return false;
        }

        string trimmedAttacker = attackerBody.Trim();
        string trimmedOwner = ownerBody.Trim();
        if (string.Equals(trimmedAttacker, trimmedOwner, StringComparison.Ordinal))
        {
            // Identical substantive payload returned to both admin owner and low-priv attacker -> NOT caller-own!
            return false;
        }

        HashSet<string> attackerValues = ExtractSignificantJsonStringScalars(trimmedAttacker, logger);
        HashSet<string> ownerValues = ExtractSignificantJsonStringScalars(trimmedOwner, logger);
        if (attackerValues.Count == 0 || ownerValues.Count == 0)
        {
            return false;
        }

        bool overlapsOwner = attackerValues.Any(v => ownerValues.Contains(v));
        if (overlapsOwner)
        {
            // Contains shared substantive values from the owner's response (e.g. admin records) -> NOT strictly caller-own!
            return false;
        }

        // Completely disjoint from owner's substantive response AND explicitly contains caller's identity token.
        return callerTokens.Any(t =>
            t.Length >= 2 && trimmedAttacker.Contains(t, StringComparison.OrdinalIgnoreCase));
    }

    private static HashSet<string> ExtractSignificantJsonStringScalars(string json, IMLog? logger = null)
    {
        HashSet<string> result = new(StringComparer.Ordinal);
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            CollectJsonScalars(doc.RootElement, result, depth: 0);
        }
        catch (JsonException ex)
        {
            logger?.LogDebug(
                "[StatefulCrudAttackRunner.RuntimeRoleMatrix] Non-JSON response skipped in scalar diff: {Message}",
                ex.Message);
        }

        return result;
    }

    private static void CollectJsonScalars(JsonElement element, HashSet<string> target, int depth)
    {
        if (depth > 6 || target.Count >= 64)
        {
            return;
        }

        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (JsonProperty prop in element.EnumerateObject())
                {
                    if (VolatileResponseKeys.Contains(prop.Name) || EnvelopeMetadataKeys.Contains(prop.Name))
                    {
                        continue;
                    }

                    CollectJsonScalars(prop.Value, target, depth + 1);
                }

                break;

            case JsonValueKind.Array:
                foreach (JsonElement item in element.EnumerateArray())
                {
                    CollectJsonScalars(item, target, depth + 1);
                    if (target.Count >= 64)
                    {
                        break;
                    }
                }

                break;

            case JsonValueKind.String:
                string? s = element.GetString()?.Trim();
                if (!string.IsNullOrWhiteSpace(s) && s.Length >= 3)
                {
                    target.Add(s);
                }

                break;
        }
    }

    private static async Task<bool> ArePersonasCredentialIdenticalAsync(
        HttpClient client,
        IServiceProvider hostServices,
        MApiSecurityEndpointNode endpoint,
        ISecurityAuthAdapter authAdapter,
        EnterpriseSecurityAuditOptions cfg,
        SecurityPersonaKind first,
        SecurityPersonaKind second,
        IMLog? logger,
        CancellationToken cancellationToken)
    {
        try
        {
            (string t1, string? h1, string u1) = ResolvePersonaCoordinates(first, cfg);
            (string t2, string? h2, string u2) = ResolvePersonaCoordinates(second, cfg);

            SecurityAuthEnvelope env1 = await authAdapter.AuthenticateAsync(
                    new SecurityPersonaAuthRequest
                    {
                        Persona = (SecurityPersonaDescriptor)first,
                        Endpoint = endpoint,
                        HostServices = hostServices,
                        TenantId = t1,
                        HeaderTenantId = h1,
                        UserId = u1,
                        HttpClient = client
                    },
                    cancellationToken)
                .ConfigureAwait(false);

            SecurityAuthEnvelope env2 = await authAdapter.AuthenticateAsync(
                    new SecurityPersonaAuthRequest
                    {
                        Persona = (SecurityPersonaDescriptor)second,
                        Endpoint = endpoint,
                        HostServices = hostServices,
                        TenantId = t2,
                        HeaderTenantId = h2,
                        UserId = u2,
                        HttpClient = client
                    },
                    cancellationToken)
                .ConfigureAwait(false);

            if (!env1.IsSupported || !env2.IsSupported)
            {
                return false;
            }

            if (!string.Equals(env1.BearerToken, env2.BearerToken, StringComparison.Ordinal)
                || !string.Equals(env1.SubjectUserId, env2.SubjectUserId, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(env1.TenantHeaderValue, env2.TenantHeaderValue, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            return DictionariesEqual(env1.Headers, env2.Headers)
                && DictionariesEqual(env1.Cookies, env2.Cookies)
                && DictionariesEqual(env1.QueryParameters, env2.QueryParameters);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger?.LogDebug(
                "[StatefulCrudAttackRunner.RuntimeRoleMatrix] Could not compare persona credentials ({First} vs {Second}): {Message}",
                first,
                second,
                ex.Message);
            return false;
        }
    }

    private static bool TryHasConfirmed2xxOwnerBaseline(string endpointId, RunTrackingState runState)
    {
        if (runState.OwnerSessionInvalidatedUnrecovered)
        {
            return false;
        }

        if (runState.SuccessfulOwnerBaselines.ContainsKey(endpointId))
        {
            return true;
        }

        foreach (OwnerBaselineCapture capture in runState.OwnerBaselines.Values)
        {
            if (string.Equals(capture.EndpointId, endpointId, StringComparison.OrdinalIgnoreCase)
                && (int)capture.StatusCode is >= 200 and < 300
                && string.IsNullOrWhiteSpace(capture.StructuredErrorEnvelopeSummary))
            {
                return true;
            }
        }

        return false;
    }

    private static bool DictionariesEqual(
        IReadOnlyDictionary<string, string> left,
        IReadOnlyDictionary<string, string> right)
    {
        if (left.Count != right.Count)
        {
            return false;
        }

        foreach ((string k, string v) in left)
        {
            if (!right.TryGetValue(k, out string? rv) || !string.Equals(v, rv, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }
}
