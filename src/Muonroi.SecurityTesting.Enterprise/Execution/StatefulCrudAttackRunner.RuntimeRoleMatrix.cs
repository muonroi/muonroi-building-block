using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Infrastructure;
using Microsoft.Extensions.Caching.Memory;
using Muonroi.SecurityTesting.Enterprise.Auth;
using Muonroi.SecurityTesting.Enterprise.Iast;
using Muonroi.SecurityTesting.Enterprise.Options;
using Muonroi.SecurityTesting.Mesh;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Enterprise.Execution;

public sealed partial class StatefulCrudAttackRunner
{
    internal const string DeferRuntimeRoleMatrixPropertyKey =
        "Muonroi.EnterpriseSecurity.DeferRuntimeRoleMatrixToPostSimulation";

    private const string DeferredRoleMatrixStatePropertyKey =
        "Muonroi.EnterpriseSecurity.DeferredRoleMatrixState";

    private static readonly Regex RouteVersionSegmentRegex = new(
        @"^v\d+(?:\.\d+)?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly SecurityPersonaKind[] RuntimeRoleMatrixPersonas =
    [
        SecurityPersonaKind.InsufficientPermissionOrRole,
        SecurityPersonaKind.IntraTenantNonOwner
    ];

    private sealed record DeferredRoleMatrixState(
        RunTrackingState RunState,
        IReadOnlyList<MApiSecurityEndpointNode> NonDestructiveEndpoints,
        IReadOnlyList<MApiSecurityEndpointNode> DestructiveEndpoints,
        Dictionary<string, string> SeededIds,
        ISecurityAuthAdapter AuthAdapter,
        SecurityAuditProfile EffectiveProfile,
        EnterpriseSecurityAuditOptions Config);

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
        string? ResponseContentType = null,
        IReadOnlyList<string>? ObservedFileWrites = null,
        bool CacheFlushed = false,
        bool OwnerReadChangedAfterMutation = false,
        string? OwnerReadChangedEndpointId = null);

    /// <summary>
    /// Returns <see langword="true"/> when Phase 2A/2B should run a direct <c>ExecuteBflaProbeAsync</c> check:
    /// either the endpoint declares explicit roles/permissions, OR one of its policies declares a live
    /// <see cref="RolesAuthorizationRequirement"/> in <see cref="AuthorizationOptions"/>.
    /// Custom policies without explicit role requirements are probed exclusively in the post-simulation
    /// Runtime Role Matrix so Phase 2A/2B never alters state needed by BOLA, <c>MSEC202</c>, or deep simulation.
    /// </summary>
    private static bool ShouldRunDirectBflaProbe(
        MApiSecurityEndpointNode endpoint,
        IServiceProvider hostServices)
    {
        if (EndpointPayloadSynthesizer.HasExplicitRoleOrPermissionRequirements(endpoint))
        {
            return true;
        }

        if (endpoint.EndpointAuth.Policies.Count == 0)
        {
            return false;
        }

        return HasPolicyWithExplicitRoleRequirement(hostServices, endpoint.EndpointAuth.Policies);
    }

    private static bool HasPolicyWithExplicitRoleRequirement(
        IServiceProvider hostServices,
        IReadOnlyList<string> policyNames)
    {
        AuthorizationOptions? authOptions = hostServices.GetService<IOptions<AuthorizationOptions>>()?.Value;
        if (authOptions is null)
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
                    && roleReq.AllowedRoles is not null
                    && roleReq.AllowedRoles.Any(static r => !string.IsNullOrWhiteSpace(r)))
                {
                    return true;
                }
            }
        }

        return false;
    }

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
            if (authOptions?.FallbackPolicy is { Requirements.Count: > 0 })
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Returns <see langword="true"/> when an endpoint carries ONLY custom policy names (no explicit roles/permissions)
    /// and EVERY resolved policy in live <see cref="AuthorizationOptions"/> lacks standard authentication requirements
    /// (<see cref="DenyAnonymousAuthorizationRequirement"/>, <see cref="RolesAuthorizationRequirement"/>,
    /// <see cref="ClaimsAuthorizationRequirement"/>, <see cref="NameAuthorizationRequirement"/>) — indicating the
    /// custom policy intentionally permits anonymous callers when the endpoint returns HTTP 2xx to Anonymous.
    /// </summary>
    private static bool IsPolicyExplicitlyAllowingAnonymous(
        MApiSecurityEndpointNode endpoint,
        IServiceProvider? hostServices)
    {
        if (hostServices is null
            || endpoint.EndpointAuth.Roles.Count > 0
            || endpoint.EndpointAuth.Permissions.Count > 0
            || endpoint.EndpointAuth.Policies.Count == 0)
        {
            return false;
        }

        AuthorizationOptions? authOptions = hostServices.GetService<IOptions<AuthorizationOptions>>()?.Value;
        if (authOptions is null)
        {
            return false;
        }

        int resolvedCount = 0;
        foreach (string policyName in endpoint.EndpointAuth.Policies)
        {
            if (string.IsNullOrWhiteSpace(policyName))
            {
                continue;
            }

            AuthorizationPolicy? policy = authOptions.GetPolicy(policyName);
            if (policy is null)
            {
                return false;
            }

            resolvedCount++;
            foreach (IAuthorizationRequirement req in policy.Requirements)
            {
                if (req is DenyAnonymousAuthorizationRequirement
                    or RolesAuthorizationRequirement
                    or ClaimsAuthorizationRequirement
                    or NameAuthorizationRequirement)
                {
                    return false;
                }
            }
        }

        return resolvedCount > 0;
    }

    private static bool HasAnonymousOwnerBaseline(string endpointId, RunTrackingState runState)
    {
        foreach (OwnerBaselineCapture capture in runState.OwnerBaselines.Values)
        {
            if (string.Equals(capture.EndpointId, endpointId, StringComparison.OrdinalIgnoreCase)
                && capture.Envelope?.Persona == SecurityPersonaDescriptor.Anonymous
                && (int)capture.StatusCode is >= 200 and < 300)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Executes the deferred Runtime Role Matrix AFTER all OSS, Enterprise, business-logic, IAST,
    /// and deep-simulation phases have completed, guaranteeing zero state corruption for all earlier rules
    /// and full cross-rule corroboration/deduplication against <paramref name="priorFindings"/>.
    /// </summary>
    internal async Task<StatefulCrudAttackRunSummary?> ExecuteDeferredRuntimeRoleMatrixAsync(
        ISecurityTestHostContext hostContext,
        MApiSecurityGraph graph,
        IReadOnlyList<MSecurityFinding> priorFindings,
        CancellationToken cancellationToken = default)
    {
        if (!hostContext.Properties.TryGetValue(DeferredRoleMatrixStatePropertyKey, out object? rawState)
            || rawState is not DeferredRoleMatrixState deferredState)
        {
            return null;
        }

        hostContext.Properties.Remove(DeferredRoleMatrixStatePropertyKey);

        if (!deferredState.Config.EnableRuntimeRoleMatrix)
        {
            return null;
        }

        List<MSecurityFinding> matrixFindings = [];
        List<SecurityOracleVerificationRecord> matrixOracles = [];

        using HttpClient client = hostContext.CreateClient();
        int probesExecuted = await ExecuteRuntimeRoleMatrixWithStateAsync(
                client,
                hostContext.Services,
                graph,
                deferredState,
                priorFindings,
                matrixFindings,
                matrixOracles,
                cancellationToken)
            .ConfigureAwait(false);

        return new StatefulCrudAttackRunSummary(
            Findings: DeduplicateFindings(matrixFindings),
            PersonaProbesExecuted: probesExecuted,
            IastProbesExecuted: 0,
            OracleVerifications: matrixOracles.AsReadOnly());
    }

    private async Task<int> ExecuteRuntimeRoleMatrixWithStateAsync(
        HttpClient client,
        IServiceProvider hostServices,
        MApiSecurityGraph graph,
        DeferredRoleMatrixState state,
        IReadOnlyList<MSecurityFinding> priorFindings,
        List<MSecurityFinding> matrixFindingsOutput,
        List<SecurityOracleVerificationRecord> matrixOraclesOutput,
        CancellationToken cancellationToken)
    {
        // Register all endpoints that already have a confirmed MSEC102 finding from earlier phases.
        foreach (MSecurityFinding prior in priorFindings)
        {
            if (string.Equals(prior.RuleId, MSecurityRuleIds.MSEC102, StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(prior.EndpointId))
            {
                state.RunState.EmittedMsec102Endpoints.Add(prior.EndpointId);
            }
        }

        // Step 0: Harvest concrete entity IDs / names from AuthorizedOwner GET collection responses
        // so parameterized matrix cells (e.g. /{id}, /{name}) resolve real targets instead of 404/400,
        // and owner baselines are available for post-mutation owner-read-changed side-effect detection.
        Dictionary<string, Dictionary<string, List<string>>> harvestedMatrixParamsByResource =
            await HarvestOwnerListIdsForRoleMatrixAsync(
                    client,
                    hostServices,
                    graph,
                    state,
                    cancellationToken)
                .ConfigureAwait(false);

        // Order: (1) GET / non-destructive mutations, (2) destructive mutations LAST on disposable targets only,
        // (3) unified Read-vs-Read and Write-vs-Write sibling evaluation with cross-rule corroboration.
        int probes = 0;
        probes += await CollectRuntimeRoleMatrixCellsAsync(
                client,
                hostServices,
                graph,
                state.NonDestructiveEndpoints,
                state.SeededIds,
                harvestedMatrixParamsByResource,
                state.AuthAdapter,
                state.EffectiveProfile,
                state.Config,
                state.RunState,
                matrixFindingsOutput,
                matrixOraclesOutput,
                destructivePhase: false,
                cancellationToken)
            .ConfigureAwait(false);

        probes += await CollectRuntimeRoleMatrixCellsAsync(
                client,
                hostServices,
                graph,
                state.DestructiveEndpoints,
                state.SeededIds,
                harvestedMatrixParamsByResource,
                state.AuthAdapter,
                state.EffectiveProfile,
                state.Config,
                state.RunState,
                matrixFindingsOutput,
                matrixOraclesOutput,
                destructivePhase: true,
                cancellationToken)
            .ConfigureAwait(false);

        await EvaluateRuntimeRoleMatrixFindingsAsync(
                client,
                hostServices,
                graph,
                state.AuthAdapter,
                state.EffectiveProfile,
                state.Config,
                state.RunState,
                priorFindings,
                matrixFindingsOutput,
                matrixOraclesOutput,
                cancellationToken)
            .ConfigureAwait(false);

        return probes;
    }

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
        ILogger? logger = null)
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

    private static bool TryExtractJwtRoles(string rawToken, out HashSet<string> roles, ILogger? logger = null)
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
    /// with zero duplicate HTTP calls. Mutating cells never target protected owner/persona accounts, never replay
    /// owner payloads targeting protected accounts, and restore owner session health after every write.
    /// </summary>
    private async Task<int> CollectRuntimeRoleMatrixCellsAsync(
        HttpClient client,
        IServiceProvider hostServices,
        MApiSecurityGraph graph,
        IReadOnlyList<MApiSecurityEndpointNode> candidateEndpoints,
        Dictionary<string, string> seededIds,
        IReadOnlyDictionary<string, Dictionary<string, List<string>>> harvestedMatrixParamsByResource,
        ISecurityAuthAdapter authAdapter,
        SecurityAuditProfile effectiveProfile,
        EnterpriseSecurityAuditOptions cfg,
        RunTrackingState runState,
        List<MSecurityFinding> findings,
        List<SecurityOracleVerificationRecord> oraclesOutput,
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
                oraclesOutput.Add(new SecurityOracleVerificationRecord(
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

            bool isMutating = IsMutatingHttpMethod(endpoint.Transport.HttpMethod);

            // Never replay session-invalidating endpoints (logout/end-session/revoke) inside the matrix.
            if (isMutating && runState.SessionInvalidatingEndpoints.Contains(endpoint.EndpointId))
            {
                oraclesOutput.Add(new SecurityOracleVerificationRecord(
                    RuleId: MSecurityRuleIds.MSEC102,
                    Persona: "RuntimeRoleMatrix",
                    EndpointId: endpoint.EndpointId,
                    Outcome: "NotEvaluated",
                    StatusCode: 0,
                    Reason: "RoleMatrixSessionInvalidatingEndpoint",
                    Details: $"EndpointId={endpoint.EndpointId}; DetectionSource=RuntimeRoleMatrix"));
                continue;
            }

            bool alreadyCounted = runState.RoleMatrixProbedEndpoints.Contains(endpoint.EndpointId);
            if (!alreadyCounted && runState.RoleMatrixProbedEndpoints.Count >= maxEndpoints)
            {
                oraclesOutput.Add(new SecurityOracleVerificationRecord(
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

                (string? targetId, Dictionary<string, string>? harvestedRouteOverrides) =
                    EndpointPayloadSynthesizer.HasEntityRouteParameter(endpoint)
                        ? await ResolveSafeMatrixTargetIdAsync(
                                client,
                                hostServices,
                                graph,
                                endpoint,
                                seededIds,
                                harvestedMatrixParamsByResource,
                                authAdapter,
                                effectiveProfile,
                                cfg,
                                runState,
                                findings,
                                isMutating,
                                destructivePhase,
                                cancellationToken)
                            .ConfigureAwait(false)
                        : (null, null);

                if (isMutating && EndpointPayloadSynthesizer.HasEntityRouteParameter(endpoint))
                {
                    // Guard applies ONLY when targetId IS a protected persona ID (never when targetId is null/absent
                    // on non-destructive mutations — SendProbeAsync synthesizes/resolves the route param cleanly).
                    if (!string.IsNullOrWhiteSpace(targetId) && IsProtectedPersonaIdentifier(targetId, cfg, runState))
                    {
                        oraclesOutput.Add(new SecurityOracleVerificationRecord(
                            RuleId: MSecurityRuleIds.MSEC102,
                            Persona: persona.ToString(),
                            EndpointId: endpoint.EndpointId,
                            Outcome: "NotEvaluated",
                            StatusCode: 0,
                            Reason: "RoleMatrixProtectedPersonaTarget",
                            Details: $"TargetEntityId={targetId}; DetectionSource=RuntimeRoleMatrix"));
                        continue;
                    }

                    if (destructivePhase && string.IsNullOrWhiteSpace(targetId))
                    {
                        oraclesOutput.Add(new SecurityOracleVerificationRecord(
                            RuleId: MSecurityRuleIds.MSEC102,
                            Persona: persona.ToString(),
                            EndpointId: endpoint.EndpointId,
                            Outcome: "NotEvaluated",
                            StatusCode: 0,
                            Reason: "RoleMatrixNoDisposableDestructiveTarget",
                            Details: "TargetEntityId=<none>; DetectionSource=RuntimeRoleMatrix"));
                        continue;
                    }
                }

                // Guard mutating body payloads: NEVER replay an owner payload override or cached owner body
                // that embeds a protected persona/owner account ID (lock-user, renew-password, role/user mutation).
                bool bypassOwnerPayloadOverride = false;
                if (isMutating && CachedPayloadContainsProtectedPersonaId(endpoint.EndpointId, cfg, runState))
                {
                    if (destructivePhase)
                    {
                        oraclesOutput.Add(new SecurityOracleVerificationRecord(
                            RuleId: MSecurityRuleIds.MSEC102,
                            Persona: persona.ToString(),
                            EndpointId: endpoint.EndpointId,
                            Outcome: "NotEvaluated",
                            StatusCode: 0,
                            Reason: "RoleMatrixProtectedAccountMutation",
                            Details: $"EndpointId={endpoint.EndpointId}; CachedPayloadTargetsProtectedPersona=True; DetectionSource=RuntimeRoleMatrix"));
                        continue;
                    }

                    bypassOwnerPayloadOverride = true;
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

                IReadOnlyDictionary<string, string>? mergedParameterOverrides = MergeParameterOverrides(
                    harvestedRouteOverrides,
                    concurrencyQueryOverrides);

                PreProbeOwnershipSnapshot? preProbeSnapshot = null;
                if (isMutating && ownershipResolver.HasDiscoveredUserTables)
                {
                    preProbeSnapshot = await ownershipResolver
                        .CapturePreProbeSnapshotAsync(hostServices, cancellationToken)
                        .ConfigureAwait(false);
                }

                // Side-effect monitors (scoped strictly to mutating matrix probes):
                // 1) Content-root file writes (FileSystemWatcher).
                // 2) Read-only MemoryCache.Count drop observation — NEVER write scanner entries into the app's
                //    IMemoryCache (apps with SizeLimit configured will throw on entries without Size).
                using ContentRootFileWriteMonitor? fileMonitor = isMutating
                    ? ContentRootFileWriteMonitor.TryStart(hostServices, _logger)
                    : null;
                MemoryCache? concreteMemoryCache = isMutating
                    ? hostServices.GetService<IMemoryCache>() as MemoryCache
                    : null;
                int? cacheEntryCountBefore = concreteMemoryCache?.Count;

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
                        parameterOverrides: mergedParameterOverrides,
                        propertyOverrides: null,
                        cancellationToken: cancellationToken,
                        allowCacheSuccessfulOwnerBody: false,
                        bypassPayloadOverride: bypassOwnerPayloadOverride,
                        skipAutoOwnerBaselineCache: true)
                    .ConfigureAwait(false);

                bool cacheFlushed = concreteMemoryCache is not null
                    && cacheEntryCountBefore is > 0
                    && concreteMemoryCache.Count < cacheEntryCountBefore.Value;

                if (outcome.WasSkipped)
                {
                    continue;
                }

                executed++;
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

                    IReadOnlyList<string>? observedFileWrites = null;
                    bool ownerReadChanged = false;
                    string? ownerReadChangedEndpointId = null;

                    if (isMutating
                        && verdict.Accepted2xx
                        && outcome.Scope.ExecutedWriteSqlCommands.Count == 0)
                    {
                        if (fileMonitor is not null)
                        {
                            // Brief drain so OS ReadDirectoryChangesW callbacks settle before reading.
                            await Task.Delay(20, cancellationToken).ConfigureAwait(false);
                            observedFileWrites = fileMonitor.StopAndCollectRelativePaths();
                        }

                        bool alreadyHasSideEffect = (observedFileWrites is { Count: > 0 })
                            || cacheFlushed
                            || outcome.Scope.PublishedMessages.Count > 0
                            || outcome.Scope.ScheduledJobs.Count > 0;

                        if (!alreadyHasSideEffect)
                        {
                            (ownerReadChanged, ownerReadChangedEndpointId) = await CheckOwnerReadChangedAfterMutationAsync(
                                    client,
                                    hostServices,
                                    graph,
                                    endpoint,
                                    targetId,
                                    harvestedRouteOverrides,
                                    authAdapter,
                                    effectiveProfile,
                                    cfg,
                                    runState,
                                    cancellationToken)
                                .ConfigureAwait(false);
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
                        ResponseContentType: outcome.Response.Content.Headers.ContentType?.MediaType,
                        ObservedFileWrites: observedFileWrites,
                        CacheFlushed: cacheFlushed,
                        OwnerReadChangedAfterMutation: ownerReadChanged,
                        OwnerReadChangedEndpointId: ownerReadChangedEndpointId);
                }

                // Restore owner session after EVERY mutating matrix cell so one write cell cannot degrade later cells.
                if (isMutating)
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

    private async Task<(string? TargetId, Dictionary<string, string>? HarvestedRouteOverrides)> ResolveSafeMatrixTargetIdAsync(
        HttpClient client,
        IServiceProvider hostServices,
        MApiSecurityGraph graph,
        MApiSecurityEndpointNode endpoint,
        Dictionary<string, string> seededIds,
        IReadOnlyDictionary<string, Dictionary<string, List<string>>> harvestedMatrixParamsByResource,
        ISecurityAuthAdapter authAdapter,
        SecurityAuditProfile effectiveProfile,
        EnterpriseSecurityAuditOptions cfg,
        RunTrackingState runState,
        List<MSecurityFinding> findings,
        bool isMutating,
        bool destructivePhase,
        CancellationToken cancellationToken)
    {
        string? targetId = await ResolveTargetEntityIdAsync(
                endpoint,
                seededIds,
                runState,
                hostServices,
                cfg,
                cancellationToken)
            .ConfigureAwait(false);

        Dictionary<string, string>? harvestedOverrides = null;
        string resourceKey = ResolveCanonicalRouteResourceGroupKey(endpoint);
        if (harvestedMatrixParamsByResource.TryGetValue(resourceKey, out Dictionary<string, List<string>>? harvestedByProp)
            && harvestedByProp.Count > 0)
        {
            List<string> routeParams = ExtractEntityRouteParameterNames(endpoint.Transport.RouteTemplate);
            foreach (string paramName in routeParams)
            {
                string? harvestedVal = TrySelectHarvestedParamValue(harvestedByProp, paramName, cfg, runState);
                if (!string.IsNullOrWhiteSpace(harvestedVal))
                {
                    harvestedOverrides ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    harvestedOverrides[paramName] = harvestedVal;
                    if (string.IsNullOrWhiteSpace(targetId) || SyntheticPlaceholderEntityIds.Contains(targetId))
                    {
                        targetId = harvestedVal;
                    }
                }
            }
        }

        if (isMutating && !string.IsNullOrWhiteSpace(targetId) && IsProtectedPersonaIdentifier(targetId, cfg, runState))
        {
            // Never pass a protected persona ID (owner/victim/attacker account) to a mutating matrix cell.
            string resourceBase = EndpointPayloadSynthesizer.NormalizeResourceBasePath(endpoint.Transport.RouteTemplate);
            if (runState.DisposableTargetEntityIds.TryGetValue(resourceBase, out string? disposableId)
                && !string.IsNullOrWhiteSpace(disposableId)
                && !IsProtectedPersonaIdentifier(disposableId, cfg, runState))
            {
                targetId = disposableId;
            }
            else
            {
                targetId = null;
            }
        }

        if (destructivePhase && !string.IsNullOrWhiteSpace(targetId))
        {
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

        return (targetId, harvestedOverrides);
    }

    private static bool IsProtectedPersonaIdentifier(
        string? candidateId,
        EnterpriseSecurityAuditOptions cfg,
        RunTrackingState runState)
    {
        if (string.IsNullOrWhiteSpace(candidateId))
        {
            return false;
        }

        string trimmed = candidateId.Trim();
        if (runState.ProtectedPersonaIds.Contains(trimmed))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(cfg.UserAId)
            && string.Equals(trimmed, cfg.UserAId.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(runState.ActiveOwnerEnvelope?.SubjectUserId)
            && string.Equals(trimmed, runState.ActiveOwnerEnvelope.SubjectUserId.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    private static bool CachedPayloadContainsProtectedPersonaId(
        string endpointId,
        EnterpriseSecurityAuditOptions cfg,
        RunTrackingState runState)
    {
        string? payload = null;
        if (runState.OwnerBaselinePayloadOverrides.TryGetValue(endpointId, out string? overrideJson)
            && !string.IsNullOrWhiteSpace(overrideJson))
        {
            payload = overrideJson;
        }
        else if (runState.SuccessfulOwnerBodiesByEndpoint.TryGetValue(endpointId, out string? ownerBodyJson)
            && !string.IsNullOrWhiteSpace(ownerBodyJson))
        {
            payload = ownerBodyJson;
        }

        if (string.IsNullOrWhiteSpace(payload))
        {
            return false;
        }

        HashSet<string> protectedTokens = new(runState.ProtectedPersonaIds, StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(cfg.UserAId))
        {
            protectedTokens.Add(cfg.UserAId.Trim());
        }

        if (!string.IsNullOrWhiteSpace(runState.ActiveOwnerEnvelope?.SubjectUserId))
        {
            protectedTokens.Add(runState.ActiveOwnerEnvelope.SubjectUserId.Trim());
        }

        foreach (string token in protectedTokens)
        {
            // Only match non-trivial identifiers (length >= 3 or GUID/UUID) to avoid false matches on small ints like "1".
            if (token.Length >= 3 && payload.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Evaluates all collected Runtime Role Matrix cells independently per persona and per sibling group
    /// (controller primary, canonical route-group prefix fallback; Read vs Read, Write vs Write; both requiring
    /// <c>&gt;= 2</c> refusing same-verb siblings AND <c>&gt;= 2/3</c> of evaluated same-verb siblings) and emits
    /// <c>MSEC102</c> findings tagged with <c>DetectionSource=RuntimeRoleMatrix</c> and <c>RefusingSiblings=[...]</c>,
    /// while suppressing duplicates on endpoints already proven by a stronger rule (<c>Corroborates=MSEC103</c>).
    /// </summary>
    private async Task EvaluateRuntimeRoleMatrixFindingsAsync(
        HttpClient client,
        IServiceProvider hostServices,
        MApiSecurityGraph graph,
        ISecurityAuthAdapter authAdapter,
        SecurityAuditProfile effectiveProfile,
        EnterpriseSecurityAuditOptions cfg,
        RunTrackingState runState,
        IReadOnlyList<MSecurityFinding> priorFindings,
        List<MSecurityFinding> findingsOutput,
        List<SecurityOracleVerificationRecord> oraclesOutput,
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

            // Step 1: Classify every cell into Read/Write Refusing vs Accepting and record non-evaluated/refused outcomes.
            List<(CachedRoleMatrixCell Cell, bool IsRefusal)> classifiedReads = [];
            List<(CachedRoleMatrixCell Cell, bool IsRefusal)> classifiedWrites = [];

            foreach (CachedRoleMatrixCell cell in personaCells)
            {
                cancellationToken.ThrowIfCancellationRequested();

                bool isRead = IsReadOnlyHttpMethod(cell.Endpoint.Transport.HttpMethod);
                bool isWrite = IsMutatingHttpMethod(cell.Endpoint.Transport.HttpMethod);
                if (!isRead && !isWrite)
                {
                    continue;
                }

                string initialGroupKey = ResolveRoleMatrixSiblingGroupKey(cell.Endpoint);

                if (EndpointPayloadSynthesizer.IsPublicEndpoint(cell.Endpoint)
                    || runState.AnonymousAccepted2xxEndpoints.Contains(cell.Endpoint.EndpointId))
                {
                    oraclesOutput.Add(new SecurityOracleVerificationRecord(
                        RuleId: MSecurityRuleIds.MSEC102,
                        Persona: persona.ToString(),
                        EndpointId: cell.Endpoint.EndpointId,
                        Outcome: "NotEvaluated",
                        StatusCode: (int)cell.StatusCode,
                        Reason: "PublicEndpointAcceptsAnonymous",
                        Details: $"GroupKey={initialGroupKey}; DetectionSource=RuntimeRoleMatrix"));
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
                        oraclesOutput.Add(new SecurityOracleVerificationRecord(
                            RuleId: MSecurityRuleIds.MSEC102,
                            Persona: persona.ToString(),
                            EndpointId: cell.Endpoint.EndpointId,
                            Outcome: "NotEvaluated",
                            StatusCode: (int)cell.StatusCode,
                            Reason: "OwnerSessionInvalidatedUnrecovered",
                            Details: $"GroupKey={initialGroupKey}; VerbClass={(isRead ? "Read" : "Write")}; Status={(int)cell.StatusCode}; DetectionSource=RuntimeRoleMatrix"));
                        continue;
                    }

                    if (isRead)
                    {
                        classifiedReads.Add((cell, IsRefusal: true));
                    }
                    else
                    {
                        classifiedWrites.Add((cell, IsRefusal: true));
                    }

                    // Oracle honesty invariant (Wave 23 I1a/I1.5 & Y6): never emit Outcome="Pass" for a 401/403
                    // without a confirmed 2xx AuthorizedOwner baseline on the same endpoint.
                    bool hasConfirmed2xxOwner = TryHasConfirmed2xxOwnerBaseline(cell.Endpoint.EndpointId, runState);
                    oraclesOutput.Add(new SecurityOracleVerificationRecord(
                        RuleId: MSecurityRuleIds.MSEC102,
                        Persona: persona.ToString(),
                        EndpointId: cell.Endpoint.EndpointId,
                        Outcome: hasConfirmed2xxOwner ? "Pass" : "NotEvaluated",
                        StatusCode: (int)cell.StatusCode,
                        Reason: hasConfirmed2xxOwner ? "RoleMatrixRefused" : "RoleMatrixRefusedUnconfirmedOwner",
                        Details: $"GroupKey={initialGroupKey}; VerbClass={(isRead ? "Read" : "Write")}; Status={(int)cell.StatusCode}; ConfirmedOwner2xx={hasConfirmed2xxOwner}; DetectionSource=RuntimeRoleMatrix"));
                    continue;
                }

                if (cell.Accepted2xx)
                {
                    if (TryDetectStructuredErrorEnvelope(cell.ResponseBody, out string? envErrSummary, _logger))
                    {
                        oraclesOutput.Add(new SecurityOracleVerificationRecord(
                            RuleId: MSecurityRuleIds.MSEC102,
                            Persona: persona.ToString(),
                            EndpointId: cell.Endpoint.EndpointId,
                            Outcome: "NotEvaluated",
                            StatusCode: (int)cell.StatusCode,
                            Reason: "RoleMatrixStructuredErrorEnvelope",
                            Details: $"GroupKey={initialGroupKey}; EnvelopeError={envErrSummary ?? "false"}; DetectionSource=RuntimeRoleMatrix"));
                        continue;
                    }

                    if (isRead)
                    {
                        classifiedReads.Add((cell, IsRefusal: false));
                    }
                    else
                    {
                        classifiedWrites.Add((cell, IsRefusal: false));
                    }
                }
                else
                {
                    oraclesOutput.Add(new SecurityOracleVerificationRecord(
                        RuleId: MSecurityRuleIds.MSEC102,
                        Persona: persona.ToString(),
                        EndpointId: cell.Endpoint.EndpointId,
                        Outcome: "NotEvaluated",
                        StatusCode: (int)cell.StatusCode,
                        Reason: $"RoleMatrixNonAuthStatus:{(int)cell.StatusCode}",
                        Details: $"GroupKey={initialGroupKey}; VerbClass={(isRead ? "Read" : "Write")}; Status={(int)cell.StatusCode}; DetectionSource=RuntimeRoleMatrix"));
                }
            }

            // Step 2: Build adaptive sibling groups per verb class:
            // Keep concrete controller groups with >= 3 evaluated same-verb cells;
            // merge smaller controller groups (< 3, e.g. vertical-slice / one-action-per-controller)
            // into their canonical route-resource prefix group (and feature sub-namespace if still < 3).
            Dictionary<string, (List<CachedRoleMatrixCell> Refusing, List<CachedRoleMatrixCell> Accepting)> readGroups =
                BuildAdaptiveRoleMatrixVerbGroups(classifiedReads);
            Dictionary<string, (List<CachedRoleMatrixCell> Refusing, List<CachedRoleMatrixCell> Accepting)> writeGroups =
                BuildAdaptiveRoleMatrixVerbGroups(classifiedWrites);

            HashSet<string>? expandedCallerTokens = null;
            string? resolvedCallerUserId = null;

            // -----------------------------------------------------------------
            // Read Rule:
            // >= 2 refusing GET siblings AND >= 2/3 of evaluated GET siblings;
            // accepted GET is NOT caller-scoped AND carries substantive non-empty data
            // differing from caller's own data. Severity: High (Medium if aggregate counts only).
            // -----------------------------------------------------------------
            foreach ((string groupKey, (List<CachedRoleMatrixCell> refusingReads, List<CachedRoleMatrixCell> acceptingReads))
                in readGroups.OrderBy(static kv => kv.Key, StringComparer.OrdinalIgnoreCase))
            {
                cancellationToken.ThrowIfCancellationRequested();
                int evaluatedReadCount = refusingReads.Count + acceptingReads.Count;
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
                            oraclesOutput.Add(new SecurityOracleVerificationRecord(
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
                            oraclesOutput.Add(new SecurityOracleVerificationRecord(
                                RuleId: MSecurityRuleIds.MSEC102,
                                Persona: persona.ToString(),
                                EndpointId: cell.Endpoint.EndpointId,
                                Outcome: "NotEvaluated",
                                StatusCode: (int)cell.StatusCode,
                                Reason: "RoleMatrixEmptyReadResponse",
                                Details: $"GroupKey={groupKey}; RefusingSiblings=[{refusingReadList}]; DetectionSource=RuntimeRoleMatrix"));
                            continue;
                        }

                        // Class B Rule 1: Current-user self-service routes (/current, /me, /self) are never matrix outliers.
                        if (IsCurrentUserSelfServiceRoute(cell.Endpoint))
                        {
                            oraclesOutput.Add(new SecurityOracleVerificationRecord(
                                RuleId: MSecurityRuleIds.MSEC102,
                                Persona: persona.ToString(),
                                EndpointId: cell.Endpoint.EndpointId,
                                Outcome: "NotEvaluated",
                                StatusCode: (int)cell.StatusCode,
                                Reason: "CallerOwnSelfService",
                                Details: $"GroupKey={groupKey}; RefusingSiblings=[{refusingReadList}]; SelfServiceReason=CurrentUserRoute; DetectionSource=RuntimeRoleMatrix"));
                            continue;
                        }

                        // Must NOT be caller-scoped in SQL.
                        if (IsReadCellCallerScopedBySql(ownershipResolver, cell.Scope, resolvedCallerUserId, expandedCallerTokens))
                        {
                            oraclesOutput.Add(new SecurityOracleVerificationRecord(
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
                            oraclesOutput.Add(new SecurityOracleVerificationRecord(
                                RuleId: MSecurityRuleIds.MSEC102,
                                Persona: persona.ToString(),
                                EndpointId: cell.Endpoint.EndpointId,
                                Outcome: "NotEvaluated",
                                StatusCode: (int)cell.StatusCode,
                                Reason: "RoleMatrixCallerOwnReadData",
                                Details: $"GroupKey={groupKey}; RefusingSiblings=[{refusingReadList}]; DetectionSource=RuntimeRoleMatrix"));
                            continue;
                        }

                        bool isAggregateCountsOnly = IsAggregateCountsOnlyRead(cell.Scope, cell.ResponseBody, _logger);
                        // Class B Rule 2 (Conservative High): a Runtime Role Matrix read outlier is High ONLY when
                        // we have positive proof that it returned non-caller user/RBAC data (unfiltered SELECT on a
                        // user-owned/RBAC table or victim-distinctive identity values in body); shared/catalog/tree
                        // reads without proven non-caller user data stay Medium.
                        bool hasNonCallerUserReadProof = !isAggregateCountsOnly
                            && HasProvenNonCallerReadData(
                                ownershipResolver,
                                cell.Scope,
                                cell.ResponseBody,
                                ownerBaseline?.ResponseBody,
                                expandedCallerTokens,
                                cfg,
                                runState);
                        MSecuritySeverity readSeverity = hasNonCallerUserReadProof
                            ? MSecuritySeverity.High
                            : MSecuritySeverity.Medium;

                        // Cross-rule duplicate suppression: if a stronger/equal rule (e.g. MSEC103 BOLA or MSEC202)
                        // already proves this endpoint, report the stronger rule once and record Corroborates=<RuleId>.
                        MSecurityFinding? strongerPrior = TryFindStrongerOrEqualPriorAuthFinding(
                            cell.Endpoint.EndpointId,
                            readSeverity,
                            priorFindings,
                            findingsOutput);
                        if (strongerPrior is not null)
                        {
                            AnnotateStrongerFindingWithRoleMatrixCorroboration(strongerPrior);
                            oraclesOutput.Add(new SecurityOracleVerificationRecord(
                                RuleId: MSecurityRuleIds.MSEC102,
                                Persona: persona.ToString(),
                                EndpointId: cell.Endpoint.EndpointId,
                                Outcome: "NotEvaluated",
                                StatusCode: (int)cell.StatusCode,
                                Reason: $"Corroborates={strongerPrior.RuleId}",
                                Details: $"Corroborates={strongerPrior.RuleId}; GroupKey={groupKey}; VerbClass=Read; EvaluatedSiblings={evaluatedReadCount}; RefusingCount={refusingReads.Count}; RefusingSiblings=[{refusingReadList}]; DetectionSource=RuntimeRoleMatrix"));
                            continue;
                        }

                        // GAP 112-3: Always include the persona's granted roles/permissions & sent token claims in
                        // MSEC102 evidence, and suppress BFLA when the persona explicitly holds the required right.
                        PersonaGrantedRights readRights = await ResolvePersonaGrantedRightsAsync(
                                cell.Envelope,
                                hostServices,
                                runState,
                                _logger,
                                cancellationToken).ConfigureAwait(false);
                        string readRightsEvidence = FormatPersonaGrantedRightsEvidence(cell.Endpoint, readRights);
                        if (DoesPersonaHoldRequiredEndpointRight(cell.Endpoint, readRights, runState, persona, out string readMatchedRight))
                        {
                            oraclesOutput.Add(new SecurityOracleVerificationRecord(
                                RuleId: MSecurityRuleIds.MSEC102,
                                Persona: persona.ToString(),
                                EndpointId: cell.Endpoint.EndpointId,
                                Outcome: "NotEvaluated",
                                StatusCode: (int)cell.StatusCode,
                                Reason: "PersonaHoldsRequiredRight",
                                Details: $"MatchedGrantedRight={readMatchedRight}; {readRightsEvidence}; GroupKey={groupKey}; VerbClass=Read; DetectionSource=RuntimeRoleMatrix"));
                            continue;
                        }

                        // Wave 3.3 (5b): A Runtime Role Matrix read outlier MUST NOT fire when the accepting read is
                        // guarded by an inline object-level ACL check (e.g. per-object View permission list or
                        // IAuthorizationService resource authorization) that the persona legitimately passed.
                        if (!HasDeclaredStaticEndpointRights(cell.Endpoint)
                            && TryDetectInlineObjectLevelAclGuard(cell.Endpoint, cell.Scope, _logger, out string aclEvidence))
                        {
                            oraclesOutput.Add(new SecurityOracleVerificationRecord(
                                RuleId: MSecurityRuleIds.MSEC102,
                                Persona: persona.ToString(),
                                EndpointId: cell.Endpoint.EndpointId,
                                Outcome: "NotEvaluated",
                                StatusCode: (int)cell.StatusCode,
                                Reason: "ObjectLevelAclPassed",
                                Details: $"AclEvidence={aclEvidence}; {readRightsEvidence}; GroupKey={groupKey}; VerbClass=Read; RefusingSiblings=[{refusingReadList}]; DetectionSource=RuntimeRoleMatrix"));
                            continue;
                        }

                        // Wave 3.3 (5b): Role-matrix outlier requires the refusing siblings to share a common right;
                        // when refusing siblings declare mutually divergent per-action rights (e.g. List vs Export/Edit)
                        // with no shared right in common, the read cannot be proven to be missing a shared sibling gate.
                        if (TryDetectDivergentRefusingSiblingRights(refusingReads, out string siblingDivergence))
                        {
                            oraclesOutput.Add(new SecurityOracleVerificationRecord(
                                RuleId: MSecurityRuleIds.MSEC102,
                                Persona: persona.ToString(),
                                EndpointId: cell.Endpoint.EndpointId,
                                Outcome: "NotEvaluated",
                                StatusCode: (int)cell.StatusCode,
                                Reason: "SiblingRightsDiverge",
                                Details: $"SiblingRightsDivergence={siblingDivergence}; {readRightsEvidence}; GroupKey={groupKey}; VerbClass=Read; RefusingSiblings=[{refusingReadList}]; DetectionSource=RuntimeRoleMatrix"));
                            continue;
                        }

                        string dbObs = FormatEvidenceWithDbObservation(cell.DiagnosticEvidence, cell.Scope, cell.Endpoint);
                        string payloadClassSegment = isAggregateCountsOnly ? "; ReadPayloadClass=AggregateCountsOnly" : string.Empty;
                        string evidence =
                            $"DetectionSource=RuntimeRoleMatrix; GroupKey={groupKey}; VerbClass=Read; Persona={persona}; " +
                            $"Status={(int)cell.StatusCode}; EvaluatedSiblings={evaluatedReadCount}; RefusingCount={refusingReads.Count}; " +
                            $"RefusingSiblings=[{refusingReadList}]{payloadClassSegment}; {readRightsEvidence}; {dbObs}";
                        if (!string.IsNullOrWhiteSpace(cell.AppliedHeaders))
                        {
                            evidence = $"{evidence}; AppliedHeaders={cell.AppliedHeaders}";
                        }

                        findingsOutput.Add(new MSecurityFinding
                        {
                            RuleId = MSecurityRuleIds.MSEC102,
                            Severity = readSeverity,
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
                        oraclesOutput.Add(new SecurityOracleVerificationRecord(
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
                        oraclesOutput.Add(new SecurityOracleVerificationRecord(
                            RuleId: MSecurityRuleIds.MSEC102,
                            Persona: persona.ToString(),
                            EndpointId: cell.Endpoint.EndpointId,
                            Outcome: "NotEvaluated",
                            StatusCode: (int)cell.StatusCode,
                            Reason: "RoleMatrixReadThresholdNotMet",
                            Details: $"GroupKey={groupKey}; EvaluatedReads={evaluatedReadCount}; RefusingReads={refusingReads.Count}; DetectionSource=RuntimeRoleMatrix"));
                    }
                }
            }

            // -----------------------------------------------------------------
            // Stricter Write Rule (mirrors Read Rule):
            // >= 2 refusing mutating siblings AND >= 2/3 of evaluated mutating siblings;
            // excludes Anonymous-2xx and CallerOwnSelfService writes.
            // Confirmed substantive DB write: Critical for RBAC/OtherUserOwnedRow, High for system/tree/peer write;
            // 2xx with NO observable DB write: Medium.
            // -----------------------------------------------------------------
            foreach ((string groupKey, (List<CachedRoleMatrixCell> refusingWrites, List<CachedRoleMatrixCell> acceptingWrites))
                in writeGroups.OrderBy(static kv => kv.Key, StringComparer.OrdinalIgnoreCase))
            {
                cancellationToken.ThrowIfCancellationRequested();
                int evaluatedWriteCount = refusingWrites.Count + acceptingWrites.Count;
                bool writeOutlierThresholdMet = refusingWrites.Count >= 2
                    && evaluatedWriteCount > 0
                    && refusingWrites.Count * 3 >= evaluatedWriteCount * 2;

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

                    string refusingWriteList = FormatRefusingSiblingsList(refusingWrites);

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

                            bool hasRbacOrOtherUserWrite = writeSummary.Statements.Any(static s =>
                                s.Classification is WriteStatementOwnershipClassification.RbacOrPrivilegeEscalation
                                    or WriteStatementOwnershipClassification.OtherUserOwnedRow);
                            bool hasEfProvenUnownedOrSystemWrite = writeSummary.Statements.Any(static s =>
                                s.Classification == WriteStatementOwnershipClassification.UnownedOrSystemTable);

                            // Class B Rule 1: Recognize caller-own self-service writes via EF ownership summary,
                            // current-user route (/current, /me, /self), OR (for unmapped/non-EF tables where EF
                            // IModel cannot classify ownership) SQL write statements whose parameters reference
                            // only the caller's own identity tokens.
                            if (writeSummary.AllWritesAreCallerOwnSelfService
                                || (!hasRbacOrOtherUserWrite && IsCurrentUserSelfServiceRoute(cell.Endpoint))
                                || (!hasRbacOrOtherUserWrite
                                    && !hasEfProvenUnownedOrSystemWrite
                                    && AllObservedSqlWritesReferenceCallerOnly(
                                        cell.Scope,
                                        resolvedCallerUserId,
                                        expandedCallerTokens,
                                        cfg,
                                        runState)))
                            {
                                oraclesOutput.Add(new SecurityOracleVerificationRecord(
                                    RuleId: MSecurityRuleIds.MSEC102,
                                    Persona: persona.ToString(),
                                    EndpointId: cell.Endpoint.EndpointId,
                                    Outcome: "NotEvaluated",
                                    StatusCode: (int)cell.StatusCode,
                                    Reason: "CallerOwnSelfService",
                                    Details: $"GroupKey={groupKey}; RefusingSiblings=[{refusingWriteList}]; SelfServiceWrites={Math.Max(writeSummary.CallerOwnSelfServiceWrites, localSubstantiveWrites)}; DetectionSource=RuntimeRoleMatrix"));
                                continue;
                            }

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
                            if (IsCurrentUserSelfServiceRoute(cell.Endpoint))
                            {
                                oraclesOutput.Add(new SecurityOracleVerificationRecord(
                                    RuleId: MSecurityRuleIds.MSEC102,
                                    Persona: persona.ToString(),
                                    EndpointId: cell.Endpoint.EndpointId,
                                    Outcome: "NotEvaluated",
                                    StatusCode: (int)cell.StatusCode,
                                    Reason: "CallerOwnSelfService",
                                    Details: $"GroupKey={groupKey}; RefusingSiblings=[{refusingWriteList}]; SelfServiceReason=CurrentUserRoute; DetectionSource=RuntimeRoleMatrix"));
                                continue;
                            }

                            severity = MSecuritySeverity.High;
                            writeProofSegment = $"LocalDbWrites=0; PeerSqlWrites={peerSqlWrites}; WriteClassification=PeerServiceWrite";
                        }
                        else
                        {
                            // Class B Rule 1: Current-user self-service routes (/current, /me, /self) with 0 DB writes
                            // (e.g. DELETE /user/current/avatar) are never matrix outliers.
                            if (IsCurrentUserSelfServiceRoute(cell.Endpoint))
                            {
                                oraclesOutput.Add(new SecurityOracleVerificationRecord(
                                    RuleId: MSecurityRuleIds.MSEC102,
                                    Persona: persona.ToString(),
                                    EndpointId: cell.Endpoint.EndpointId,
                                    Outcome: "NotEvaluated",
                                    StatusCode: (int)cell.StatusCode,
                                    Reason: "CallerOwnSelfService",
                                    Details: $"GroupKey={groupKey}; RefusingSiblings=[{refusingWriteList}]; SelfServiceReason=CurrentUserRoute; DetectionSource=RuntimeRoleMatrix"));
                                continue;
                            }

                            // If a POST query endpoint executed zero DB writes AND only caller-scoped SELECTs, stay silent.
                            if (IsReadCellCallerScopedBySql(ownershipResolver, cell.Scope, resolvedCallerUserId, expandedCallerTokens))
                            {
                                oraclesOutput.Add(new SecurityOracleVerificationRecord(
                                    RuleId: MSecurityRuleIds.MSEC102,
                                    Persona: persona.ToString(),
                                    EndpointId: cell.Endpoint.EndpointId,
                                    Outcome: "NotEvaluated",
                                    StatusCode: (int)cell.StatusCode,
                                    Reason: "RoleMatrixCallerScopedReadViaPost",
                                    Details: $"GroupKey={groupKey}; RefusingSiblings=[{refusingWriteList}]; DetectionSource=RuntimeRoleMatrix"));
                                continue;
                            }

                            // Class B Rule 2 (Conservative High): Matrix write outliers are High ONLY with a confirmed
                            // DB write to a row that is not the caller's. Non-DB side effects (file write, cache flush,
                            // message/job, owner read diff) are recorded in Evidence for forensics at Medium severity.
                            severity = MSecuritySeverity.Medium;
                            if (cell.ObservedFileWrites is { Count: > 0 })
                            {
                                string files = string.Join(",", cell.ObservedFileWrites.Take(5));
                                writeProofSegment = $"LocalDbWrites=0; PeerSqlWrites=0; ObservedFileWrites=[{files}]; WriteClassification=FileSystemWrite";
                            }
                            else if (cell.CacheFlushed
                                || cell.Scope.PublishedMessages.Count > 0
                                || cell.Scope.ScheduledJobs.Count > 0)
                            {
                                writeProofSegment =
                                    $"LocalDbWrites=0; PeerSqlWrites=0; CacheFlushed={cell.CacheFlushed}; PublishedMessages={cell.Scope.PublishedMessages.Count}; ScheduledJobs={cell.Scope.ScheduledJobs.Count}; WriteClassification=CacheOrEventSideEffect";
                            }
                            else if (cell.OwnerReadChangedAfterMutation)
                            {
                                writeProofSegment =
                                    $"LocalDbWrites=0; PeerSqlWrites=0; OwnerReadChangedAfterMutation=True; CompanionReadEndpoint={cell.OwnerReadChangedEndpointId ?? "unknown"}; WriteClassification=OwnerReadStateChanged";
                            }
                            else
                            {
                                writeProofSegment = "LocalDbWrites=0; PeerSqlWrites=0; WriteClassification=NoObservableDbWrite";
                            }
                        }

                        // Cross-rule duplicate suppression: if a stronger/equal rule (e.g. MSEC103 BOLA or MSEC202)
                        // already proves this endpoint, report the stronger rule once and record Corroborates=<RuleId>.
                        MSecurityFinding? strongerPrior = TryFindStrongerOrEqualPriorAuthFinding(
                            cell.Endpoint.EndpointId,
                            severity,
                            priorFindings,
                            findingsOutput);
                        if (strongerPrior is not null)
                        {
                            AnnotateStrongerFindingWithRoleMatrixCorroboration(strongerPrior);
                            oraclesOutput.Add(new SecurityOracleVerificationRecord(
                                RuleId: MSecurityRuleIds.MSEC102,
                                Persona: persona.ToString(),
                                EndpointId: cell.Endpoint.EndpointId,
                                Outcome: "NotEvaluated",
                                StatusCode: (int)cell.StatusCode,
                                Reason: $"Corroborates={strongerPrior.RuleId}",
                                Details: $"Corroborates={strongerPrior.RuleId}; GroupKey={groupKey}; VerbClass=Write; EvaluatedSiblings={evaluatedWriteCount}; RefusingCount={refusingWrites.Count}; RefusingSiblings=[{refusingWriteList}]; {writeProofSegment}; DetectionSource=RuntimeRoleMatrix"));
                            continue;
                        }

                        // GAP 112-3: Always include the persona's granted roles/permissions & sent token claims in
                        // MSEC102 evidence, and suppress BFLA when the persona explicitly holds the required right.
                        PersonaGrantedRights writeRights = await ResolvePersonaGrantedRightsAsync(
                                cell.Envelope,
                                hostServices,
                                runState,
                                _logger,
                                cancellationToken).ConfigureAwait(false);
                        string writeRightsEvidence = FormatPersonaGrantedRightsEvidence(cell.Endpoint, writeRights);
                        if (DoesPersonaHoldRequiredEndpointRight(cell.Endpoint, writeRights, runState, persona, out string writeMatchedRight))
                        {
                            oraclesOutput.Add(new SecurityOracleVerificationRecord(
                                RuleId: MSecurityRuleIds.MSEC102,
                                Persona: persona.ToString(),
                                EndpointId: cell.Endpoint.EndpointId,
                                Outcome: "NotEvaluated",
                                StatusCode: (int)cell.StatusCode,
                                Reason: "PersonaHoldsRequiredRight",
                                Details: $"MatchedGrantedRight={writeMatchedRight}; {writeRightsEvidence}; GroupKey={groupKey}; VerbClass=Write; DetectionSource=RuntimeRoleMatrix"));
                            continue;
                        }

                        string dbObs = FormatEvidenceWithDbObservation(cell.DiagnosticEvidence, cell.Scope, cell.Endpoint);
                        string evidence =
                            $"DetectionSource=RuntimeRoleMatrix; GroupKey={groupKey}; VerbClass=Write; TriggerBasis=MutatingSiblings; " +
                            $"Persona={persona}; Status={(int)cell.StatusCode}; EvaluatedSiblings={evaluatedWriteCount}; " +
                            $"RefusingCount={refusingWrites.Count}; RefusingSiblings=[{refusingWriteList}]; {writeProofSegment}; {writeRightsEvidence}; {dbObs}";
                        if (!string.IsNullOrWhiteSpace(cell.AppliedHeaders))
                        {
                            evidence = $"{evidence}; AppliedHeaders={cell.AppliedHeaders}";
                        }

                        findingsOutput.Add(new MSecurityFinding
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
                                $"while {refusingWrites.Count}/{evaluatedWriteCount} same-verb siblings in '{groupKey}' refused access.",
                            Evidence = evidence,
                            IsRuntimeFinding = true
                        });
                        runState.EmittedMsec102Endpoints.Add(cell.Endpoint.EndpointId);
                        oraclesOutput.Add(new SecurityOracleVerificationRecord(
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
                        oraclesOutput.Add(new SecurityOracleVerificationRecord(
                            RuleId: MSecurityRuleIds.MSEC102,
                            Persona: persona.ToString(),
                            EndpointId: cell.Endpoint.EndpointId,
                            Outcome: "NotEvaluated",
                            StatusCode: (int)cell.StatusCode,
                            Reason: "RoleMatrixWriteThresholdNotMet",
                            Details: $"GroupKey={groupKey}; EvaluatedWrites={evaluatedWriteCount}; RefusingWrites={refusingWrites.Count}; DetectionSource=RuntimeRoleMatrix"));
                    }
                }
            }
        }
    }

    /// <summary>
    /// Groups evaluated role-matrix cells strictly by parent route (template up to the last segment, e.g.
    /// <c>/api/v1/workspaces</c> stays separate from <c>/api/v1/workspaces/{id}/versions/{versionId}/approve</c>):
    /// <list type="number">
    /// <item>Primary: group by <see cref="ResolveCanonicalParentRouteGroupKey"/>. Parent-route groups with
    /// <c>&gt;= 3</c> evaluated same-verb siblings are evaluated directly with no coarsening.</item>
    /// <item>Coarser fallback: ONLY for parent-route groups with <c>&lt; 3</c> evaluated same-verb siblings, fall back
    /// to the next coarser group (<c>ctrl:</c>, <c>route:</c>, <c>ns:</c>) ONLY when that coarser group has
    /// <c>&gt;= 5</c> evaluated same-verb siblings (preventing 2 deep supervisor actions from deciding a 3-cell group).</item>
    /// <item>Whole-API base fallback: if still ungrouped, fall back to <c>api-base:</c> ONLY when
    /// <c>&gt;= 5</c> refusing AND <c>&gt;= 80%</c> refusing.</item>
    /// </list>
    /// </summary>
    private static Dictionary<string, (List<CachedRoleMatrixCell> Refusing, List<CachedRoleMatrixCell> Accepting)>
        BuildAdaptiveRoleMatrixVerbGroups(List<(CachedRoleMatrixCell Cell, bool IsRefusal)> classifiedCells)
    {
        Dictionary<string, List<(CachedRoleMatrixCell Cell, bool IsRefusal)>> parentRouteGroups = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, List<(CachedRoleMatrixCell Cell, bool IsRefusal)>> byController = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, List<(CachedRoleMatrixCell Cell, bool IsRefusal)>> byRouteResource = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, List<(CachedRoleMatrixCell Cell, bool IsRefusal)>> byFeatureNs = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, List<(CachedRoleMatrixCell Cell, bool IsRefusal)>> byApiBase = new(StringComparer.OrdinalIgnoreCase);

        static void AddToBucket(
            Dictionary<string, List<(CachedRoleMatrixCell Cell, bool IsRefusal)>> map,
            string? key,
            (CachedRoleMatrixCell Cell, bool IsRefusal) item)
        {
            if (string.IsNullOrWhiteSpace(key))
            {
                return;
            }

            if (!map.TryGetValue(key, out List<(CachedRoleMatrixCell, bool)>? list))
            {
                list = [];
                map[key] = list;
            }

            list.Add(item);
        }

        foreach ((CachedRoleMatrixCell Cell, bool IsRefusal) item in classifiedCells)
        {
            MApiSecurityEndpointNode ep = item.Cell.Endpoint;
            AddToBucket(parentRouteGroups, ResolveCanonicalParentRouteGroupKey(ep), item);

            string ctrlKey = ResolveRoleMatrixSiblingGroupKey(ep);
            if (ctrlKey.StartsWith("ctrl:", StringComparison.OrdinalIgnoreCase))
            {
                AddToBucket(byController, ctrlKey, item);
            }

            AddToBucket(byRouteResource, ResolveCanonicalRouteResourceGroupKey(ep), item);

            if (TryExtractFeatureSubNamespace(ep.Transport.ControllerTypeName, out string featureNs))
            {
                AddToBucket(byFeatureNs, $"ns:{featureNs}", item);
            }

            AddToBucket(byApiBase, ResolveCanonicalApiBaseGroupKey(ep), item);
        }

        Dictionary<string, (List<CachedRoleMatrixCell> Refusing, List<CachedRoleMatrixCell> Accepting)> result =
            new(StringComparer.OrdinalIgnoreCase);

        foreach ((string parentKey, List<(CachedRoleMatrixCell Cell, bool IsRefusal)> items) in parentRouteGroups)
        {
            if (items.Count >= 3)
            {
                List<CachedRoleMatrixCell> parentRefusing = [];
                List<CachedRoleMatrixCell> parentAccepting = [];
                foreach ((CachedRoleMatrixCell cell, bool isRefusal) in items)
                {
                    if (isRefusal)
                    {
                        parentRefusing.Add(cell);
                    }
                    else
                    {
                        parentAccepting.Add(cell);
                    }
                }

                result[parentKey] = (parentRefusing, parentAccepting);
                continue;
            }

            // Parent-route group has < 3 evaluated same-verb siblings: fall back to the next coarser group
            // ONLY if that coarser group has >= 5 evaluated same-verb siblings.
            List<CachedRoleMatrixCell> localAccepting = [.. items.Where(static i => !i.IsRefusal).Select(static i => i.Cell)];
            MApiSecurityEndpointNode exemplar = items[0].Cell.Endpoint;

            if (localAccepting.Count > 0)
            {
                string? matchedCoarserKey = null;
                List<(CachedRoleMatrixCell Cell, bool IsRefusal)>? matchedCoarserItems = null;

                string ctrlKey = ResolveRoleMatrixSiblingGroupKey(exemplar);
                if (ctrlKey.StartsWith("ctrl:", StringComparison.OrdinalIgnoreCase)
                    && byController.TryGetValue(ctrlKey, out List<(CachedRoleMatrixCell, bool)>? ctrlItems)
                    && ctrlItems.Count >= 5)
                {
                    matchedCoarserKey = ctrlKey;
                    matchedCoarserItems = ctrlItems;
                }

                if (matchedCoarserItems is null)
                {
                    string routeKey = ResolveCanonicalRouteResourceGroupKey(exemplar);
                    if (byRouteResource.TryGetValue(routeKey, out List<(CachedRoleMatrixCell, bool)>? routeItems)
                        && routeItems.Count >= 5)
                    {
                        matchedCoarserKey = routeKey;
                        matchedCoarserItems = routeItems;
                    }
                }

                if (matchedCoarserItems is null
                    && TryExtractFeatureSubNamespace(exemplar.Transport.ControllerTypeName, out string featureNs)
                    && byFeatureNs.TryGetValue($"ns:{featureNs}", out List<(CachedRoleMatrixCell, bool)>? nsItems)
                    && nsItems.Count >= 5)
                {
                    matchedCoarserKey = $"ns:{featureNs}";
                    matchedCoarserItems = nsItems;
                }

                if (matchedCoarserItems is not null && !string.IsNullOrWhiteSpace(matchedCoarserKey))
                {
                    List<CachedRoleMatrixCell> coarserRefusing = [.. matchedCoarserItems.Where(static i => i.IsRefusal).Select(static i => i.Cell)];
                    List<CachedRoleMatrixCell> coarserAccepting = [.. matchedCoarserItems.Where(static i => !i.IsRefusal).Select(static i => i.Cell)];
                    // Evaluate consensus over the coarser group, emitting only for localAccepting cells belonging to this parent group.
                    int totalCoarser = coarserRefusing.Count + coarserAccepting.Count;
                    if (coarserRefusing.Count * 3 >= totalCoarser * 2)
                    {
                        result[$"{matchedCoarserKey}|{parentKey}"] = (coarserRefusing, localAccepting);
                        continue;
                    }
                }
                else
                {
                    string? apiBase = ResolveCanonicalApiBaseGroupKey(exemplar);
                    if (!string.IsNullOrWhiteSpace(apiBase)
                        && byApiBase.TryGetValue(apiBase, out List<(CachedRoleMatrixCell Cell, bool IsRefusal)>? baseItems))
                    {
                        int baseRefusing = baseItems.Count(static i => i.IsRefusal);
                        if (baseRefusing >= 5 && baseRefusing * 5 >= baseItems.Count * 4)
                        {
                            List<CachedRoleMatrixCell> apiRefusing = [.. baseItems.Where(static i => i.IsRefusal).Select(static i => i.Cell)];
                            result[$"{apiBase}|{parentKey}"] = (apiRefusing, localAccepting);
                            continue;
                        }
                    }
                }
            }

            List<CachedRoleMatrixCell> refusing = [];
            List<CachedRoleMatrixCell> accepting = [];
            foreach ((CachedRoleMatrixCell cell, bool isRefusal) in items)
            {
                if (isRefusal)
                {
                    refusing.Add(cell);
                }
                else
                {
                    accepting.Add(cell);
                }
            }

            result[parentKey] = (refusing, accepting);
        }

        return result;
    }

    private static bool TryExtractFeatureSubNamespace(string? controllerTypeName, out string featureNamespace)
    {
        featureNamespace = string.Empty;
        if (string.IsNullOrWhiteSpace(controllerTypeName))
        {
            return false;
        }

        int lastDot = controllerTypeName.LastIndexOf('.');
        if (lastDot <= 0)
        {
            return false;
        }

        string ns = controllerTypeName[..lastDot];
        string[] parts = ns.Split('.', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < parts.Length - 1; i++)
        {
            if (string.Equals(parts[i], "Controllers", StringComparison.OrdinalIgnoreCase)
                || string.Equals(parts[i], "Features", StringComparison.OrdinalIgnoreCase)
                || string.Equals(parts[i], "Endpoints", StringComparison.OrdinalIgnoreCase))
            {
                featureNamespace = string.Join(".", parts.Take(i + 2));
                return true;
            }
        }

        return false;
    }

    private static bool IsAggregateCountsOnlyRead(
        SecurityProbeCaptureScope scope,
        string? responseBody,
        ILogger? logger)
    {
        List<SqlStatementEvidenceRecord> probeSelects =
        [
            .. scope.ExecutedSqlStatements.Where(static s =>
                s.IsProbeAttributed
                && string.Equals(s.Operation, "SELECT", StringComparison.OrdinalIgnoreCase))
        ];

        if (probeSelects.Count > 0
            && probeSelects.All(static s =>
                s.IsScalarAggregateQuery
                || (!string.IsNullOrWhiteSpace(s.CommandText)
                    && s.CommandText.Contains("GROUP BY", StringComparison.OrdinalIgnoreCase)
                    && s.CommandText.Contains("COUNT(", StringComparison.OrdinalIgnoreCase))))
        {
            return true;
        }

        return IsAggregateCountsOnlyJsonPayload(responseBody, logger);
    }

    private static bool IsAggregateCountsOnlyJsonPayload(string? responseBody, ILogger? logger)
    {
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return false;
        }

        string trimmed = responseBody.Trim();
        if (!trimmed.StartsWith('[') && !trimmed.StartsWith('{'))
        {
            return false;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(trimmed);
            JsonElement root = doc.RootElement;

            if (root.ValueKind == JsonValueKind.Array)
            {
                int count = 0;
                foreach (JsonElement item in root.EnumerateArray())
                {
                    if (!IsAggregateCountBucketObject(item))
                    {
                        return false;
                    }

                    count++;
                }

                return count > 0;
            }

            if (root.ValueKind == JsonValueKind.Object)
            {
                return IsAggregateCountBucketObject(root);
            }

            return false;
        }
        catch (JsonException ex)
        {
            logger?.LogDebug(
                "[StatefulCrudAttackRunner.RuntimeRoleMatrix] Non-JSON body skipped in aggregate count check: {Message}",
                ex.Message);
            return false;
        }
    }

    private static bool IsAggregateCountBucketObject(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        bool hasNumericMetric = false;
        int propCount = 0;
        foreach (JsonProperty prop in element.EnumerateObject())
        {
            propCount++;
            if (propCount > 8)
            {
                return false;
            }

            switch (prop.Value.ValueKind)
            {
                case JsonValueKind.Number:
                    hasNumericMetric = true;
                    break;
                case JsonValueKind.String:
                    string? s = prop.Value.GetString()?.Trim();
                    if (string.IsNullOrWhiteSpace(s))
                    {
                        continue;
                    }

                    // Accept ONLY ISO date / year / year-month bucket labels (never user names, secrets, or paths).
                    if (!DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out _)
                        && !int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
                    {
                        return false;
                    }

                    break;
                case JsonValueKind.Null:
                    break;
                default:
                    return false;
            }
        }

        return hasNumericMetric;
    }

    private static MSecurityFinding? TryFindStrongerOrEqualPriorAuthFinding(
        string endpointId,
        MSecuritySeverity candidateSeverity,
        IReadOnlyList<MSecurityFinding> priorFindings,
        IReadOnlyList<MSecurityFinding> matrixFindings)
    {
        MSecurityFinding? best = null;
        int bestPriority = -1;

        IEnumerable<MSecurityFinding> combined = ReferenceEquals(priorFindings, matrixFindings)
            ? priorFindings
            : priorFindings.Concat(matrixFindings);

        foreach (MSecurityFinding finding in combined)
        {
            if (!string.Equals(finding.EndpointId, endpointId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (finding.Severity < candidateSeverity)
            {
                continue;
            }

            int priority = finding.RuleId switch
            {
                MSecurityRuleIds.MSEC103 => 3,
                MSecurityRuleIds.MSEC202 => 2,
                MSecurityRuleIds.MSEC102 => 1,
                _ => 0
            };

            if (priority == 0)
            {
                continue;
            }

            if (best is null
                || finding.Severity > best.Severity
                || (finding.Severity == best.Severity && priority > bestPriority))
            {
                best = finding;
                bestPriority = priority;
            }
        }

        return best;
    }

    private static void AnnotateStrongerFindingWithRoleMatrixCorroboration(MSecurityFinding strongerFinding)
    {
        const string marker = "Corroborates=MSEC102(RuntimeRoleMatrix)";
        if (string.IsNullOrWhiteSpace(strongerFinding.Evidence))
        {
            strongerFinding.Evidence = marker;
            return;
        }

        if (!strongerFinding.Evidence.Contains(marker, StringComparison.Ordinal))
        {
            strongerFinding.Evidence = $"{strongerFinding.Evidence}; {marker}";
        }
    }

    /// <summary>
    /// Computes the primary sibling group key for the Runtime Role Matrix:
    /// concrete <see cref="MApiTransportMetadata.ControllerTypeName"/> when present;
    /// otherwise <see cref="ResolveCanonicalRouteResourceGroupKey"/>.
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

        return ResolveCanonicalRouteResourceGroupKey(endpoint);
    }

    /// <summary>
    /// Returns <see langword="true"/> when the endpoint's route template explicitly acts on the current authenticated
    /// caller (contains a static <c>current</c>, <c>me</c>, or <c>self</c> segment, e.g. <c>/user/current/avatar</c>).
    /// </summary>
    internal static bool IsCurrentUserSelfServiceRoute(MApiSecurityEndpointNode endpoint)
    {
        string template = endpoint.Transport.RouteTemplate ?? string.Empty;
        foreach (string rawSeg in template.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (rawSeg.Contains('{', StringComparison.Ordinal))
            {
                continue;
            }

            if (string.Equals(rawSeg, "current", StringComparison.OrdinalIgnoreCase)
                || string.Equals(rawSeg, "me", StringComparison.OrdinalIgnoreCase)
                || string.Equals(rawSeg, "self", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Returns <see langword="true"/> when EVERY captured SQL write statement in <paramref name="scope"/> binds at
    /// least one of the caller's own identity tokens (and zero foreign/victim identity tokens), catching self-service
    /// writes on non-EF / unmapped tables (such as NPoco or Dapper user-data tables).
    /// </summary>
    private static bool AllObservedSqlWritesReferenceCallerOnly(
        SecurityProbeCaptureScope scope,
        string? resolvedCallerUserId,
        HashSet<string> expandedCallerTokens,
        EnterpriseSecurityAuditOptions cfg,
        RunTrackingState runState)
    {
        List<SqlStatementEvidenceRecord> writeStatements =
        [
            .. scope.ExecutedSqlStatements.Where(static s =>
                string.Equals(s.Operation, "INSERT", StringComparison.OrdinalIgnoreCase)
                || string.Equals(s.Operation, "UPDATE", StringComparison.OrdinalIgnoreCase)
                || string.Equals(s.Operation, "DELETE", StringComparison.OrdinalIgnoreCase))
        ];

        if (writeStatements.Count == 0)
        {
            return false;
        }

        HashSet<string> callerTokens = new(expandedCallerTokens, StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(resolvedCallerUserId))
        {
            callerTokens.Add(resolvedCallerUserId.Trim());
        }

        if (callerTokens.Count == 0)
        {
            return false;
        }

        HashSet<string> foreignOwnerTokens = new(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(cfg.UserAId) && !callerTokens.Contains(cfg.UserAId.Trim()))
        {
            foreignOwnerTokens.Add(cfg.UserAId.Trim());
        }

        if (!string.IsNullOrWhiteSpace(runState.ActiveOwnerEnvelope?.SubjectUserId)
            && !callerTokens.Contains(runState.ActiveOwnerEnvelope.SubjectUserId.Trim()))
        {
            foreignOwnerTokens.Add(runState.ActiveOwnerEnvelope.SubjectUserId.Trim());
        }

        foreach (SqlStatementEvidenceRecord stmt in writeStatements)
        {
            bool referencesCaller = false;
            bool referencesForeignOwner = false;

            static IEnumerable<string> CollectBoundValues(SqlStatementEvidenceRecord s)
            {
                if (s.WhereParameterValues is not null)
                {
                    foreach (string v in s.WhereParameterValues)
                    {
                        if (!string.IsNullOrWhiteSpace(v))
                        {
                            yield return v.Trim();
                        }
                    }
                }

                if (s.InsertParameterValues is not null)
                {
                    foreach (string v in s.InsertParameterValues)
                    {
                        if (!string.IsNullOrWhiteSpace(v))
                        {
                            yield return v.Trim();
                        }
                    }
                }

                if (s.ReferencedIds is not null)
                {
                    foreach (string v in s.ReferencedIds)
                    {
                        if (!string.IsNullOrWhiteSpace(v))
                        {
                            yield return v.Trim();
                        }
                    }
                }
            }

            foreach (string boundVal in CollectBoundValues(stmt))
            {
                if (boundVal.Length >= 3 && callerTokens.Contains(boundVal))
                {
                    referencesCaller = true;
                }

                if (boundVal.Length >= 3 && foreignOwnerTokens.Contains(boundVal))
                {
                    referencesForeignOwner = true;
                }
            }

            if (!referencesCaller && stmt.WherePredicates is { Count: > 0 })
            {
                foreach (SqlWherePredicateTerm term in stmt.WherePredicates)
                {
                    if (!string.IsNullOrWhiteSpace(term.ColumnName)
                        && (term.ColumnName.Contains("user", StringComparison.OrdinalIgnoreCase)
                            || term.ColumnName.Contains("owner", StringComparison.OrdinalIgnoreCase)
                            || term.ColumnName.Contains("account", StringComparison.OrdinalIgnoreCase))
                        && !string.IsNullOrWhiteSpace(term.Value)
                        && callerTokens.Contains(term.Value.Trim()))
                    {
                        referencesCaller = true;
                    }
                }
            }

            if (!referencesCaller || referencesForeignOwner)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Class B Rule 2: Determines whether a Runtime Role Matrix read outlier has positive proof of returning data
    /// that belongs to another user or RBAC store (not the caller's own data and not shared navigation/catalog data).
    /// </summary>
    private static bool HasProvenNonCallerReadData(
        SecurityEntityOwnershipResolver ownershipResolver,
        SecurityProbeCaptureScope scope,
        string? attackerResponseBody,
        string? ownerResponseBody,
        HashSet<string> expandedCallerTokens,
        EnterpriseSecurityAuditOptions cfg,
        RunTrackingState runState)
    {
        // Proof 1: Unfiltered SELECT against a discovered user-owned or RBAC table (already passed caller-scope filter).
        if (ownershipResolver.HasModelMetadata && scope.ExecutedSqlStatements.Count > 0)
        {
            foreach (SqlStatementEvidenceRecord stmt in scope.ExecutedSqlStatements)
            {
                if (!string.Equals(stmt.Operation, "SELECT", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                List<string> candidateTables = [];
                if (!string.IsNullOrWhiteSpace(stmt.TableName))
                {
                    candidateTables.Add(stmt.TableName);
                }

                if (stmt.TablesReferenced is { Count: > 0 })
                {
                    candidateTables.AddRange(stmt.TablesReferenced);
                }

                foreach (string rawTable in candidateTables)
                {
                    TableUserOwnershipInfo? info = ownershipResolver.GetTableOwnership(rawTable);
                    if (info is not null && (info.IsUserTable || info.IsRbacTable || info.UserOwnershipHopCount >= 1))
                    {
                        return true;
                    }
                }
            }
        }

        // Proof 2: Response body contains a non-trivial owner/victim identity token not belonging to the caller.
        if (!string.IsNullOrWhiteSpace(attackerResponseBody))
        {
            HashSet<string> ownerOnlyTokens = new(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(cfg.UserAId) && cfg.UserAId.Trim().Length >= 3)
            {
                ownerOnlyTokens.Add(cfg.UserAId.Trim());
            }

            if (!string.IsNullOrWhiteSpace(runState.ActiveOwnerEnvelope?.SubjectUserId)
                && runState.ActiveOwnerEnvelope.SubjectUserId.Trim().Length >= 3)
            {
                ownerOnlyTokens.Add(runState.ActiveOwnerEnvelope.SubjectUserId.Trim());
            }

            foreach (string protectedId in runState.ProtectedPersonaIds)
            {
                if (protectedId.Trim().Length >= 3 && !expandedCallerTokens.Contains(protectedId.Trim()))
                {
                    ownerOnlyTokens.Add(protectedId.Trim());
                }
            }

            ownerOnlyTokens.ExceptWith(expandedCallerTokens);
            foreach (string token in ownerOnlyTokens)
            {
                if (attackerResponseBody.Contains(token, StringComparison.OrdinalIgnoreCase)
                    && (string.IsNullOrWhiteSpace(ownerResponseBody)
                        || ownerResponseBody.Contains(token, StringComparison.OrdinalIgnoreCase)))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Computes the parent-route group key (the normalized route template up to the last segment, skipping version
    /// tokens such as <c>v1</c> or <c>v{version:apiVersion}</c> and collapsing parameter names to <c>{}</c>, while
    /// keeping the root resource segment after the last <c>api</c> segment so <c>/api/v1/workspaces</c> never collides
    /// with <c>/api/v1/berths</c> AND stays strictly separate from deep sub-actions like
    /// <c>/api/v1/workspaces/{id}/versions/{versionId}/approve</c>).
    /// </summary>
    internal static string ResolveCanonicalParentRouteGroupKey(MApiSecurityEndpointNode endpoint)
    {
        string template = endpoint.Transport.RouteTemplate ?? string.Empty;
        List<string> segments = [];
        foreach (string rawSeg in template.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (RouteVersionSegmentRegex.IsMatch(rawSeg))
            {
                continue;
            }

            bool hasBrace = rawSeg.Contains('{', StringComparison.Ordinal) || rawSeg.Contains('}', StringComparison.Ordinal);
            if (hasBrace)
            {
                // Skip versioned template segments such as v{version:apiVersion} or v{version}.
                if ((rawSeg.StartsWith("v{", StringComparison.OrdinalIgnoreCase)
                     || rawSeg.Contains("version", StringComparison.OrdinalIgnoreCase))
                    && !rawSeg.Contains("versionId", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                segments.Add("{}");
                continue;
            }

            segments.Add(rawSeg.ToLowerInvariant());
        }

        if (segments.Count == 0)
        {
            return "parent-route:/";
        }

        int lastApiIdx = -1;
        for (int i = 0; i < segments.Count; i++)
        {
            if (string.Equals(segments[i], "api", StringComparison.OrdinalIgnoreCase))
            {
                lastApiIdx = i;
            }
        }

        int minPrefixCount = lastApiIdx >= 0
            ? Math.Min(segments.Count, lastApiIdx + 2)
            : 1;
        int parentCount = Math.Max(minPrefixCount, segments.Count - 1);
        return $"parent-route:{string.Join("/", segments.Take(parentCount))}";
    }

    /// <summary>
    /// Computes the canonical route-resource prefix group key (used for minimal APIs and for merging
    /// vertical-slice / one-action-per-controller classes with fewer than 3 evaluated same-verb cells).
    /// Takes the API base prefix plus the first static non-version resource segment after the last <c>api</c>
    /// segment (e.g. <c>/umbraco/management/api/v1/indexer/{name}</c> -&gt; <c>route:umbraco/management/api/indexer</c>,
    /// <c>/api/v1/template/{id}</c> -&gt; <c>route:api/template</c>), or the first static segment when no <c>api</c>
    /// segment is present.
    /// </summary>
    internal static string ResolveCanonicalRouteResourceGroupKey(MApiSecurityEndpointNode endpoint)
    {
        string template = endpoint.Transport.RouteTemplate ?? string.Empty;
        List<string> staticSegments = [];
        foreach (string rawSeg in template.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            // Skip any parameterized or versioned segment (e.g. {id}, v{version:apiVersion}, v1, v2.0).
            if (rawSeg.Contains('{', StringComparison.Ordinal) || rawSeg.Contains('}', StringComparison.Ordinal))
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

        int lastApiIdx = -1;
        for (int i = 0; i < staticSegments.Count; i++)
        {
            if (string.Equals(staticSegments[i], "api", StringComparison.OrdinalIgnoreCase))
            {
                lastApiIdx = i;
            }
        }

        if (lastApiIdx >= 0)
        {
            int takeCount = Math.Min(staticSegments.Count, lastApiIdx + 2);
            return $"route:{string.Join("/", staticSegments.Take(takeCount))}";
        }

        return $"route:{staticSegments[0]}";
    }

    internal static string? ResolveCanonicalApiBaseGroupKey(MApiSecurityEndpointNode endpoint)
    {
        string template = endpoint.Transport.RouteTemplate ?? string.Empty;
        List<string> staticSegments = [];
        foreach (string rawSeg in template.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (rawSeg.Contains('{', StringComparison.Ordinal) || rawSeg.Contains('}', StringComparison.Ordinal))
            {
                continue;
            }

            if (RouteVersionSegmentRegex.IsMatch(rawSeg))
            {
                continue;
            }

            staticSegments.Add(rawSeg.ToLowerInvariant());
        }

        int lastApiIdx = -1;
        for (int i = 0; i < staticSegments.Count; i++)
        {
            if (string.Equals(staticSegments[i], "api", StringComparison.OrdinalIgnoreCase))
            {
                lastApiIdx = i;
            }
        }

        return lastApiIdx >= 0
            ? $"api-base:{string.Join("/", staticSegments.Take(lastApiIdx + 1))}"
            : null;
    }

    /// <summary>
    /// Harvests real entity identifiers and names (e.g. <c>id</c>, <c>key</c>, <c>name</c>, <c>alias</c>)
    /// from <see cref="SecurityPersonaKind.AuthorizedOwner"/> collection <c>GET</c> responses so parameterized
    /// Runtime Role Matrix cells resolve real targets instead of returning 404/400.
    /// </summary>
    private async Task<Dictionary<string, Dictionary<string, List<string>>>> HarvestOwnerListIdsForRoleMatrixAsync(
        HttpClient client,
        IServiceProvider hostServices,
        MApiSecurityGraph graph,
        DeferredRoleMatrixState state,
        CancellationToken cancellationToken)
    {
        Dictionary<string, Dictionary<string, List<string>>> harvested = new(StringComparer.OrdinalIgnoreCase);

        HashSet<string> parameterizedResources = new(StringComparer.OrdinalIgnoreCase);
        foreach (MApiSecurityEndpointNode ep in graph.Endpoints)
        {
            if (!EndpointPayloadSynthesizer.IsPublicEndpoint(ep)
                && EndpointPayloadSynthesizer.HasEntityRouteParameter(ep))
            {
                parameterizedResources.Add(ResolveCanonicalRouteResourceGroupKey(ep));
            }
        }

        if (parameterizedResources.Count == 0)
        {
            return harvested;
        }

        // 1. Harvest immediately from ALREADY-CACHED 2xx OwnerBaselineCaptures (zero extra HTTP calls).
        foreach (OwnerBaselineCapture capture in state.RunState.OwnerBaselines.Values)
        {
            if ((int)capture.StatusCode is not (>= 200 and < 300)
                || string.IsNullOrWhiteSpace(capture.ResponseBody)
                || string.IsNullOrWhiteSpace(capture.EndpointId))
            {
                continue;
            }

            MApiSecurityEndpointNode? ep = graph.Endpoints.FirstOrDefault(e =>
                string.Equals(e.EndpointId, capture.EndpointId, StringComparison.OrdinalIgnoreCase));
            if (ep is null || !IsReadOnlyHttpMethod(ep.Transport.HttpMethod))
            {
                continue;
            }

            string resKey = ResolveCanonicalRouteResourceGroupKey(ep);
            if (!parameterizedResources.Contains(resKey))
            {
                continue;
            }

            ExtractHarvestedListParamsFromJson(capture.ResponseBody, resKey, harvested, state.Config, state.RunState, _logger);
        }

        // 2. For parameterized resources that still have uncached non-parameterized GET list endpoints,
        // issue a bounded number (max 60) of read-only AuthorizedOwner GET requests.
        int fetchedCount = 0;
        const int maxListFetches = 60;
        foreach (MApiSecurityEndpointNode ep in graph.Endpoints)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (fetchedCount >= maxListFetches)
            {
                break;
            }

            if (!IsReadOnlyHttpMethod(ep.Transport.HttpMethod)
                || EndpointPayloadSynthesizer.IsPublicEndpoint(ep)
                || EndpointPayloadSynthesizer.HasEntityRouteParameter(ep)
                || SecurityEndpointTimeoutGuard.IsTimedOut(state.RunState.HostContext, ep.EndpointId))
            {
                continue;
            }

            string resKey = ResolveCanonicalRouteResourceGroupKey(ep);
            if (!parameterizedResources.Contains(resKey))
            {
                continue;
            }

            if (TryHasConfirmed2xxOwnerBaseline(ep.EndpointId, state.RunState))
            {
                continue;
            }

            fetchedCount++;
            OwnerBaselineCapture? baseline = await EnsureOwnerBaselineAsync(
                    client,
                    hostServices,
                    ep,
                    targetEntityId: null,
                    state.AuthAdapter,
                    state.EffectiveProfile,
                    state.Config,
                    state.RunState,
                    allowDestructiveDelete: false,
                    cancellationToken)
                .ConfigureAwait(false);

            if (baseline is not null
                && (int)baseline.StatusCode is >= 200 and < 300
                && !string.IsNullOrWhiteSpace(baseline.ResponseBody))
            {
                ExtractHarvestedListParamsFromJson(baseline.ResponseBody, resKey, harvested, state.Config, state.RunState, _logger);
            }
        }

        return harvested;
    }

    private static void ExtractHarvestedListParamsFromJson(
        string json,
        string resourceKey,
        Dictionary<string, Dictionary<string, List<string>>> harvested,
        EnterpriseSecurityAuditOptions cfg,
        RunTrackingState runState,
        ILogger? logger)
    {
        string trimmed = json.Trim();
        if (!trimmed.StartsWith('[') && !trimmed.StartsWith('{'))
        {
            return;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(trimmed);
            JsonElement root = doc.RootElement;
            JsonElement itemsArray = default;
            bool foundArray = false;

            if (root.ValueKind == JsonValueKind.Array)
            {
                itemsArray = root;
                foundArray = true;
            }
            else if (root.ValueKind == JsonValueKind.Object)
            {
                foreach (string wrapper in EnvelopeCollectionKeys)
                {
                    if (root.TryGetProperty(wrapper, out JsonElement candidate) && candidate.ValueKind == JsonValueKind.Array)
                    {
                        itemsArray = candidate;
                        foundArray = true;
                        break;
                    }
                }

                if (!foundArray && root.TryGetProperty("data", out JsonElement dataObj) && dataObj.ValueKind == JsonValueKind.Object)
                {
                    foreach (string wrapper in EnvelopeCollectionKeys)
                    {
                        if (dataObj.TryGetProperty(wrapper, out JsonElement nested) && nested.ValueKind == JsonValueKind.Array)
                        {
                            itemsArray = nested;
                            foundArray = true;
                            break;
                        }
                    }
                }
            }

            if (!foundArray)
            {
                return;
            }

            if (!harvested.TryGetValue(resourceKey, out Dictionary<string, List<string>>? byProp))
            {
                byProp = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                harvested[resourceKey] = byProp;
            }

            int itemCount = 0;
            foreach (JsonElement item in itemsArray.EnumerateArray())
            {
                if (itemCount >= 5)
                {
                    break;
                }

                if (item.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                itemCount++;
                foreach (JsonProperty prop in item.EnumerateObject())
                {
                    string? scalar = prop.Value.ValueKind switch
                    {
                        JsonValueKind.String => prop.Value.GetString()?.Trim(),
                        JsonValueKind.Number => prop.Value.GetRawText().Trim(),
                        _ => null
                    };

                    if (string.IsNullOrWhiteSpace(scalar)
                        || scalar.Length > 128
                        || IsProtectedPersonaIdentifier(scalar, cfg, runState))
                    {
                        continue;
                    }

                    if (!byProp.TryGetValue(prop.Name, out List<string>? values))
                    {
                        values = [];
                        byProp[prop.Name] = values;
                    }

                    if (values.Count < 5 && !values.Contains(scalar, StringComparer.OrdinalIgnoreCase))
                    {
                        values.Add(scalar);
                    }
                }
            }
        }
        catch (JsonException ex)
        {
            logger?.LogDebug(
                "[StatefulCrudAttackRunner.RuntimeRoleMatrix] Could not parse owner list JSON for '{ResourceKey}': {Message}",
                resourceKey,
                ex.Message);
        }
    }

    private static List<string> ExtractEntityRouteParameterNames(string? routeTemplate)
    {
        List<string> result = [];
        if (string.IsNullOrWhiteSpace(routeTemplate))
        {
            return result;
        }

        foreach (string rawSeg in routeTemplate.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!rawSeg.StartsWith('{') || !rawSeg.EndsWith('}'))
            {
                continue;
            }

            string inner = rawSeg[1..^1];
            int colon = inner.IndexOf(':');
            string paramName = (colon >= 0 ? inner[..colon] : inner).TrimEnd('?');
            if (string.IsNullOrWhiteSpace(paramName)
                || string.Equals(paramName, "version", StringComparison.OrdinalIgnoreCase)
                || string.Equals(paramName, "apiVersion", StringComparison.OrdinalIgnoreCase)
                || string.Equals(paramName, "tenantId", StringComparison.OrdinalIgnoreCase)
                || string.Equals(paramName, "tenant", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            result.Add(paramName);
        }

        return result;
    }

    private static string? TrySelectHarvestedParamValue(
        IReadOnlyDictionary<string, List<string>> harvestedByProp,
        string paramName,
        EnterpriseSecurityAuditOptions cfg,
        RunTrackingState runState)
    {
        // 1. Exact property name match (e.g. {name} -> "name", {id} -> "id", {alias} -> "alias", {key} -> "key").
        if (harvestedByProp.TryGetValue(paramName, out List<string>? exactList))
        {
            string? safe = exactList.FirstOrDefault(v => !IsProtectedPersonaIdentifier(v, cfg, runState));
            if (!string.IsNullOrWhiteSpace(safe))
            {
                return safe;
            }
        }

        // 2. For *Id / id / key / unique route params, fall back across standard identifier property names.
        if (string.Equals(paramName, "id", StringComparison.OrdinalIgnoreCase)
            || paramName.EndsWith("Id", StringComparison.OrdinalIgnoreCase)
            || string.Equals(paramName, "key", StringComparison.OrdinalIgnoreCase)
            || string.Equals(paramName, "unique", StringComparison.OrdinalIgnoreCase))
        {
            string[] idCandidates = ["id", "key", "unique", "guid"];
            foreach (string candidate in idCandidates)
            {
                if (harvestedByProp.TryGetValue(candidate, out List<string>? list))
                {
                    string? safe = list.FirstOrDefault(v => !IsProtectedPersonaIdentifier(v, cfg, runState));
                    if (!string.IsNullOrWhiteSpace(safe))
                    {
                        return safe;
                    }
                }
            }
        }

        return null;
    }

    private static IReadOnlyDictionary<string, string>? MergeParameterOverrides(
        Dictionary<string, string>? primary,
        IReadOnlyDictionary<string, string>? secondary)
    {
        if (primary is null || primary.Count == 0)
        {
            return secondary;
        }

        if (secondary is null || secondary.Count == 0)
        {
            return primary;
        }

        Dictionary<string, string> merged = new(primary, StringComparer.OrdinalIgnoreCase);
        foreach ((string k, string v) in secondary)
        {
            merged[k] = v;
        }

        return merged;
    }

    private async Task<(bool Changed, string? CompanionEndpointId)> CheckOwnerReadChangedAfterMutationAsync(
        HttpClient client,
        IServiceProvider hostServices,
        MApiSecurityGraph graph,
        MApiSecurityEndpointNode mutatingEndpoint,
        string? targetId,
        Dictionary<string, string>? harvestedRouteOverrides,
        ISecurityAuthAdapter authAdapter,
        SecurityAuditProfile effectiveProfile,
        EnterpriseSecurityAuditOptions cfg,
        RunTrackingState runState,
        CancellationToken cancellationToken)
    {
        string mutatingRoute = mutatingEndpoint.Transport.RouteTemplate ?? string.Empty;
        string mutatingResKey = ResolveCanonicalRouteResourceGroupKey(mutatingEndpoint);

        // Prefer exact same route GET first, then same resource-prefix non-parameterized GET.
        List<(MApiSecurityEndpointNode ReadEp, OwnerBaselineCapture Baseline)> candidates = [];
        foreach (MApiSecurityEndpointNode ep in graph.Endpoints)
        {
            if (!IsReadOnlyHttpMethod(ep.Transport.HttpMethod)
                || EndpointPayloadSynthesizer.IsPublicEndpoint(ep))
            {
                continue;
            }

            bool exactRoute = string.Equals(ep.Transport.RouteTemplate, mutatingRoute, StringComparison.OrdinalIgnoreCase);
            bool sameResourceList = !exactRoute
                && !EndpointPayloadSynthesizer.HasEntityRouteParameter(ep)
                && string.Equals(ResolveCanonicalRouteResourceGroupKey(ep), mutatingResKey, StringComparison.OrdinalIgnoreCase);
            if (!exactRoute && !sameResourceList)
            {
                continue;
            }

            OwnerBaselineCapture? baseline = TryFind2xxOwnerBaselineForEndpoint(ep.EndpointId, runState);
            if (baseline is null || string.IsNullOrWhiteSpace(baseline.ResponseBody))
            {
                continue;
            }

            if (exactRoute)
            {
                candidates.Insert(0, (ep, baseline));
            }
            else
            {
                candidates.Add((ep, baseline));
            }
        }

        if (candidates.Count == 0)
        {
            return (false, null);
        }

        (MApiSecurityEndpointNode readEp, OwnerBaselineCapture beforeBaseline) = candidates[0];
        string? beforeNormalized = NormalizeResponseForSideEffectDiff(beforeBaseline.ResponseBody, _logger);
        if (string.IsNullOrWhiteSpace(beforeNormalized))
        {
            return (false, null);
        }

        string? readTargetId = EndpointPayloadSynthesizer.HasEntityRouteParameter(readEp) ? targetId : null;
        IReadOnlyDictionary<string, string>? readOverrides = EndpointPayloadSynthesizer.HasEntityRouteParameter(readEp)
            ? harvestedRouteOverrides
            : null;

        ProbeExecutionOutcome after1 = await SendProbeAsync(
                client,
                hostServices,
                readEp,
                SecurityPersonaKind.AuthorizedOwner,
                authAdapter,
                effectiveProfile,
                cfg,
                runState,
                targetEntityId: readTargetId,
                tenantRouteOverride: cfg.TenantAId,
                parameterOverrides: readOverrides,
                propertyOverrides: null,
                cancellationToken: cancellationToken,
                allowCacheSuccessfulOwnerBody: false,
                skipAutoOwnerBaselineCache: true)
            .ConfigureAwait(false);

        if (after1.WasSkipped || after1.Response is null)
        {
            return (false, null);
        }

        string? after1Normalized;
        using (after1.Response)
        {
            if ((int)after1.Response.StatusCode is not (>= 200 and < 300))
            {
                return (false, null);
            }

            after1Normalized = NormalizeResponseForSideEffectDiff(after1.ResponseBody, _logger);
        }

        if (string.IsNullOrWhiteSpace(after1Normalized)
            || string.Equals(beforeNormalized, after1Normalized, StringComparison.Ordinal))
        {
            return (false, null);
        }

        // Stability check: a second immediate read must match after1 (eliminates non-deterministic clock/nonce noise).
        ProbeExecutionOutcome after2 = await SendProbeAsync(
                client,
                hostServices,
                readEp,
                SecurityPersonaKind.AuthorizedOwner,
                authAdapter,
                effectiveProfile,
                cfg,
                runState,
                targetEntityId: readTargetId,
                tenantRouteOverride: cfg.TenantAId,
                parameterOverrides: readOverrides,
                propertyOverrides: null,
                cancellationToken: cancellationToken,
                allowCacheSuccessfulOwnerBody: false,
                skipAutoOwnerBaselineCache: true)
            .ConfigureAwait(false);

        if (after2.WasSkipped || after2.Response is null)
        {
            return (false, null);
        }

        using (after2.Response)
        {
            if ((int)after2.Response.StatusCode is not (>= 200 and < 300))
            {
                return (false, null);
            }

            string? after2Normalized = NormalizeResponseForSideEffectDiff(after2.ResponseBody, _logger);
            if (string.Equals(after1Normalized, after2Normalized, StringComparison.Ordinal))
            {
                return (true, readEp.EndpointId);
            }
        }

        return (false, null);
    }

    private static OwnerBaselineCapture? TryFind2xxOwnerBaselineForEndpoint(string endpointId, RunTrackingState runState)
    {
        foreach (OwnerBaselineCapture capture in runState.OwnerBaselines.Values)
        {
            if (string.Equals(capture.EndpointId, endpointId, StringComparison.OrdinalIgnoreCase)
                && (int)capture.StatusCode is >= 200 and < 300
                && string.IsNullOrWhiteSpace(capture.StructuredErrorEnvelopeSummary))
            {
                return capture;
            }
        }

        return null;
    }

    private static string? NormalizeResponseForSideEffectDiff(string? body, ILogger? logger)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        string trimmed = body.Trim();
        if (!trimmed.StartsWith('{') && !trimmed.StartsWith('['))
        {
            return trimmed;
        }

        try
        {
            JsonNode? node = JsonNode.Parse(trimmed);
            if (node is null)
            {
                return null;
            }

            StripVolatileJsonNodes(node, depth: 0);
            return node.ToJsonString();
        }
        catch (JsonException ex)
        {
            logger?.LogDebug(
                "[StatefulCrudAttackRunner.RuntimeRoleMatrix] Could not normalize JSON body for owner read diff: {Message}",
                ex.Message);
            return trimmed;
        }
    }

    private static void StripVolatileJsonNodes(JsonNode? node, int depth)
    {
        if (node is null || depth > 8)
        {
            return;
        }

        if (node is JsonObject obj)
        {
            List<string> toRemove = [];
            foreach (KeyValuePair<string, JsonNode?> prop in obj)
            {
                if (VolatileResponseKeys.Contains(prop.Key))
                {
                    toRemove.Add(prop.Key);
                }
                else
                {
                    StripVolatileJsonNodes(prop.Value, depth + 1);
                }
            }

            foreach (string key in toRemove)
            {
                obj.Remove(key);
            }
        }
        else if (node is JsonArray arr)
        {
            foreach (JsonNode? item in arr)
            {
                StripVolatileJsonNodes(item, depth + 1);
            }
        }
    }

    private sealed class ContentRootFileWriteMonitor : IDisposable
    {
        private readonly FileSystemWatcher _watcher;
        private readonly string _rootPath;
        private readonly ILogger? _logger;
        private readonly ConcurrentDictionary<string, byte> _touchedPaths = new(StringComparer.OrdinalIgnoreCase);

        private ContentRootFileWriteMonitor(string rootPath, ILogger? logger)
        {
            _rootPath = rootPath;
            _logger = logger;
            _watcher = new FileSystemWatcher(rootPath)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName
                    | NotifyFilters.LastWrite
                    | NotifyFilters.Size
                    | NotifyFilters.CreationTime
            };
            _watcher.Created += OnFileEvent;
            _watcher.Changed += OnFileEvent;
            _watcher.Deleted += OnFileEvent;
            _watcher.Renamed += OnRenamedEvent;
            _watcher.EnableRaisingEvents = true;
        }

        public static ContentRootFileWriteMonitor? TryStart(IServiceProvider hostServices, ILogger? logger)
        {
            string? contentRoot = hostServices.GetService<IHostEnvironment>()?.ContentRootPath;
            if (string.IsNullOrWhiteSpace(contentRoot) || !Directory.Exists(contentRoot))
            {
                return null;
            }

            try
            {
                return new ContentRootFileWriteMonitor(contentRoot, logger);
            }
            catch (Exception ex)
            {
                logger?.LogDebug(
                    "[StatefulCrudAttackRunner.RuntimeRoleMatrix] Could not start ContentRoot FileSystemWatcher for '{Root}': {Message}",
                    contentRoot,
                    ex.Message);
                return null;
            }
        }

        public IReadOnlyList<string> StopAndCollectRelativePaths()
        {
            _watcher.EnableRaisingEvents = false;
            return [.. _touchedPaths.Keys.OrderBy(static p => p, StringComparer.OrdinalIgnoreCase)];
        }

        public void Dispose()
        {
            _watcher.EnableRaisingEvents = false;
            _watcher.Created -= OnFileEvent;
            _watcher.Changed -= OnFileEvent;
            _watcher.Deleted -= OnFileEvent;
            _watcher.Renamed -= OnRenamedEvent;
            _watcher.Dispose();
        }

        private void OnFileEvent(object sender, FileSystemEventArgs e)
            => RecordIfSubstantiveFile(e.FullPath);

        private void OnRenamedEvent(object sender, RenamedEventArgs e)
        {
            RecordIfSubstantiveFile(e.FullPath);
            RecordIfSubstantiveFile(e.OldFullPath);
        }

        private void RecordIfSubstantiveFile(string fullPath)
        {
            if (string.IsNullOrWhiteSpace(fullPath))
            {
                return;
            }

            string rel;
            try
            {
                rel = Path.GetRelativePath(_rootPath, fullPath).Replace('\\', '/');
            }
            catch (ArgumentException ex)
            {
                _logger?.LogDebug(
                    "[StatefulCrudAttackRunner.RuntimeRoleMatrix] Ignored unresolvable path '{Path}' in FileSystemWatcher: {Message}",
                    fullPath,
                    ex.Message);
                return;
            }

            if (IsIgnoredInfrastructureFilePath(rel))
            {
                return;
            }

            _touchedPaths.TryAdd(rel, 0);
        }

        private static bool IsIgnoredInfrastructureFilePath(string relPath)
        {
            string lower = relPath.ToLowerInvariant();
            if (lower.StartsWith("bin/", StringComparison.Ordinal)
                || lower.StartsWith("obj/", StringComparison.Ordinal)
                || lower.StartsWith(".git/", StringComparison.Ordinal)
                || lower.StartsWith("logs/", StringComparison.Ordinal)
                || lower.Contains("/bin/", StringComparison.Ordinal)
                || lower.Contains("/obj/", StringComparison.Ordinal)
                || lower.Contains("/.git/", StringComparison.Ordinal)
                || lower.Contains("/logs/", StringComparison.Ordinal)
                || lower.Contains("/node_modules/", StringComparison.Ordinal))
            {
                return true;
            }

            return lower.EndsWith(".db", StringComparison.Ordinal)
                || lower.EndsWith(".db-wal", StringComparison.Ordinal)
                || lower.EndsWith(".db-shm", StringComparison.Ordinal)
                || lower.EndsWith(".db-journal", StringComparison.Ordinal)
                || lower.EndsWith(".sqlite", StringComparison.Ordinal)
                || lower.EndsWith(".sqlite-wal", StringComparison.Ordinal)
                || lower.EndsWith(".sqlite-shm", StringComparison.Ordinal)
                || lower.EndsWith(".log", StringComparison.Ordinal)
                || lower.EndsWith(".tmp", StringComparison.Ordinal);
        }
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
        ILogger? logger = null)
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

    private static HashSet<string> ExtractSignificantJsonStringScalars(string json, ILogger? logger = null)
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
        ILogger? logger,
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

    private static readonly Lazy<(OpCode[] SingleByte, OpCode[] MultiByte)> IlOpCodeTables = new(BuildIlOpCodeTables);

    private static readonly Regex SqlAclTableNameRegex = new(
        @"\b(?:FROM|JOIN)\s+(?:\[?[A-Za-z0-9_]+\]?\.)?[\[\""`]?([A-Za-z0-9_]*(?:Permission|Acl|AccessControl|ObjectRight|EntityRight|NodePermission|ResourceRight)[A-Za-z0-9_]*)[\]\""`]?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SqlAnyTableNameRegex = new(
        @"\b(?:FROM|JOIN)\s+(?:\[?[A-Za-z0-9_]+\]?\.)?[\[\""`]?([A-Za-z0-9_]+)[\]\""`]?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static bool HasDeclaredStaticEndpointRights(MApiSecurityEndpointNode endpoint) =>
        endpoint.EndpointAuth.Roles.Any(static r => !string.IsNullOrWhiteSpace(r))
        || endpoint.EndpointAuth.Policies.Any(static p => !string.IsNullOrWhiteSpace(p))
        || endpoint.EndpointAuth.Permissions.Any(static p => !string.IsNullOrWhiteSpace(p.PermissionName) || p.BitmaskValue != 0);

    private static HashSet<string> CollectNormalizedDeclaredRights(MApiSecurityEndpointNode endpoint)
    {
        HashSet<string> rights = new(StringComparer.OrdinalIgnoreCase);
        foreach (string r in endpoint.EndpointAuth.Roles)
        {
            if (!string.IsNullOrWhiteSpace(r))
            {
                rights.Add($"Role:{r.Trim()}");
            }
        }

        foreach (string p in endpoint.EndpointAuth.Policies)
        {
            if (!string.IsNullOrWhiteSpace(p))
            {
                rights.Add($"Policy:{p.Trim()}");
            }
        }

        foreach (MPermissionRequirementDescriptor perm in endpoint.EndpointAuth.Permissions)
        {
            if (!string.IsNullOrWhiteSpace(perm.PermissionName))
            {
                rights.Add($"Perm:{perm.PermissionName.Trim()}");
            }
            else if (perm.BitmaskValue != 0)
            {
                rights.Add($"Bit:{perm.BitmaskValue}");
            }
        }

        return rights;
    }

    private static bool TryDetectDivergentRefusingSiblingRights(
        IReadOnlyList<CachedRoleMatrixCell> refusingSiblings,
        out string divergenceEvidence)
    {
        divergenceEvidence = string.Empty;
        if (refusingSiblings.Count < 2)
        {
            return false;
        }

        List<HashSet<string>> siblingRightSets = [];
        foreach (CachedRoleMatrixCell sibling in refusingSiblings)
        {
            HashSet<string> set = CollectNormalizedDeclaredRights(sibling.Endpoint);
            if (set.Count == 0)
            {
                return false;
            }

            siblingRightSets.Add(set);
        }

        HashSet<string> intersection = new(siblingRightSets[0], StringComparer.OrdinalIgnoreCase);
        for (int i = 1; i < siblingRightSets.Count; i++)
        {
            intersection.IntersectWith(siblingRightSets[i]);
        }

        if (intersection.Count > 0)
        {
            return false;
        }

        divergenceEvidence = string.Join(
            " | ",
            refusingSiblings
                .Take(4)
                .Select((cell, idx) => $"{cell.Endpoint.EndpointId}=[{string.Join(",", siblingRightSets[idx].Take(4))}]"));
        return true;
    }

    internal static bool TryDetectInlineObjectLevelAclGuard(
        MApiSecurityEndpointNode endpoint,
        SecurityProbeCaptureScope scope,
        ILogger? logger,
        out string aclEvidence)
    {
        aclEvidence = string.Empty;

        // Exclude endpoints whose primary purpose is managing roles/permissions/ACLs/policies.
        if (IsRbacOrPermissionManagementRoute(endpoint.Transport.RouteTemplate))
        {
            return false;
        }

        if (TryDetectInlineObjectLevelAclInMethodIl(endpoint, logger, out string ilEvidence))
        {
            aclEvidence = ilEvidence;
            return true;
        }

        if (TryDetectInlineObjectLevelAclInSql(scope, out string sqlEvidence))
        {
            aclEvidence = sqlEvidence;
            return true;
        }

        return false;
    }

    private static bool IsRbacOrPermissionManagementRoute(string? routeTemplate)
    {
        if (string.IsNullOrWhiteSpace(routeTemplate))
        {
            return false;
        }

        string path = routeTemplate.Split('?')[0];
        foreach (string rawSeg in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (rawSeg.StartsWith('{') && rawSeg.EndsWith('}'))
            {
                continue;
            }

            string seg = rawSeg.Trim().ToLowerInvariant();
            if (seg is "role" or "roles" or "permission" or "permissions" or "acl" or "acls"
                or "policy" or "policies" or "claim" or "claims" or "privilege" or "privileges"
                or "rolepermission" or "rolepermissions" or "userrole" or "userroles" or "userpermission" or "userpermissions")
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryDetectInlineObjectLevelAclInSql(
        SecurityProbeCaptureScope scope,
        out string sqlEvidence)
    {
        sqlEvidence = string.Empty;
        if (scope.ExecutedSqlCommands.Count == 0)
        {
            return false;
        }

        HashSet<string> aclTables = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> nonAclTables = new(StringComparer.OrdinalIgnoreCase);

        foreach (string sql in scope.ExecutedSqlCommands)
        {
            if (string.IsNullOrWhiteSpace(sql))
            {
                continue;
            }

            foreach (Match m in SqlAclTableNameRegex.Matches(sql))
            {
                string tbl = m.Groups[1].Value;
                if (!string.IsNullOrWhiteSpace(tbl))
                {
                    aclTables.Add(tbl);
                }
            }

            foreach (Match m in SqlAnyTableNameRegex.Matches(sql))
            {
                string tbl = m.Groups[1].Value;
                if (!string.IsNullOrWhiteSpace(tbl) && !aclTables.Contains(tbl)
                    && !tbl.Contains("Permission", StringComparison.OrdinalIgnoreCase)
                    && !tbl.Contains("Acl", StringComparison.OrdinalIgnoreCase)
                    && !tbl.Contains("AccessControl", StringComparison.OrdinalIgnoreCase))
                {
                    nonAclTables.Add(tbl);
                }
            }
        }

        // Only treat SQL ACL lookup as an object-level ACL guard when it queried an ACL/Permission table
        // alongside at least one distinct business resource table.
        if (aclTables.Count > 0 && nonAclTables.Count > 0)
        {
            sqlEvidence = $"SqlAclTables=[{string.Join(",", aclTables.Take(4))}]; ResourceTables=[{string.Join(",", nonAclTables.Take(4))}]";
            return true;
        }

        return false;
    }

    private static bool TryDetectInlineObjectLevelAclInMethodIl(
        MApiSecurityEndpointNode endpoint,
        ILogger? logger,
        out string ilEvidence)
    {
        ilEvidence = string.Empty;
        MethodInfo? actionMethod = ResolveControllerActionMethod(endpoint);
        if (actionMethod is null)
        {
            return false;
        }

        HashSet<MethodBase> visited = [];
        List<string> aclSignals = [];
        bool hasRefusalSignal = false;
        InspectMethodIlForObjectAcl(actionMethod, depth: 0, maxDepth: 2, visited, aclSignals, ref hasRefusalSignal, logger);

        if (aclSignals.Count == 0)
        {
            return false;
        }

        // Resource-based IAuthorizationService.AuthorizeAsync or explicit object-level ACL helper methods
        // (e.g. IsAuthorized, CanView, AuthorizeEntity) are strong standalone proof; property-level
        // PermissionList reads additionally require a refusal branch (Forbid/403/Unauthorized/NotFound)
        // in the action call chain so plain DTO serialization of a Permissions property is never misclassified.
        bool hasStrongAclCall = aclSignals.Any(static s =>
            s.StartsWith("IAuthorizationService:", StringComparison.Ordinal)
            || s.StartsWith("AclMethod:", StringComparison.Ordinal));

        if (hasStrongAclCall || hasRefusalSignal)
        {
            ilEvidence = string.Join(",", aclSignals.Distinct(StringComparer.Ordinal).Take(4));
            if (hasRefusalSignal)
            {
                ilEvidence = $"{ilEvidence}; HasRefusalBranch=True";
            }

            return true;
        }

        return false;
    }

    private static MethodInfo? ResolveControllerActionMethod(MApiSecurityEndpointNode endpoint)
    {
        string? controllerName = endpoint.Transport.ControllerTypeName;
        string? actionName = endpoint.Transport.ActionMethodName;
        if (string.IsNullOrWhiteSpace(controllerName) || string.IsNullOrWhiteSpace(actionName))
        {
            return null;
        }

        Type? controllerType = EndpointPayloadSynthesizer.ResolveClrType(controllerName);
        if (controllerType is null)
        {
            return null;
        }

        MethodInfo[] candidates = controllerType
            .GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static)
            .Where(m => string.Equals(m.Name, actionName, StringComparison.OrdinalIgnoreCase))
            .ToArray();

        if (candidates.Length == 0)
        {
            return null;
        }

        if (candidates.Length == 1)
        {
            return candidates[0];
        }

        int expectedParamCount = endpoint.Transport.Parameters.Count;
        return candidates
            .OrderBy(m => Math.Abs(m.GetParameters().Length - expectedParamCount))
            .First();
    }

    private static void InspectMethodIlForObjectAcl(
        MethodBase method,
        int depth,
        int maxDepth,
        HashSet<MethodBase> visited,
        List<string> aclSignals,
        ref bool hasRefusalSignal,
        ILogger? logger)
    {
        if (depth > maxDepth || !visited.Add(method))
        {
            return;
        }

        // Unwrap async state machine MoveNext() so async Task<IActionResult> actions are inspected accurately.
        AsyncStateMachineAttribute? asyncAttr = method.GetCustomAttribute<AsyncStateMachineAttribute>();
        if (asyncAttr?.StateMachineType is not null)
        {
            MethodInfo? moveNext = asyncAttr.StateMachineType.GetMethod(
                "MoveNext",
                BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
            if (moveNext is not null)
            {
                InspectMethodIlForObjectAcl(moveNext, depth, maxDepth, visited, aclSignals, ref hasRefusalSignal, logger);
            }
        }

        MethodBody? body;
        try
        {
            body = method.GetMethodBody();
        }
        catch (Exception ex)
        {
            logger?.Debug(
                "[StatefulCrudAttackRunner.RuntimeRoleMatrix] Unable to read IL body for {Method}: {Message}",
                method.Name,
                ex.Message);
            return;
        }

        byte[]? il = body?.GetILAsByteArray();
        if (il is null || il.Length == 0)
        {
            return;
        }

        Module module = method.Module;
        Type[]? genericTypeArgs = method.DeclaringType?.IsGenericType == true
            ? method.DeclaringType.GetGenericArguments()
            : null;
        Type[]? genericMethodArgs = method.IsGenericMethod
            ? method.GetGenericArguments()
            : null;

        (OpCode[] singleByte, OpCode[] multiByte) = IlOpCodeTables.Value;
        int offset = 0;
        while (offset < il.Length)
        {
            byte code = il[offset++];
            OpCode opCode;
            if (code == 0xFE)
            {
                if (offset >= il.Length)
                {
                    break;
                }

                opCode = multiByte[il[offset++]];
            }
            else
            {
                opCode = singleByte[code];
            }

            if (opCode.Value == 0 && code != 0)
            {
                break;
            }

            int operandSize = GetIlOperandSize(opCode, il, offset);
            if (operandSize < 0 || offset + operandSize > il.Length)
            {
                break;
            }

            if (opCode.OperandType is OperandType.InlineMethod or OperandType.InlineField or OperandType.InlineTok)
            {
                int metadataToken = BitConverter.ToInt32(il, offset);
                MemberInfo? member = null;
                try
                {
                    member = module.ResolveMember(metadataToken, genericTypeArgs, genericMethodArgs);
                }
                catch (Exception ex)
                {
                    logger?.Debug(
                        "[StatefulCrudAttackRunner.RuntimeRoleMatrix] Unable to resolve IL token 0x{Token:X8} in {Method}: {Message}",
                        metadataToken,
                        method.Name,
                        ex.Message);
                }

                if (member is MethodBase called)
                {
                    ClassifyCalledMethodForObjectAcl(called, aclSignals, ref hasRefusalSignal);

                    if (depth < maxDepth && ShouldDescendIntoCalledMethod(called))
                    {
                        InspectMethodIlForObjectAcl(called, depth + 1, maxDepth, visited, aclSignals, ref hasRefusalSignal, logger);
                    }
                }
            }

            offset += operandSize;
        }
    }

    private static void ClassifyCalledMethodForObjectAcl(
        MethodBase called,
        List<string> aclSignals,
        ref bool hasRefusalSignal)
    {
        string methodName = called.Name;
        string declaringName = called.DeclaringType?.FullName ?? called.DeclaringType?.Name ?? string.Empty;

        // Refusal signals (403 Forbid / Unauthorized / UnauthorizedAccessException).
        if (string.Equals(methodName, "Forbid", StringComparison.Ordinal)
            || declaringName.Contains("ForbidResult", StringComparison.Ordinal)
            || declaringName.Contains("UnauthorizedAccessException", StringComparison.Ordinal)
            || (string.Equals(methodName, "StatusCode", StringComparison.Ordinal) && declaringName.Contains("Controller", StringComparison.Ordinal)))
        {
            hasRefusalSignal = true;
        }

        // Strong Signal 1: ASP.NET Core resource-based IAuthorizationService.AuthorizeAsync(user, resource, ...).
        if (declaringName.Contains("IAuthorizationService", StringComparison.Ordinal)
            && methodName.StartsWith("Authorize", StringComparison.Ordinal)
            && called.GetParameters().Length >= 3)
        {
            aclSignals.Add($"IAuthorizationService:{methodName}");
            return;
        }

        // Strong Signal 2: Explicit object/entity ACL check methods (e.g. IsAuthorized(user, entity, "View"), CanView(entity, user)).
        if (methodName is "IsAuthorized" or "IsUserAuthorized" or "AuthorizeEntity" or "AuthorizeObject"
            or "HasObjectPermission" or "HasEntityPermission" or "CanView" or "CanRead" or "CanAccess"
            or "CheckObjectAccess" or "CheckEntityPermission" or "EvaluateAcl" or "FilterByPermission"
            || (methodName.Contains("IsAuthorized", StringComparison.OrdinalIgnoreCase)
                && !declaringName.StartsWith("System.", StringComparison.Ordinal))
            || (methodName.Contains("CheckPermission", StringComparison.OrdinalIgnoreCase)
                && !declaringName.StartsWith("System.", StringComparison.Ordinal))
            || (methodName.Contains("HasPermission", StringComparison.OrdinalIgnoreCase)
                && called.GetParameters().Length >= 2
                && !declaringName.StartsWith("System.", StringComparison.Ordinal)))
        {
            aclSignals.Add($"AclMethod:{called.DeclaringType?.Name}.{methodName}");
            return;
        }

        // Signal 3: Reading a per-entity PermissionList / ViewPermissions / Acl property on a non-RBAC domain entity.
        if (methodName.StartsWith("get_", StringComparison.Ordinal))
        {
            string propName = methodName[4..];
            bool isAclProperty = propName.Contains("PermissionList", StringComparison.OrdinalIgnoreCase)
                || propName.Contains("ViewPermission", StringComparison.OrdinalIgnoreCase)
                || propName.Contains("ReadPermission", StringComparison.OrdinalIgnoreCase)
                || propName.Contains("AccessControl", StringComparison.OrdinalIgnoreCase)
                || propName.Contains("Acl", StringComparison.OrdinalIgnoreCase)
                || propName.Contains("AllowedUsers", StringComparison.OrdinalIgnoreCase)
                || propName.Contains("AllowedRoles", StringComparison.OrdinalIgnoreCase)
                || (string.Equals(propName, "Permissions", StringComparison.OrdinalIgnoreCase)
                    && !declaringName.Contains("Role", StringComparison.OrdinalIgnoreCase)
                    && !declaringName.Contains("User", StringComparison.OrdinalIgnoreCase)
                    && !declaringName.Contains("Permission", StringComparison.OrdinalIgnoreCase)
                    && !declaringName.Contains("Account", StringComparison.OrdinalIgnoreCase)
                    && !declaringName.Contains("Claim", StringComparison.OrdinalIgnoreCase));

            if (isAclProperty)
            {
                aclSignals.Add($"AclProperty:{called.DeclaringType?.Name}.{propName}");
            }
        }
    }

    private static bool ShouldDescendIntoCalledMethod(MethodBase called)
    {
        if (called.IsAbstract || called is ConstructorInfo)
        {
            return false;
        }

        string? asmName = called.DeclaringType?.Assembly.GetName().Name;
        if (string.IsNullOrWhiteSpace(asmName))
        {
            return false;
        }

        return !asmName.StartsWith("System", StringComparison.OrdinalIgnoreCase)
            && !asmName.StartsWith("Microsoft", StringComparison.OrdinalIgnoreCase)
            && !asmName.StartsWith("Newtonsoft", StringComparison.OrdinalIgnoreCase)
            && !asmName.StartsWith("Serilog", StringComparison.OrdinalIgnoreCase)
            && !asmName.StartsWith("AutoMapper", StringComparison.OrdinalIgnoreCase)
            && (!asmName.StartsWith("Muonroi.SecurityTesting", StringComparison.OrdinalIgnoreCase)
                || asmName.EndsWith(".Tests", StringComparison.OrdinalIgnoreCase));
    }

    private static (OpCode[] SingleByte, OpCode[] MultiByte) BuildIlOpCodeTables()
    {
        OpCode[] singleByte = new OpCode[256];
        OpCode[] multiByte = new OpCode[256];
        foreach (FieldInfo field in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
        {
            if (field.GetValue(null) is not OpCode op)
            {
                continue;
            }

            ushort val = unchecked((ushort)op.Value);
            if (val < 256)
            {
                singleByte[val] = op;
            }
            else if ((val & 0xFF00) == 0xFE00)
            {
                multiByte[val & 0xFF] = op;
            }
        }

        return (singleByte, multiByte);
    }

    private static int GetIlOperandSize(OpCode opCode, byte[] il, int offset) => opCode.OperandType switch
    {
        OperandType.InlineNone => 0,
        OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
        OperandType.InlineVar => 2,
        OperandType.InlineBrTarget or OperandType.InlineField or OperandType.InlineI
            or OperandType.InlineMethod or OperandType.InlineSig or OperandType.InlineString
            or OperandType.InlineTok or OperandType.InlineType or OperandType.ShortInlineR => 4,
        OperandType.InlineI8 or OperandType.InlineR => 8,
        OperandType.InlineSwitch => offset + 4 <= il.Length
            ? 4 + (BitConverter.ToInt32(il, offset) * 4)
            : -1,
        _ => -1
    };
}
