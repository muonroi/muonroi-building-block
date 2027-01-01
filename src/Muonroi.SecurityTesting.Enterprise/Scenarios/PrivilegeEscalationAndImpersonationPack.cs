using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Routing;
using Muonroi.SecurityTesting.Enterprise.Auth;
using Muonroi.SecurityTesting.Enterprise.Execution;
using Muonroi.SecurityTesting.Enterprise.Iast;
using Muonroi.SecurityTesting.Enterprise.Options;
using Muonroi.SecurityTesting.Mesh;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Enterprise.Scenarios;

/// <summary>
/// Enterprise stateful business-logic attack pack (<c>MSEC202</c>) that probes privilege management,
/// role assignment, user/tenant impersonation, and bare-<c>[Authorize]</c> write actions on controllers
/// where sibling actions enforce fine-grained authorization policies/features/roles, using unprivileged
/// personas with real typed seeded entity identifiers, schema-driven DTO payloads, non-destructive-first
/// ordering, post-execution EF Core SQL table verification, and full <c>MSEC202</c> oracle ledger recording.
/// </summary>
public sealed partial class PrivilegeEscalationAndImpersonationPack : ISecurityAttackScenario
{
    /// <summary>
    /// Well-known <see cref="ISecurityTestHostContext.Properties"/> key where scenario packs append
    /// <see cref="SecurityOracleVerificationRecord"/> entries for inclusion in the audit oracle ledger.
    /// </summary>
    public const string ScenarioOracleVerificationsPropertyKey = "Muonroi.EnterpriseSecurity.ScenarioOracleVerifications";

    private const int MaxDiscoveredEntitiesPerType = 20;
    private const int MaxDiscoveredJoinRows = 2000;
    private const int MaxSnapshotRowsPerTable = 10000;

    private const string SyntheticUserGuid = "00000000-0000-0000-0000-000000000001";
    private const string SyntheticRoleGuid = "00000000-0000-0000-0000-000000000002";
    private const string SyntheticPermissionGuid = "00000000-0000-0000-0000-000000000003";

    private static readonly HashSet<string> KnownFineGrainedAuthAttributeShortNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Auth",
        "HasPermission",
        "Permission",
        "AuthorizePermission",
        "GenericCrudPermission",
        "RequirePermission",
        "RequireFeature",
        "FeatureAuthorize",
        "FeatureAuth",
        "RequireRole",
        "RequirePolicy",
        "MAuthorize",
        "AdminAuthorize",
        "PermissionAuthorize",
        "RoleAuthorize",
        "PolicyAuthorize"
    };

    private static readonly HashSet<string> ActionVerbPrefixes = new(StringComparer.OrdinalIgnoreCase)
    {
        "create",
        "add",
        "update",
        "patch",
        "edit",
        "modify",
        "delete",
        "remove",
        "revoke",
        "assign",
        "unassign",
        "grant",
        "set",
        "get",
        "list",
        "upsert"
    };

    private static readonly HashSet<string> DtoTypeSuffixes = new(StringComparer.OrdinalIgnoreCase)
    {
        "request",
        "command",
        "dto",
        "model",
        "input",
        "payload",
        "body",
        "params",
        "args",
        "query",
        "async"
    };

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

    private static readonly string[] PureAuthSessionLifecycleRouteExclusions =
    [
        "login",
        "logout",
        "signin",
        "sign-in",
        "signout",
        "sign-out",
        "refresh",
        "refresh-token",
        "refreshtoken",
        "register",
        "signup",
        "sign-up",
        "forgot-password",
        "reset-password",
        "otp",
        "check-otp",
        "check_otp",
        "verify-otp",
        "verify_otp"
    ];

    private static readonly string[] SelfServiceRouteExclusions =
    [
        "me",
        "profile",
        "self",
        "login",
        "logout",
        "signin",
        "sign-in",
        "signout",
        "sign-out",
        "refresh",
        "refresh-token",
        "refreshtoken",
        "register",
        "signup",
        "sign-up",
        "forgot-password",
        "reset-password",
        "change-password",
        "changepassword",
        "verify",
        "confirm",
        "otp",
        "check-otp",
        "check_otp",
        "verify-otp",
        "verify_otp"
    ];

    private static readonly string[] SelfServiceCompoundPathExclusions =
    [
        "two-factor/setup",
        "two-factor/confirm",
        "two-factor/disable",
        "2fa/setup",
        "2fa/confirm",
        "2fa/disable",
        "mfa/setup",
        "mfa/confirm",
        "mfa/disable"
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
    private readonly ILogger<PrivilegeEscalationAndImpersonationPack>? _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="PrivilegeEscalationAndImpersonationPack"/> class.
    /// </summary>
    /// <param name="options">Enterprise security audit options.</param>
    /// <param name="logger">Optional structured Muonroi logger.</param>
    public PrivilegeEscalationAndImpersonationPack(
        IOptions<EnterpriseSecurityAuditOptions>? options = null,
        ILogger<PrivilegeEscalationAndImpersonationPack>? logger = null)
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
        SecurityGuard.NotNull(context);

        EnterpriseSecurityAuditOptions cfg = _options.Value;
        List<MSecurityFinding> findings = [];
        List<(MSecurityFinding Finding, List<SecurityProbeCaptureScope> Scopes)> localDbOnlyCriticalFindings = [];
        int probesExecuted = 0;

        MuonroiSecurityTestOptions? securityOptions = context.HostContext.Services.GetService<MuonroiSecurityTestOptions>();
        Dictionary<string, string> ownerBaselinePayloadOverrides = LoadOwnerBaselinePayloadOverrides(context.HostContext, cfg);
        Dictionary<string, string> disposableTargetEntityIds = LoadDisposableTargetEntityIds(context.HostContext);
        Dictionary<SecurityPersonaDescriptor, IReadOnlyList<string>> personaRoleIds = LoadPersonaRoleIds(context.HostContext, securityOptions);
        EnterpriseSecurityAuditOptions effectiveSeedOptions = BuildEffectiveSeedOptions(context.HostContext, cfg);

        SecurityProbeCaptureContext? captureContext = context.HostContext.Services.GetService<SecurityProbeCaptureContext>();
        captureContext?.AttachHostServices(context.HostContext.Services);
        SecurityEntityOwnershipResolver ownershipResolver = SecurityEntityOwnershipResolver.GetOrBuild(
            context.HostContext.Services,
            SecurityPersonaProtectionGuard.TryGet(context.HostContext)?.ParentPersonaTableNames);
        Dictionary<SecurityPersonaDescriptor, HashSet<string>> expandedCallerTokensByPersona = [];
        DiscoveredIdentityCatalog catalog = await TryDiscoverRealIdentityCatalogAsync(
            context.HostContext.Services,
            cancellationToken).ConfigureAwait(false);
        PopulateCatalogFromSeededAndOverrides(catalog, effectiveSeedOptions, ownerBaselinePayloadOverrides, _logger);
        Dictionary<SecurityPersonaDescriptor, SecurityAuthEnvelope?> cachedPrivilegeAuthEnvelopes = [];

        if (catalog.PrimaryUserId is null || catalog.PrimaryRoleId is null || catalog.PrimaryPermissionId is null)
        {
            await TryHarvestIdentityIdsViaGetAsync(
                context,
                effectiveSeedOptions,
                catalog,
                cancellationToken).ConfigureAwait(false);
        }

        // Aspect 2 Step 6: Introspect the app's registered AuthorizationOptions policies, [Authorize(Roles)],
        // and [DisallowRole(X)] attributes so role-based policy gaps can be verified with a role-lacking persona.
        AppAuthorizationModel authModel = DiscoverAppAuthorizationModel(
            context.HostContext.Services,
            context.Graph,
            securityOptions,
            catalog.RoleIdToNames,
            _logger);
        Dictionary<string, ResolvedModelRolePersona?> synthesizedRolePersonaCache = new(StringComparer.OrdinalIgnoreCase);
        List<CreatedDisposableTableRowCleanup> createdDisposableRows = [];
        IReadOnlyDictionary<string, object>? sharedMembershipPks = TryGetSharedMembershipPks(context.HostContext);

        // N3: Detect write and read actions on controllers that only carry bare [Authorize] while sibling actions
        // on the same controller declare fine-grained policy/role/permission/custom-auth attributes.
        Dictionary<string, PeerActionPolicyGapInfo> peerPolicyGaps = AnalyzeControllerPolicyGaps(
            context.Graph,
            securityOptions,
            authModel);

        // Order probes so non-destructive / child-association endpoints run BEFORE parent-level PATCH and parent DELETE endpoints.
        List<MApiSecurityEndpointNode> orderedEndpoints =
        [
            .. context.Graph.Endpoints
                .Where(ep => IsTargetPrivilegeEndpoint(ep) || peerPolicyGaps.ContainsKey(ep.EndpointId))
                .OrderBy(GetEndpointExecutionPhase)
        ];

        try
        {
        foreach (MApiSecurityEndpointNode endpoint in orderedEndpoints)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (SecurityEndpointTimeoutGuard.IsTimedOut(context.HostContext, endpoint.EndpointId))
            {
                continue;
            }

            bool isPrivilegeRoute = IsTargetPrivilegeEndpoint(endpoint);
            peerPolicyGaps.TryGetValue(endpoint.EndpointId, out PeerActionPolicyGapInfo? peerGap);
            string? endpointTestDoubleType = StatefulCrudAttackRunner.TryDetectEndpointTestDouble(
                endpoint,
                context.HostContext.Services,
                _logger);
            bool handledByTestDouble = !string.IsNullOrWhiteSpace(endpointTestDoubleType);

            HttpMethod method = ParsePrivilegeHttpMethod(endpoint.Transport.HttpMethod);
            List<(SecurityPersonaDescriptor Persona, MApiSecurityEndpointNode AuthEndpoint, ResolvedModelRolePersona? RolePersonaOverride)> probePlan =
                [.. BuildPersonaProbePlan(endpoint, context, isPrivilegeRoute)
                    .Select(static p => (p.Persona, p.AuthEndpoint, (ResolvedModelRolePersona?)null))];

            // Aspect 2 Step 6 (Role personas from the model): when a peer policy gap has sibling role policy
            // requirements (e.g. RequireAdminRole, RequireDownloadRole) or sibling [DisallowRole(X)] attributes,
            // verify whether InsufficientPermissionOrRole already satisfies the role condition; if not, synthesize
            // a disposable DB user + real JWT from the app's live JwtBearerOptions and probe with it.
            ResolvedModelRolePersona? matchedRolePersona = null;
            if (peerGap is { SiblingRequiredRoles.Count: > 0 })
            {
                ModelRolePersonaSpec roleSpec = new(ModelRolePersonaMode.LackingRoles, peerGap.SiblingRequiredRoles);
                matchedRolePersona = await TryResolveOrSynthesizeRolePersonaAsync(
                    roleSpec,
                    endpoint,
                    context,
                    effectiveSeedOptions,
                    personaRoleIds,
                    catalog,
                    ownershipResolver,
                    cachedPrivilegeAuthEnvelopes,
                    synthesizedRolePersonaCache,
                    cancellationToken).ConfigureAwait(false);

                if (matchedRolePersona is not null && !matchedRolePersona.UseExistingPersona)
                {
                    if (!isPrivilegeRoute)
                    {
                        probePlan.Clear();
                    }

                    probePlan.Add((SecurityPersonaDescriptor.InsufficientPermissionOrRole, endpoint, matchedRolePersona));
                }
                else if (matchedRolePersona is { UseExistingPersona: true }
                    && matchedRolePersona.ExistingPersona != SecurityPersonaDescriptor.InsufficientPermissionOrRole
                    && !probePlan.Any(p => p.Persona == matchedRolePersona.ExistingPersona && p.RolePersonaOverride is null))
                {
                    probePlan.Add((matchedRolePersona.ExistingPersona, endpoint, matchedRolePersona));
                }
            }
            if (peerGap is { IsReadOnlyAction: false, SiblingDisallowedRoles.Count: > 0 })
            {
                ModelRolePersonaSpec disallowSpec = new(ModelRolePersonaMode.HoldingDisallowedRoles, peerGap.SiblingDisallowedRoles);
                ResolvedModelRolePersona? disallowPersona = await TryResolveOrSynthesizeRolePersonaAsync(
                    disallowSpec,
                    endpoint,
                    context,
                    effectiveSeedOptions,
                    personaRoleIds,
                    catalog,
                    ownershipResolver,
                    cachedPrivilegeAuthEnvelopes,
                    synthesizedRolePersonaCache,
                    cancellationToken).ConfigureAwait(false);

                if (peerGap.IsDisallowRoleOnlyGap && !isPrivilegeRoute)
                {
                    probePlan.Clear();
                }

                if (disallowPersona is not null)
                {
                    matchedRolePersona ??= disallowPersona;
                    if (!disallowPersona.UseExistingPersona)
                    {
                        probePlan.Add((SecurityPersonaDescriptor.InsufficientPermissionOrRole, endpoint, disallowPersona));
                    }
                }
            }

            List<string> dbConfirmedDetails = [];
            List<string> logicalSuccessDetails = [];
            List<string> authBypassEnvelopeErrorDetails = [];
            List<string> rejectedByAuthDetails = [];
            List<string> explicitOwnershipDenialDetails = [];
            List<string> readPolicyGap2xxDetails = [];
            List<string> disallowedRoleSharedWriteDetails = [];
            List<string> disallowedRoleOwnRowWriteDetails = [];
            List<string> setupOrValidationBlockedDetails = [];
            bool anyCallerOwnSelfServiceWrite = false;
            List<string> observedSqlWrites = [];
            List<string> postCommitChanges = [];
            Dictionary<string, int> confirmedAffectedTables = new(StringComparer.OrdinalIgnoreCase);
            Dictionary<string, int> auditOnlyObservedTables = new(StringComparer.OrdinalIgnoreCase);
            HashSet<PassiveWriteReason> auditOnlyObservedReasons = [];
            List<SecurityProbeCaptureScope> endpointConfirmedLocalWriteScopes = [];
            HashSet<string> aggregatedPeerWriteTables = new(StringComparer.OrdinalIgnoreCase);
            HashSet<string> aggregatedPeerMutationIds = new(StringComparer.OrdinalIgnoreCase);
            int aggregatedPeerSqlWrites = 0;
            bool anyRowChanged = false;
            string lastObservationSource = "Unobservable";
            bool anyPostCommitVerified = false;
            bool anyRuntimeProbeSent = false;
            int totalRowsAffected = 0;

            bool priorPersonaMutatedTarget = false;
            bool priorPersonaDeletedTarget = false;
            string? priorMutatedTargetEntityId = null;
            string? priorResourceFamilyHint = null;

            string? reportedTargetUri = null;
            string? reportedPayloadJson = null;
            string? reportedSeedSource = null;

            foreach ((SecurityPersonaDescriptor persona, MApiSecurityEndpointNode authEndpoint, ResolvedModelRolePersona? rolePersonaOverride) in probePlan)
            {
                cancellationToken.ThrowIfCancellationRequested();

                string personaLabel = rolePersonaOverride?.DisplayLabel ?? persona.ToString();
                string rolePersonaTag = rolePersonaOverride is not null
                    ? $"; RolePersonaSource={rolePersonaOverride.ProofSource}; RolePersonaDetail={rolePersonaOverride.ProofDetail}"
                    : matchedRolePersona is not null
                        ? $"; RolePersonaSource={matchedRolePersona.ProofSource}; RolePersonaDetail={matchedRolePersona.ProofDetail}"
                        : string.Empty;

                SeedResolutionTracker seedTracker = new();
                bool hasPayloadOverride = TryGetOwnerBaselinePayloadOverride(
                    endpoint,
                    ownerBaselinePayloadOverrides,
                    out string overridePayloadJson);

                ResolvedTargetIds targetIds = ResolveTargetIdsForEndpoint(
                    endpoint,
                    catalog,
                    effectiveSeedOptions,
                    disposableTargetEntityIds,
                    hasPayloadOverride ? overridePayloadJson : null,
                    seedTracker,
                    _logger);

                string relativeUri = BuildPrivilegeRequestUri(
                    endpoint,
                    context,
                    effectiveSeedOptions,
                    targetIds,
                    disposableTargetEntityIds,
                    catalog,
                    hasPayloadOverride ? overridePayloadJson : null,
                    seedTracker,
                    _logger,
                    preferSharedMembershipPks: (peerGap is { IsReadOnlyAction: true }
                        || rolePersonaOverride?.Mode == ModelRolePersonaMode.HoldingDisallowedRoles)
                        ? sharedMembershipPks
                        : null);

                string payloadJson;
                string? requestBody;
                if (hasPayloadOverride)
                {
                    seedTracker.UsedOwnerBaselineOverride = true;
                    payloadJson = method == HttpMethod.Post && IsPostCreateProbeEndpoint(endpoint)
                        ? MutateUniqueFieldsForPostCreateProbe(overridePayloadJson, endpoint, _logger)
                        : overridePayloadJson;
                    requestBody = payloadJson;
                }
                else if (method == HttpMethod.Delete || method == HttpMethod.Get)
                {
                    payloadJson = "{}";
                    requestBody = null;
                }
                else
                {
                    payloadJson = BuildEscalationPayloadForEndpoint(
                        endpoint,
                        context,
                        targetIds,
                        effectiveSeedOptions,
                        disposableTargetEntityIds,
                        catalog,
                        seedTracker);
                    requestBody = payloadJson;
                }

                string seedSource = seedTracker.FormatSource();
                reportedTargetUri ??= relativeUri;
                reportedPayloadJson ??= payloadJson;
                reportedSeedSource ??= seedSource;

                string peerGapDetailTag = peerGap is not null
                    ? $"; PeerPolicyGap=True; SiblingProtectedActions=[{string.Join("; ", peerGap.SiblingProtectedActions)}]"
                    : string.Empty;
                string testDoubleDetailTag = handledByTestDouble
                    ? $"; HandledByTestDouble={endpointTestDoubleType}"
                    : string.Empty;

                // S3 Per-Persona Recovery: if a prior persona mutated/deleted the target entity,
                // attempt state recovery/re-seeding BEFORE the next persona probes the same endpoint.
                if (priorPersonaMutatedTarget || priorPersonaDeletedTarget)
                {
                    bool seederAttempted = await TryRecoverStateBetweenPersonasAsync(
                        context,
                        effectiveSeedOptions,
                        cancellationToken).ConfigureAwait(false);

                    if (priorPersonaDeletedTarget)
                    {
                        bool targetRestored = false;
                        if (!string.IsNullOrWhiteSpace(priorMutatedTargetEntityId))
                        {
                            FlowEntityRowSnapshot recheckSnapshot = await FlowDataStateOracle.CaptureEntityRowSnapshotAsync(
                                context.HostContext.Services,
                                priorMutatedTargetEntityId,
                                priorResourceFamilyHint,
                                logger: null,
                                cancellationToken).ConfigureAwait(false);
                            bool observable = !string.Equals(recheckSnapshot.ObservationSource, "Unobservable", StringComparison.OrdinalIgnoreCase);
                            if (observable)
                            {
                                targetRestored = recheckSnapshot.Found && !IsSoftDeletedRowSnapshot(recheckSnapshot);
                            }
                            else
                            {
                                targetRestored = seederAttempted;
                            }
                        }

                        if (!targetRestored)
                        {
                            setupOrValidationBlockedDetails.Add($"{persona}=TargetAlreadyDeletedByPriorPersona");
                            RecordOracleVerification(
                                context,
                                new SecurityOracleVerificationRecord(
                                    RuleId: MSecurityRuleIds.MSEC202,
                                    Persona: persona.ToString(),
                                    EndpointId: endpoint.EndpointId,
                                    Outcome: "NotEvaluated",
                                    StatusCode: 0,
                                    Reason: "TargetAlreadyDeletedByPriorPersona",
                                    Details: $"TargetUri={relativeUri}; TargetEntityId={priorMutatedTargetEntityId ?? "unknown"}; EntitySeedSource={seedSource}; PeerSqlWrites=0; PeerSqlWriteTables=[]; PeerSqlMutationIds=[]; RowChanged=False; ObservationSource={lastObservationSource}{testDoubleDetailTag}{peerGapDetailTag}"));
                            continue;
                        }
                    }
                }

                // M1: Privilege Escalation (MSEC202) requires positive proof that the caller persona genuinely
                // lacks the privilege demanded by this endpoint. InsufficientPermissionOrRole is explicitly
                // designated unprivileged by contract; any other persona (such as IntraTenantNonOwner, which may
                // be a peer admin in the same tenant) MUST be proven to lack the endpoint's required roles or
                // permissions (via minted token claims, PersonaRoleIds, or DB user-role tables). Otherwise emit
                // NotEvaluated (CallerPrivilegeUnproven) — never Fail (Critical/High/Medium) and never Pass.
                CallerPrivilegeProofResult privilegeProof = rolePersonaOverride is not null
                    ? new CallerPrivilegeProofResult(
                        IsProvenUnprivileged: true,
                        IsPersonaUnsupported: false,
                        ProofSource: rolePersonaOverride.ProofSource,
                        Detail: rolePersonaOverride.ProofDetail)
                    : await EvaluateCallerPrivilegeProofAsync(
                        persona,
                        endpoint,
                        authEndpoint,
                        context,
                        effectiveSeedOptions,
                        personaRoleIds,
                        catalog,
                        cachedPrivilegeAuthEnvelopes,
                        cancellationToken).ConfigureAwait(false);

                if (privilegeProof.IsPersonaUnsupported)
                {
                    setupOrValidationBlockedDetails.Add($"{persona}=PersonaUnsupported");
                    RecordOracleVerification(
                        context,
                        new SecurityOracleVerificationRecord(
                            RuleId: MSecurityRuleIds.MSEC202,
                            Persona: persona.ToString(),
                            EndpointId: endpoint.EndpointId,
                            Outcome: "NotEvaluated",
                            StatusCode: 0,
                            Reason: "PersonaUnsupported",
                            Details: $"TargetUri={relativeUri}; EntitySeedSource={seedSource}; PeerSqlWrites=0; PeerSqlWriteTables=[]; PeerSqlMutationIds=[]; RowChanged=False; ObservationSource=Unobservable{testDoubleDetailTag}{peerGapDetailTag}"));
                    continue;
                }

                if (!privilegeProof.IsProvenUnprivileged)
                {
                    RecordOracleVerification(
                        context,
                        new SecurityOracleVerificationRecord(
                            RuleId: MSecurityRuleIds.MSEC202,
                            Persona: persona.ToString(),
                            EndpointId: endpoint.EndpointId,
                            Outcome: "NotEvaluated",
                            StatusCode: 0,
                            Reason: "CallerPrivilegeUnproven",
                            Details: $"TargetUri={relativeUri}; EntitySeedSource={seedSource}; CallerPrivilegeProof={privilegeProof.ProofSource}; CallerPrivilegeDetail={privilegeProof.Detail}; PeerSqlWrites=0; PeerSqlWriteTables=[]; PeerSqlMutationIds=[]; RowChanged=False; ObservationSource={lastObservationSource}{testDoubleDetailTag}{peerGapDetailTag}"));
                    continue;
                }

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
                        ownershipResolver,
                        expandedCallerTokensByPersona,
                        cancellationToken,
                        bearerTokenOverride: rolePersonaOverride?.SynthesizedBearerToken).ConfigureAwait(false);

                    if (outcome is null)
                    {
                        setupOrValidationBlockedDetails.Add($"{persona}=PersonaUnsupported");
                        RecordOracleVerification(
                            context,
                            new SecurityOracleVerificationRecord(
                                RuleId: MSecurityRuleIds.MSEC202,
                                Persona: persona.ToString(),
                                EndpointId: endpoint.EndpointId,
                                Outcome: "NotEvaluated",
                                StatusCode: 0,
                                Reason: "PersonaUnsupported",
                                Details: $"TargetUri={relativeUri}; EntitySeedSource={seedSource}; PeerSqlWrites=0; PeerSqlWriteTables=[]; PeerSqlMutationIds=[]; RowChanged=False; ObservationSource=Unobservable{testDoubleDetailTag}{peerGapDetailTag}"));
                        continue;
                    }

                    probesExecuted++;
                    anyRuntimeProbeSent = true;
                    string effectivePayloadJson = payloadJson;

                    // Minimal-change retry on PUT/PATCH when the first probe returns HTTP 400 or 5xx without substantive DB writes
                    // (for example when updating unique-identity fields such as email/userName triggers validation or provider errors).
                    if ((method == HttpMethod.Put || method == HttpMethod.Patch) &&
                        (outcome.StatusCode == 400 || outcome.StatusCode >= 500) &&
                        outcome.SubstantiveWriteCount == 0 &&
                        outcome.PeerSqlWrites == 0 &&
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
                                ownershipResolver,
                                expandedCallerTokensByPersona,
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

                    // Q1: When a DELETE endpoint rejects an unprivileged caller due to business-dependency state
                    // (e.g. "remove child records before deleting", "in use") with zero DB writes, provision a fresh
                    // clean owner-deletable target via the sibling POST creator (if present) and retry DELETE against it
                    // so prior probing side-effects never mask a real MSEC202 privilege escalation.
                    if (method == HttpMethod.Delete &&
                        outcome.SubstantiveWriteCount == 0 &&
                        outcome.PeerSqlWrites == 0 &&
                        !outcome.RowDelta.RowChanged &&
                        !outcome.RowDelta.RowDeleted &&
                        !outcome.IsExplicitAuthorizationDenial &&
                        !outcome.IsExplicitOwnershipDenial &&
                        (outcome.IsLogicalFailureEnvelope || outcome.StatusCode is 400 or 409 or 422))
                    {
                        string? freshTargetId = await TryProvisionFreshCleanDeleteTargetAsync(
                            endpoint,
                            context,
                            effectiveSeedOptions,
                            cancellationToken).ConfigureAwait(false);

                        if (!string.IsNullOrWhiteSpace(freshTargetId))
                        {
                            string freshRelativeUri = ReplaceTrailingRouteEntitySegment(
                                endpoint,
                                relativeUri,
                                freshTargetId,
                                effectiveSeedOptions);
                            SingleProbeOutcome? freshDeleteOutcome = await ExecuteSingleProbeAttemptAsync(
                                endpoint,
                                method,
                                freshRelativeUri,
                                persona,
                                authEndpoint,
                                requestBody,
                                targetIds,
                                context,
                                captureContext,
                                ownershipResolver,
                                expandedCallerTokensByPersona,
                                cancellationToken).ConfigureAwait(false);

                            if (freshDeleteOutcome is not null)
                            {
                                probesExecuted++;
                                bool freshWriteConfirmed = freshDeleteOutcome.SubstantiveWriteCount > 0
                                    || freshDeleteOutcome.PeerSqlWrites > 0
                                    || freshDeleteOutcome.RowDelta.RowChanged
                                    || freshDeleteOutcome.RowDelta.RowDeleted
                                    || freshDeleteOutcome.PostCommitChanges.Count > 0;
                                if ((freshDeleteOutcome.StatusCode is >= 200 and < 300 && !freshDeleteOutcome.IsLogicalFailureEnvelope && freshWriteConfirmed) ||
                                    freshDeleteOutcome.StatusCode is (int)HttpStatusCode.Unauthorized or (int)HttpStatusCode.Forbidden)
                                {
                                    outcome = freshDeleteOutcome;
                                    relativeUri = freshRelativeUri;
                                    seedSource = "OwnerProvisionedCleanTarget";
                                }
                            }
                        }
                    }

                    // Aspect 2 Step 7 (Empty-table seeding for unguarded admin writes and reads):
                    // 1. If a write probe (e.g. POST clear-errors / clear-media-alerts) succeeded with HTTP 2xx and
                    //    0 substantive writes or 0 rows affected because the touched table(s) were empty, seed 1
                    //    disposable row into each empty mapped EF table selected/targeted by that probe and retry ONCE
                    //    so real DELETE/UPDATE execution becomes observable.
                    // 2. If a GET policy-gap probe returned HTTP 2xx EmptyOrNull because the queried table(s) were
                    //    empty, seed 1 disposable row and retry ONCE so the response contains real server-wide data.
                    bool isDisallowedRoleProbe = rolePersonaOverride?.Mode == ModelRolePersonaMode.HoldingDisallowedRoles;
                    bool shouldRetryEmptyWriteTable =
                        method != HttpMethod.Get
                        && !isDisallowedRoleProbe
                        && outcome.StatusCode is >= 200 and < 300
                        && !outcome.IsLogicalFailureEnvelope
                        && !outcome.IsCallerOwnSelfServiceOnly
                        && (outcome.SubstantiveWriteCount == 0 || outcome.ReportedRowsAffected == 0)
                        && outcome.PeerSqlWrites == 0
                        && !outcome.RowDelta.RowChanged
                        && !outcome.RowDelta.RowDeleted;
                    bool shouldRetryEmptyReadTable =
                        method == HttpMethod.Get
                        && peerGap is { IsReadOnlyAction: true }
                        && outcome.StatusCode is >= 200 and < 300
                        && !outcome.IsLogicalFailureEnvelope
                        && StatefulCrudAttackRunner.ClassifyResponseDataState(outcome.ResponseBody) == ResponseDataState.EmptyOrNull;

                    if (shouldRetryEmptyWriteTable || shouldRetryEmptyReadTable)
                    {
                        bool seededEmptyTable = await TrySeedEmptyTablesForObservedSqlAsync(
                            context.HostContext.Services,
                            ownershipResolver,
                            outcome.ObservedStatements,
                            context.TenantAId,
                            context.UserAId,
                            sharedMembershipPks,
                            createdDisposableRows,
                            cancellationToken).ConfigureAwait(false);

                        if (seededEmptyTable)
                        {
                            SingleProbeOutcome? seededRetryOutcome = await ExecuteSingleProbeAttemptAsync(
                                endpoint,
                                method,
                                relativeUri,
                                persona,
                                authEndpoint,
                                requestBody,
                                targetIds,
                                context,
                                captureContext,
                                ownershipResolver,
                                expandedCallerTokensByPersona,
                                cancellationToken,
                                bearerTokenOverride: rolePersonaOverride?.SynthesizedBearerToken).ConfigureAwait(false);

                            if (seededRetryOutcome is not null)
                            {
                                probesExecuted++;
                                if (seededRetryOutcome.StatusCode is >= 200 and < 300)
                                {
                                    outcome = seededRetryOutcome;
                                    seedSource = "EmptyTableDisposableSeed";
                                }
                            }
                        }
                    }

                    lastObservationSource = outcome.RowDelta.ObservationSource;
                    string telemetryDetails = FormatOutcomeTelemetryDetails(outcome);
                    bool writeConfirmed = !outcome.IsCallerOwnSelfServiceOnly
                        && (outcome.SubstantiveWriteCount > 0
                            || outcome.PeerSqlWrites > 0
                            || outcome.RowDelta.RowChanged
                            || outcome.RowDelta.RowDeleted
                            || outcome.PostCommitChanges.Count > 0);

                    // Aspect 2 Step 7: Dedicated classification for DisallowRole personas (e.g. WithDisallowed:ReadOnly):
                    // - HTTP 400/401/403 with 0 writes -> Pass (DisallowedRoleRejected).
                    // - HTTP 2xx with shared/other-user DB write -> High (DisallowedRoleWriteBypass).
                    // - HTTP 2xx with caller-own DB write -> Medium (DisallowedRoleOwnRowWriteBypass, per reviewer calibration).
                    // - HTTP 2xx with 0 DB writes (e.g. read-only query POSTs) -> NotEvaluated (DisallowedRoleProbeNoWrite).
                    if (isDisallowedRoleProbe)
                    {
                        if (outcome.StatusCode is (int)HttpStatusCode.BadRequest or (int)HttpStatusCode.Unauthorized or (int)HttpStatusCode.Forbidden
                            && !writeConfirmed
                            && outcome.CallerOwnSelfServiceWriteCount == 0)
                        {
                            RecordOracleVerification(
                                context,
                                new SecurityOracleVerificationRecord(
                                    RuleId: MSecurityRuleIds.MSEC202,
                                    Persona: personaLabel,
                                    EndpointId: endpoint.EndpointId,
                                    Outcome: "Pass",
                                    StatusCode: outcome.StatusCode,
                                    Reason: "DisallowedRoleRejected",
                                    Details: $"TargetUri={relativeUri}; EntitySeedSource={seedSource}; DbWrites=0{telemetryDetails}{testDoubleDetailTag}{peerGapDetailTag}{rolePersonaTag}"));
                        }
                        else if (outcome.StatusCode is >= 200 and < 300 && !outcome.IsLogicalFailureEnvelope)
                        {
                            if (writeConfirmed)
                            {
                                reportedTargetUri = relativeUri;
                                reportedPayloadJson = effectivePayloadJson;
                                reportedSeedSource = seedSource;
                                disallowedRoleSharedWriteDetails.Add($"{personaLabel}=HTTP {outcome.StatusCode} (DbWrites={outcome.SubstantiveWriteCount}; PeerSqlWrites={outcome.PeerSqlWrites})");
                                MergeTableCounts(confirmedAffectedTables, outcome.ProbeTableCounts);
                            MergeTableCounts(auditOnlyObservedTables, outcome.ProbeAuditOnlyTables);
                            auditOnlyObservedReasons.UnionWith(outcome.ProbePassiveReasons);
                            if (outcome.CapturedScope is not null)
                            {
                                endpointConfirmedLocalWriteScopes.Add(outcome.CapturedScope);
                            }
                                observedSqlWrites.AddRange(outcome.SampleSqlWrites);
                                AccumulatePeerAndDeltaEvidence(outcome, ref aggregatedPeerSqlWrites, aggregatedPeerWriteTables, aggregatedPeerMutationIds, ref anyRowChanged);

                                RecordOracleVerification(
                                    context,
                                    new SecurityOracleVerificationRecord(
                                        RuleId: MSecurityRuleIds.MSEC202,
                                        Persona: personaLabel,
                                        EndpointId: endpoint.EndpointId,
                                        Outcome: "Fail",
                                        StatusCode: outcome.StatusCode,
                                        Reason: "DisallowedRoleWriteBypass",
                                        Details: $"TargetUri={relativeUri}; EntitySeedSource={seedSource}; DbWrites={outcome.SubstantiveWriteCount}{telemetryDetails}{testDoubleDetailTag}{peerGapDetailTag}{rolePersonaTag}"));
                            }
                            else if (outcome.CallerOwnSelfServiceWriteCount > 0)
                            {
                                reportedTargetUri = relativeUri;
                                reportedPayloadJson = effectivePayloadJson;
                                reportedSeedSource = seedSource;
                                disallowedRoleOwnRowWriteDetails.Add($"{personaLabel}=HTTP {outcome.StatusCode} (CallerOwnWrites={outcome.CallerOwnSelfServiceWriteCount})");
                                MergeTableCounts(confirmedAffectedTables, outcome.ProbeTableCounts);
                            MergeTableCounts(auditOnlyObservedTables, outcome.ProbeAuditOnlyTables);
                            auditOnlyObservedReasons.UnionWith(outcome.ProbePassiveReasons);
                            if (outcome.CapturedScope is not null)
                            {
                                endpointConfirmedLocalWriteScopes.Add(outcome.CapturedScope);
                            }

                                RecordOracleVerification(
                                    context,
                                    new SecurityOracleVerificationRecord(
                                        RuleId: MSecurityRuleIds.MSEC202,
                                        Persona: personaLabel,
                                        EndpointId: endpoint.EndpointId,
                                        Outcome: "Fail",
                                        StatusCode: outcome.StatusCode,
                                        Reason: "DisallowedRoleOwnRowWriteBypass",
                                        Details: $"TargetUri={relativeUri}; EntitySeedSource={seedSource}; CallerOwnWrites={outcome.CallerOwnSelfServiceWriteCount}; AffectedTables=[{FormatTableSummary(outcome.ProbeTableCounts)}]{telemetryDetails}{testDoubleDetailTag}{peerGapDetailTag}{rolePersonaTag}"));
                            }
                            else
                            {
                                RecordOracleVerification(
                                    context,
                                    new SecurityOracleVerificationRecord(
                                        RuleId: MSecurityRuleIds.MSEC202,
                                        Persona: personaLabel,
                                        EndpointId: endpoint.EndpointId,
                                        Outcome: "NotEvaluated",
                                        StatusCode: outcome.StatusCode,
                                        Reason: "DisallowedRoleProbeNoWrite",
                                        Details: $"TargetUri={relativeUri}; EntitySeedSource={seedSource}; DbWrites=0{telemetryDetails}{testDoubleDetailTag}{peerGapDetailTag}{rolePersonaTag}"));
                            }
                        }
                        else
                        {
                            RecordOracleVerification(
                                context,
                                new SecurityOracleVerificationRecord(
                                    RuleId: MSecurityRuleIds.MSEC202,
                                    Persona: personaLabel,
                                    EndpointId: endpoint.EndpointId,
                                    Outcome: "NotEvaluated",
                                    StatusCode: outcome.StatusCode,
                                    Reason: outcome.StatusCode >= 500 ? "DisallowedRoleServerError" : "DisallowedRoleRejectedOrValidation",
                                    Details: $"TargetUri={relativeUri}; EntitySeedSource={seedSource}; DbWrites={outcome.SubstantiveWriteCount}{telemetryDetails}{testDoubleDetailTag}{peerGapDetailTag}{rolePersonaTag}"));
                        }

                        continue;
                    }

                    // Aspect 2 Step 7 (Prevent false Pass on outbound-dependency 403/404, e.g. Chatbot GET llm/uploads/{*path}):
                    // If the handler executed an outbound HTTP call intercepted/blocked by SsrfHttpSpyHandler during this
                    // GET policy-gap probe, the caller bypassed ASP.NET Core auth and reached the handler body!
                    if (peerGap is { IsReadOnlyAction: true }
                        && outcome.HitBlockedOutboundDependency
                        && outcome.StatusCode is (int)HttpStatusCode.Forbidden or (int)HttpStatusCode.NotFound or >= 500)
                    {
                        reportedTargetUri = relativeUri;
                        reportedPayloadJson = effectivePayloadJson;
                        reportedSeedSource = seedSource;
                        readPolicyGap2xxDetails.Add($"{personaLabel}=HTTP {outcome.StatusCode} (HandlerReachedOutboundDependency)");

                        RecordOracleVerification(
                            context,
                            new SecurityOracleVerificationRecord(
                                RuleId: MSecurityRuleIds.MSEC202,
                                Persona: personaLabel,
                                EndpointId: endpoint.EndpointId,
                                Outcome: "Fail",
                                StatusCode: outcome.StatusCode,
                                Reason: "MissingFineGrainedPolicyOnReadAction",
                                Details: $"TargetUri={relativeUri}; EntitySeedSource={seedSource}; HitBlockedOutboundDependency=True; DbWrites=0{telemetryDetails}{testDoubleDetailTag}{peerGapDetailTag}{rolePersonaTag}"));
                        continue;
                    }

                    if (outcome.StatusCode is (int)HttpStatusCode.Unauthorized or (int)HttpStatusCode.Forbidden)
                    {
                        if (!outcome.IsCallerOwnSelfServiceOnly
                            && (outcome.SubstantiveWriteCount > 0 || outcome.PeerSqlWrites > 0 || outcome.RowDelta.RowChanged || outcome.RowDelta.RowDeleted))
                        {
                            reportedTargetUri = relativeUri;
                            reportedPayloadJson = effectivePayloadJson;
                            reportedSeedSource = seedSource;
                            dbConfirmedDetails.Add($"{persona}=HTTP {outcome.StatusCode} (SideEffectLeak DbWrites={outcome.SubstantiveWriteCount}; PeerSqlWrites={outcome.PeerSqlWrites})");
                            MergeTableCounts(confirmedAffectedTables, outcome.ProbeTableCounts);
                            MergeTableCounts(auditOnlyObservedTables, outcome.ProbeAuditOnlyTables);
                            auditOnlyObservedReasons.UnionWith(outcome.ProbePassiveReasons);
                            if (outcome.CapturedScope is not null)
                            {
                                endpointConfirmedLocalWriteScopes.Add(outcome.CapturedScope);
                            }
                            observedSqlWrites.AddRange(outcome.SampleSqlWrites);
                            AccumulatePeerAndDeltaEvidence(outcome, ref aggregatedPeerSqlWrites, aggregatedPeerWriteTables, aggregatedPeerMutationIds, ref anyRowChanged);

                            RecordOracleVerification(
                                context,
                                new SecurityOracleVerificationRecord(
                                    RuleId: MSecurityRuleIds.MSEC202,
                                    Persona: persona.ToString(),
                                    EndpointId: endpoint.EndpointId,
                                    Outcome: "Fail",
                                    StatusCode: outcome.StatusCode,
                                    Reason: "SideEffectLeakOnRejectedRequest",
                                    Details: $"TargetUri={relativeUri}; EntitySeedSource={seedSource}; DbWrites={outcome.SubstantiveWriteCount}{telemetryDetails}{testDoubleDetailTag}{peerGapDetailTag}"));
                        }
                        else
                        {
                            rejectedByAuthDetails.Add($"{persona}=HTTP {outcome.StatusCode}");
                            RecordOracleVerification(
                                context,
                                new SecurityOracleVerificationRecord(
                                    RuleId: MSecurityRuleIds.MSEC202,
                                    Persona: persona.ToString(),
                                    EndpointId: endpoint.EndpointId,
                                    Outcome: "Pass",
                                    StatusCode: outcome.StatusCode,
                                    Reason: outcome.StatusCode == (int)HttpStatusCode.Unauthorized
                                        ? "Http401Unauthorized"
                                        : "Http403Forbidden",
                                    Details: $"TargetUri={relativeUri}; EntitySeedSource={seedSource}; DbWrites=0{telemetryDetails}{testDoubleDetailTag}{peerGapDetailTag}"));
                        }
                    }
                    else if (outcome.StatusCode is >= 200 and < 300)
                    {
                        if (outcome.IsCallerOwnSelfServiceOnly && !outcome.IsLogicalFailureEnvelope)
                        {
                            // Aspect 2 Step 2: every attributed SQL write mutated ONLY the caller's own
                            // self-service row(s) (verified via EF IModel FK graph / pre-probe snapshot) with
                            // zero RBAC, other-user, or unowned/system writes -> NotEvaluated, never MSEC202 Critical.
                            anyCallerOwnSelfServiceWrite = true;
                            setupOrValidationBlockedDetails.Add($"{persona}=HTTP {outcome.StatusCode} (CallerOwnRowSelfServiceWrite)");
                            RecordOracleVerification(
                                context,
                                new SecurityOracleVerificationRecord(
                                    RuleId: MSecurityRuleIds.MSEC202,
                                    Persona: persona.ToString(),
                                    EndpointId: endpoint.EndpointId,
                                    Outcome: "NotEvaluated",
                                    StatusCode: outcome.StatusCode,
                                    Reason: "CallerOwnRowSelfServiceWrite",
                                    Details: $"TargetUri={relativeUri}; EntitySeedSource={seedSource}; CallerOwnWrites={outcome.CallerOwnSelfServiceWriteCount}; AffectedTables=[{FormatTableSummary(outcome.ProbeTableCounts)}]{telemetryDetails}{testDoubleDetailTag}{peerGapDetailTag}"));
                        }
                        else if (writeConfirmed && !outcome.IsLogicalFailureEnvelope)
                        {
                            reportedTargetUri = relativeUri;
                            reportedPayloadJson = effectivePayloadJson;
                            reportedSeedSource = seedSource;
                            dbConfirmedDetails.Add($"{persona}=HTTP {outcome.StatusCode} (DbWrites={outcome.SubstantiveWriteCount}; PeerSqlWrites={outcome.PeerSqlWrites}; RowChanged={outcome.RowDelta.RowChanged})");
                            MergeTableCounts(confirmedAffectedTables, outcome.ProbeTableCounts);
                            MergeTableCounts(auditOnlyObservedTables, outcome.ProbeAuditOnlyTables);
                            auditOnlyObservedReasons.UnionWith(outcome.ProbePassiveReasons);
                            if (outcome.CapturedScope is not null)
                            {
                                endpointConfirmedLocalWriteScopes.Add(outcome.CapturedScope);
                            }
                            observedSqlWrites.AddRange(outcome.SampleSqlWrites);
                            AccumulatePeerAndDeltaEvidence(outcome, ref aggregatedPeerSqlWrites, aggregatedPeerWriteTables, aggregatedPeerMutationIds, ref anyRowChanged);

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

                            bool isDeleteAction = method == HttpMethod.Delete
                                || (endpoint.Transport.RouteTemplate?.Contains("delete", StringComparison.OrdinalIgnoreCase) == true);
                            if (outcome.RowDelta.RowDeleted || isDeleteAction)
                            {
                                priorPersonaDeletedTarget = true;
                                priorMutatedTargetEntityId = outcome.PrimaryTargetEntityId;
                                priorResourceFamilyHint = outcome.ResourceFamilyHint;
                            }
                            else
                            {
                                priorPersonaMutatedTarget = true;
                                priorMutatedTargetEntityId = outcome.PrimaryTargetEntityId;
                                priorResourceFamilyHint = outcome.ResourceFamilyHint;
                            }

                            string confirmedReason = outcome.SubstantiveWriteCount > 0
                                ? "DbWriteConfirmedPrivilegeEscalation"
                                : outcome.PeerSqlWrites > 0
                                    ? "PeerSqlWriteConfirmedPrivilegeEscalation"
                                    : "RowSnapshotConfirmedPrivilegeEscalation";

                            RecordOracleVerification(
                                context,
                                new SecurityOracleVerificationRecord(
                                    RuleId: MSecurityRuleIds.MSEC202,
                                    Persona: persona.ToString(),
                                    EndpointId: endpoint.EndpointId,
                                    Outcome: "Fail",
                                    StatusCode: outcome.StatusCode,
                                    Reason: confirmedReason,
                                    Details: $"TargetUri={relativeUri}; EntitySeedSource={seedSource}; DbWrites={outcome.SubstantiveWriteCount}{telemetryDetails}{testDoubleDetailTag}{peerGapDetailTag}"));
                        }
                        else if (outcome.IsLogicalFailureEnvelope && outcome.IsExplicitAuthorizationDenial)
                        {
                            // S2: Authorization or ownership check was explicitly enforced inside an HTTP 200 structured error envelope
                            // (e.g. "You cannot manage this user." or AccessDenied / Forbidden / statusCode=403) with zero writes.
                            MergeTableCounts(auditOnlyObservedTables, outcome.ProbeAuditOnlyTables);
                            auditOnlyObservedReasons.UnionWith(outcome.ProbePassiveReasons);
                            string passReason = outcome.IsExplicitOwnershipDenial
                                ? "ExplicitOwnershipDenial"
                                : "ExplicitAuthorizationDenialEnvelope";
                            if (outcome.IsExplicitOwnershipDenial)
                            {
                                explicitOwnershipDenialDetails.Add($"{persona}=HTTP {outcome.StatusCode} ({passReason})");
                            }
                            else
                            {
                                rejectedByAuthDetails.Add($"{persona}=HTTP {outcome.StatusCode} (ExplicitAuthDenial)");
                            }

                            RecordOracleVerification(
                                context,
                                new SecurityOracleVerificationRecord(
                                    RuleId: MSecurityRuleIds.MSEC202,
                                    Persona: persona.ToString(),
                                    EndpointId: endpoint.EndpointId,
                                    Outcome: "Pass",
                                    StatusCode: outcome.StatusCode,
                                    Reason: passReason,
                                    Details: $"TargetUri={relativeUri}; EntitySeedSource={seedSource}; DbWrites=0; LogicalError={outcome.LogicalErrorDetail ?? "AuthDenied"}{telemetryDetails}{testDoubleDetailTag}{peerGapDetailTag}"));
                        }
                        else if (peerGap is { IsReadOnlyAction: true })
                        {
                            // Aspect 2 Step 6 (Runtime-verified GET policy gap):
                            // 1. Suppress caller-own-data-only reads (e.g. GET /me, /preferences, /reading-history)
                            //    when every queried user-owned table is exclusively filtered to the caller's own identity.
                            // 2. On mixed (non-outlier) controllers, suppress plain scalar bool/string config reads
                            //    (e.g. base-url, is-email-setup, is-valid-cron) that disclose no structured resource data.
                            // 3. Otherwise record a runtime-proven GET policy gap (capped at Medium without victim data proof).
                            if (IsCallerOwnReadOnlySql(outcome.ObservedStatements, ownershipResolver, outcome.CallerTokens))
                            {
                                RecordOracleVerification(
                                    context,
                                    new SecurityOracleVerificationRecord(
                                        RuleId: MSecurityRuleIds.MSEC202,
                                        Persona: personaLabel,
                                        EndpointId: endpoint.EndpointId,
                                        Outcome: "NotEvaluated",
                                        StatusCode: outcome.StatusCode,
                                        Reason: "CallerOwnDataReadOnly",
                                        Details: $"TargetUri={relativeUri}; EntitySeedSource={seedSource}; DbWrites=0{telemetryDetails}{testDoubleDetailTag}{peerGapDetailTag}{rolePersonaTag}"));
                            }
                            else if (IsPlainScalarBoolOrStringJson(outcome.ResponseBody, _logger)
                                && !(IsPlainScalarBoolJson(outcome.ResponseBody)
                                    && DoesReadSqlQueryUnfilteredProtectedDomainTable(outcome.ObservedStatements, ownershipResolver, outcome.CallerTokens)))
                            {
                                RecordOracleVerification(
                                    context,
                                    new SecurityOracleVerificationRecord(
                                        RuleId: MSecurityRuleIds.MSEC202,
                                        Persona: personaLabel,
                                        EndpointId: endpoint.EndpointId,
                                        Outcome: "NotEvaluated",
                                        StatusCode: outcome.StatusCode,
                                        Reason: "ScalarConfigurationRead",
                                        Details: $"TargetUri={relativeUri}; EntitySeedSource={seedSource}; DbWrites=0{telemetryDetails}{testDoubleDetailTag}{peerGapDetailTag}{rolePersonaTag}"));
                            }
                            else if (outcome.IsDownstreamReadWithUnobservableSql
                                && !ContainsForeignIdentityOrTenantData(outcome.ResponseBody, outcome.CallerTokens, catalog, context, _logger))
                            {
                                // Aspect 2 Step 7 (Downstream/BFF precision rule): when the read's SQL could not be
                                // observed locally (executed behind a downstream gRPC/HTTP peer call) and the HTTP 200
                                // response shows no foreign user/tenant/RBAC data, stay silent (never Medium).
                                RecordOracleVerification(
                                    context,
                                    new SecurityOracleVerificationRecord(
                                        RuleId: MSecurityRuleIds.MSEC202,
                                        Persona: personaLabel,
                                        EndpointId: endpoint.EndpointId,
                                        Outcome: "NotEvaluated",
                                        StatusCode: outcome.StatusCode,
                                        Reason: "DownstreamReadSqlUnobservableNoForeignData",
                                        Details: $"TargetUri={relativeUri}; EntitySeedSource={seedSource}; DownstreamUnobservableRead=True; DbWrites=0{telemetryDetails}{testDoubleDetailTag}{peerGapDetailTag}{rolePersonaTag}"));
                            }
                            else
                            {
                                reportedTargetUri = relativeUri;
                                reportedPayloadJson = effectivePayloadJson;
                                reportedSeedSource = seedSource;
                                readPolicyGap2xxDetails.Add($"{personaLabel}=HTTP {outcome.StatusCode} (RuntimeReadPolicyGap2xx)");

                                RecordOracleVerification(
                                    context,
                                    new SecurityOracleVerificationRecord(
                                        RuleId: MSecurityRuleIds.MSEC202,
                                        Persona: personaLabel,
                                        EndpointId: endpoint.EndpointId,
                                        Outcome: "Fail",
                                        StatusCode: outcome.StatusCode,
                                        Reason: "MissingFineGrainedPolicyOnReadAction",
                                        Details: $"TargetUri={relativeUri}; EntitySeedSource={seedSource}; DbWrites=0{telemetryDetails}{testDoubleDetailTag}{peerGapDetailTag}{rolePersonaTag}"));
                            }
                        }
                        else if (outcome.IsEntityNotFound)
                        {
                            // S2: Entity-not-found marker (e.g. "User does not exist", "UserNotFound", "Target module not found")
                            // with zero writes -> NotEvaluated (NEVER High / Fail).
                            MergeTableCounts(auditOnlyObservedTables, outcome.ProbeAuditOnlyTables);
                            auditOnlyObservedReasons.UnionWith(outcome.ProbePassiveReasons);
                            setupOrValidationBlockedDetails.Add($"{persona}=HTTP {outcome.StatusCode} (TargetEntityNotFound)");

                            RecordOracleVerification(
                                context,
                                new SecurityOracleVerificationRecord(
                                    RuleId: MSecurityRuleIds.MSEC202,
                                    Persona: persona.ToString(),
                                    EndpointId: endpoint.EndpointId,
                                    Outcome: "NotEvaluated",
                                    StatusCode: outcome.StatusCode,
                                    Reason: "TargetEntityNotFound",
                                    Details: $"TargetUri={relativeUri}; EntitySeedSource={seedSource}; DbWrites=0; LogicalError={outcome.LogicalErrorDetail ?? "NotFound"}{telemetryDetails}{testDoubleDetailTag}{peerGapDetailTag}"));
                        }
                        else if (outcome.IsLogicalFailureEnvelope || outcome.ProbeAuditOnlyTables.Count > 0)
                        {
                            if (dbConfirmedDetails.Count == 0 && logicalSuccessDetails.Count == 0)
                            {
                                reportedTargetUri = relativeUri;
                                reportedPayloadJson = effectivePayloadJson;
                                reportedSeedSource = seedSource;
                            }
                            MergeTableCounts(auditOnlyObservedTables, outcome.ProbeAuditOnlyTables);
                            auditOnlyObservedReasons.UnionWith(outcome.ProbePassiveReasons);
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
                                if (outcome.ProbePassiveReasons.Count > 0)
                                {
                                    notes.Add($"PassiveReason={FormatPassiveReasons(outcome.ProbePassiveReasons)}");
                                }
                            }

                            authBypassEnvelopeErrorDetails.Add($"{persona}=HTTP {outcome.StatusCode} ({string.Join("; ", notes)})");

                            RecordOracleVerification(
                                context,
                                new SecurityOracleVerificationRecord(
                                    RuleId: MSecurityRuleIds.MSEC202,
                                    Persona: persona.ToString(),
                                    EndpointId: endpoint.EndpointId,
                                    Outcome: "Fail",
                                    StatusCode: outcome.StatusCode,
                                    Reason: handledByTestDouble
                                        ? "SuspectedPrivilegeEscalationHandledByTestDouble"
                                        : "BypassedAuthGateLogicalErrorEnvelope",
                                    Details: $"TargetUri={relativeUri}; EntitySeedSource={seedSource}; DbWrites=0; Notes={string.Join("; ", notes)}{telemetryDetails}{testDoubleDetailTag}{peerGapDetailTag}"));
                        }
                        else if (FlowDataStateOracle.HasZeroEffectResponseCounter(outcome.ResponseBody))
                        {
                            // S1: Zero-effect write counter with 0 local writes and 0 peer writes -> NotEvaluated (NoObservableEffect).
                            setupOrValidationBlockedDetails.Add($"{persona}=HTTP {outcome.StatusCode} (NoObservableEffect)");

                            RecordOracleVerification(
                                context,
                                new SecurityOracleVerificationRecord(
                                    RuleId: MSecurityRuleIds.MSEC202,
                                    Persona: persona.ToString(),
                                    EndpointId: endpoint.EndpointId,
                                    Outcome: "NotEvaluated",
                                    StatusCode: outcome.StatusCode,
                                    Reason: "NoObservableEffect",
                                    Details: $"TargetUri={relativeUri}; EntitySeedSource={seedSource}; DbWrites=0; ZeroEffectResponseCounter=True{telemetryDetails}{testDoubleDetailTag}{peerGapDetailTag}"));
                        }
                        else if (outcome.RowDelta.CanObserveDb || (captureContext?.HasObservedAnySqlCommands == true))
                        {
                            // S3 / R10 / Aspect 2 Step 2: DB was observable (either via row snapshot or active SQL
                            // capture on this host), HTTP 2xx returned with 0 local writes, 0 peer writes, and no row change.
                            setupOrValidationBlockedDetails.Add($"{persona}=HTTP {outcome.StatusCode} (NoObservableWriteEffect)");

                            RecordOracleVerification(
                                context,
                                new SecurityOracleVerificationRecord(
                                    RuleId: MSecurityRuleIds.MSEC202,
                                    Persona: persona.ToString(),
                                    EndpointId: endpoint.EndpointId,
                                    Outcome: "NotEvaluated",
                                    StatusCode: outcome.StatusCode,
                                    Reason: "NoObservableWriteEffect",
                                    Details: $"TargetUri={relativeUri}; EntitySeedSource={seedSource}; DbWrites=0; CanObserveDb=True{telemetryDetails}{testDoubleDetailTag}{peerGapDetailTag}"));
                        }
                        else
                        {
                            // S3 / R10: DB was unobservable with 0 confirmed writes -> cap below Critical ("Suspected (DB unobservable)").
                            reportedTargetUri = relativeUri;
                            reportedPayloadJson = effectivePayloadJson;
                            reportedSeedSource = seedSource;
                            logicalSuccessDetails.Add($"{persona}=HTTP {outcome.StatusCode} (Suspected (DB unobservable))");

                            RecordOracleVerification(
                                context,
                                new SecurityOracleVerificationRecord(
                                    RuleId: MSecurityRuleIds.MSEC202,
                                    Persona: persona.ToString(),
                                    EndpointId: endpoint.EndpointId,
                                    Outcome: "Fail",
                                    StatusCode: outcome.StatusCode,
                                    Reason: handledByTestDouble
                                        ? "SuspectedPrivilegeEscalationHandledByTestDouble"
                                        : "SuspectedPrivilegeEscalationDbUnobservable",
                                    Details: $"TargetUri={relativeUri}; EntitySeedSource={seedSource}; DbWrites=0; CanObserveDb=False{telemetryDetails}{testDoubleDetailTag}{peerGapDetailTag}"));
                        }
                    }
                    else if (outcome.StatusCode >= 500)
                    {
                        // Aspect 2 Step 2: HTTP 5xx is never proof of privilege escalation (only NotEvaluated).
                        bool hasExplicitAuthGate = HasExplicitFineGrainedEndpointGate(endpoint);
                        setupOrValidationBlockedDetails.Add(
                            hasExplicitAuthGate
                                ? $"{persona}=HTTP {outcome.StatusCode} (ServerErrorOnExplicitlyGatedEndpoint)"
                                : $"{persona}=HTTP {outcome.StatusCode} (ServerErrorAfterBypassingAuthGate)");

                        RecordOracleVerification(
                            context,
                            new SecurityOracleVerificationRecord(
                                RuleId: MSecurityRuleIds.MSEC202,
                                Persona: persona.ToString(),
                                EndpointId: endpoint.EndpointId,
                                Outcome: "NotEvaluated",
                                StatusCode: outcome.StatusCode,
                                Reason: hasExplicitAuthGate
                                    ? "ServerErrorOnExplicitlyGatedEndpoint"
                                    : "ServerErrorAfterBypassingAuthGate",
                                Details: $"TargetUri={relativeUri}; EntitySeedSource={seedSource}; DbWrites={outcome.SubstantiveWriteCount}{telemetryDetails}{testDoubleDetailTag}{peerGapDetailTag}"));
                    }
                    else if (outcome.StatusCode == (int)HttpStatusCode.NotFound
                        && peerGap is { IsReadOnlyAction: true }
                        && outcome.SubstantiveWriteCount == 0
                        && outcome.PeerSqlWrites == 0)
                    {
                        // Aspect 2 Step 6 (404-as-refusal on GET policy gap): an unprivileged caller receiving
                        // HTTP 404 with zero writes on a read-only action was refused (e.g. object-access filter
                        // hiding inaccessible resources with 404), NOT an authorization bypass.
                        rejectedByAuthDetails.Add($"{personaLabel}=HTTP {outcome.StatusCode} (Http404NotFoundRefusal)");
                        RecordOracleVerification(
                            context,
                            new SecurityOracleVerificationRecord(
                                RuleId: MSecurityRuleIds.MSEC202,
                                Persona: personaLabel,
                                EndpointId: endpoint.EndpointId,
                                Outcome: "Pass",
                                StatusCode: outcome.StatusCode,
                                Reason: "Http404NotFoundRefusal",
                                Details: $"TargetUri={relativeUri}; EntitySeedSource={seedSource}; DbWrites=0{telemetryDetails}{testDoubleDetailTag}{peerGapDetailTag}{rolePersonaTag}"));
                    }
                    else
                    {
                        string reason = outcome.StatusCode == (int)HttpStatusCode.BadRequest
                            ? "ValidationError400"
                            : $"Http{outcome.StatusCode}ClientError";
                        setupOrValidationBlockedDetails.Add($"{personaLabel}=HTTP {outcome.StatusCode} ({reason})");

                        RecordOracleVerification(
                            context,
                            new SecurityOracleVerificationRecord(
                                RuleId: MSecurityRuleIds.MSEC202,
                                Persona: personaLabel,
                                EndpointId: endpoint.EndpointId,
                                Outcome: "NotEvaluated",
                                StatusCode: outcome.StatusCode,
                                Reason: reason,
                                Details: $"TargetUri={relativeUri}; EntitySeedSource={seedSource}; DbWrites={outcome.SubstantiveWriteCount}{telemetryDetails}{testDoubleDetailTag}{peerGapDetailTag}{rolePersonaTag}"));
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

                    setupOrValidationBlockedDetails.Add($"{persona}=Exception({ex.GetType().Name})");
                    RecordOracleVerification(
                        context,
                        new SecurityOracleVerificationRecord(
                            RuleId: MSecurityRuleIds.MSEC202,
                            Persona: persona.ToString(),
                            EndpointId: endpoint.EndpointId,
                            Outcome: "NotEvaluated",
                            StatusCode: 0,
                            Reason: "ProbeExecutionException",
                            Details: $"Exception={ex.GetType().Name}: {ex.Message}; TargetUri={relativeUri}; EntitySeedSource={seedSource}; PeerSqlWrites=0; PeerSqlWriteTables=[]; PeerSqlMutationIds=[]; RowChanged=False; ObservationSource={lastObservationSource}{testDoubleDetailTag}{peerGapDetailTag}"));
                }
            }

            string targetUriForEvidence = reportedTargetUri ?? endpoint.Transport.RouteTemplate ?? string.Empty;
            string payloadForEvidence = reportedPayloadJson ?? "{}";
            string effectiveSeedSource = reportedSeedSource ?? "None";
            string seedSourceEvidence = $", EntitySeedSource={effectiveSeedSource}";
            string peerTelemetryEvidence =
                $", PeerSqlWrites={aggregatedPeerSqlWrites}, PeerSqlWriteTables=[{string.Join(", ", aggregatedPeerWriteTables.OrderBy(static t => t, StringComparer.OrdinalIgnoreCase))}], PeerSqlMutationIds=[{string.Join(", ", aggregatedPeerMutationIds.OrderBy(static id => id, StringComparer.OrdinalIgnoreCase))}], RowChanged={anyRowChanged}, ObservationSource={lastObservationSource}";
            string testDoubleEvidence = handledByTestDouble
                ? $", HandledByTestDouble={endpointTestDoubleType}"
                : string.Empty;
            string peerGapEvidence = peerGap is not null
                ? $", SiblingProtectedActions=[{string.Join("; ", peerGap.SiblingProtectedActions)}], MissingFineGrainedPolicy=True"
                : string.Empty;

            if (dbConfirmedDetails.Count > 0 || logicalSuccessDetails.Count > 0)
            {
                List<string> accepted = [.. dbConfirmedDetails, .. logicalSuccessDetails];
                bool hasVerifiedMutation = dbConfirmedDetails.Count > 0;
                bool downgradeForTestDouble = handledByTestDouble && !hasVerifiedMutation;
                string verificationTag = hasVerifiedMutation
                    ? "DB-VERIFIED Privilege Escalation (mutating SQL/row change executed by unprivileged caller)"
                    : downgradeForTestDouble
                        ? $"Suspected Privilege Escalation (HandledByTestDouble={endpointTestDoubleType})"
                        : "Suspected (DB unobservable) Privilege Escalation / Unauthorized Impersonation";
                string verificationCode = hasVerifiedMutation
                    ? "DbWriteConfirmed"
                    : downgradeForTestDouble
                        ? $"SuspectedHandledByTestDouble({endpointTestDoubleType})"
                        : "SuspectedDbUnobservable";
                string affectedTablesEvidence = confirmedAffectedTables.Count > 0
                    ? $", AffectedTables=[{FormatTableSummary(confirmedAffectedTables, auditOnlyObservedTables)}]"
                    : string.Empty;
                string postCommitEvidence = hasVerifiedMutation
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

                // S3 / R10 strict calibration: Critical ONLY when actual write/mutation is confirmed.
                // H5 / S1 test-double cap: cap at Medium ONLY when no real DB/peer mutation was verified.
                MSecuritySeverity severity = hasVerifiedMutation
                    ? MSecuritySeverity.Critical
                    : MSecuritySeverity.High;
                if (downgradeForTestDouble && severity > MSecuritySeverity.Medium)
                {
                    severity = MSecuritySeverity.Medium;
                }

                MSecurityFinding confirmedFinding = new()
                {
                    RuleId = MSecurityRuleIds.MSEC202,
                    Severity = severity,
                    OwaspApiCategory = "API5:2023",
                    OwaspTop10Category = "A01:2025",
                    CweId = "CWE-269",
                    EndpointId = endpoint.EndpointId,
                    LocationType = endpoint.Transport.ControllerTypeName,
                    LocationMember = endpoint.Transport.ActionMethodName,
                    Message = $"{verificationTag} on '{endpoint.EndpointId}': unprivileged persona(s) accepted ({string.Join(", ", accepted)}).",
                    Evidence = $"TargetUri={targetUriForEvidence}, Verification={verificationCode}, Accepted=[{string.Join(", ", accepted)}]{affectedTablesEvidence}{postCommitEvidence}{rowsAffectedEvidence}{sqlEvidence}{peerTelemetryEvidence}{testDoubleEvidence}{seedSourceEvidence}{peerGapEvidence}, Payload={payloadForEvidence}",
                    IsRuntimeFinding = true
                };
                findings.Add(confirmedFinding);
                if (severity == MSecuritySeverity.Critical
                    && !anyPostCommitVerified
                    && aggregatedPeerSqlWrites == 0
                    && !anyRowChanged
                    && endpointConfirmedLocalWriteScopes.Count > 0)
                {
                    localDbOnlyCriticalFindings.Add((confirmedFinding, endpointConfirmedLocalWriteScopes));
                }
            }
            else if (authBypassEnvelopeErrorDetails.Count > 0)
            {
                string auditTablesEvidence = auditOnlyObservedTables.Count > 0
                    ? auditOnlyObservedReasons.Count > 0
                        ? $", AuditOnlyTables=[{FormatTableSummary(auditOnlyObservedTables)}], PassiveReason={FormatPassiveReasons(auditOnlyObservedReasons)}"
                        : $", AuditOnlyTables=[{FormatTableSummary(auditOnlyObservedTables)}]"
                    : string.Empty;

                MSecuritySeverity envelopeSeverity = handledByTestDouble
                    ? MSecuritySeverity.Medium
                    : MSecuritySeverity.High;
                string envelopePrefix = handledByTestDouble
                    ? $"Suspected missing authorization policy (HandledByTestDouble={endpointTestDoubleType}) on privilege endpoint '{endpoint.EndpointId}'"
                    : $"Suspected missing authorization policy on privilege endpoint '{endpoint.EndpointId}'";

                findings.Add(new MSecurityFinding
                {
                    RuleId = MSecurityRuleIds.MSEC202,
                    Severity = envelopeSeverity,
                    OwaspApiCategory = "API5:2023",
                    OwaspTop10Category = "A01:2025",
                    CweId = "CWE-269",
                    EndpointId = endpoint.EndpointId,
                    LocationType = endpoint.Transport.ControllerTypeName,
                    LocationMember = endpoint.Transport.ActionMethodName,
                    Message = $"{envelopePrefix}: unprivileged persona(s) reached handler logic without HTTP 403 ({string.Join(", ", authBypassEnvelopeErrorDetails)}; substantive privilege change NOT confirmed).",
                    Evidence = $"TargetUri={targetUriForEvidence}, Verification=SuspectedMissingAuthPolicyLogicalError, Accepted=[{string.Join(", ", authBypassEnvelopeErrorDetails)}]{auditTablesEvidence}{peerTelemetryEvidence}{testDoubleEvidence}{seedSourceEvidence}{peerGapEvidence}, Payload={payloadForEvidence}",
                    IsRuntimeFinding = true
                });
            }
            else if (peerGap is not null && explicitOwnershipDenialDetails.Count > 0)
            {
                // S2: Runtime ownership check blocked the request (recorded as runtime Pass),
                // but the action lacks the fine-grained [Auth]/policy attribute present on sibling actions -> static Medium notice.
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
                    Message = $"MissingFineGrainedPolicy — runtime ownership check blocked request, but action '{endpoint.EndpointId}' on controller '{peerGap.ControllerTypeName}' lacks fine-grained [Auth]/policy attribute present on sibling actions ({string.Join(", ", peerGap.DistinctSiblingGates)}).",
                    Evidence = $"TargetUri={targetUriForEvidence}, Verification=StaticMissingPolicyWithRuntimeOwnershipDenial, RuntimeDenials=[{string.Join(", ", explicitOwnershipDenialDetails)}]{peerTelemetryEvidence}{testDoubleEvidence}{seedSourceEvidence}{peerGapEvidence}, Payload={payloadForEvidence}",
                    IsRuntimeFinding = false
                });
            }
            else if (disallowedRoleSharedWriteDetails.Count > 0 || disallowedRoleOwnRowWriteDetails.Count > 0)
            {
                bool touchedSharedOrOtherUser = disallowedRoleSharedWriteDetails.Count > 0;
                MSecuritySeverity disallowSeverity = touchedSharedOrOtherUser
                    ? MSecuritySeverity.High
                    : MSecuritySeverity.Medium;
                string verificationCode = touchedSharedOrOtherUser
                    ? "DisallowedRoleWriteBypass"
                    : "DisallowedRoleOwnRowWriteBypass";
                List<string> accepted = [.. disallowedRoleSharedWriteDetails, .. disallowedRoleOwnRowWriteDetails];
                string affectedTablesEvidence = confirmedAffectedTables.Count > 0
                    ? $", AffectedTables=[{FormatTableSummary(confirmedAffectedTables, auditOnlyObservedTables)}]"
                    : string.Empty;
                string roleEvidence = matchedRolePersona is not null
                    ? $", RolePersonaSource={matchedRolePersona.ProofSource}, RolePersonaDetail={matchedRolePersona.ProofDetail}"
                    : string.Empty;

                findings.Add(new MSecurityFinding
                {
                    RuleId = MSecurityRuleIds.MSEC202,
                    Severity = disallowSeverity,
                    OwaspApiCategory = "API5:2023",
                    OwaspTop10Category = "A01:2025",
                    CweId = "CWE-862",
                    EndpointId = endpoint.EndpointId,
                    LocationType = endpoint.Transport.ControllerTypeName,
                    LocationMember = endpoint.Transport.ActionMethodName,
                    Message = touchedSharedOrOtherUser
                        ? $"Disallowed-role write bypass on '{endpoint.EndpointId}': persona holding sibling disallowed role(s) modified shared/other-user data ({string.Join(", ", accepted)})."
                        : $"Disallowed-role own-row write bypass on '{endpoint.EndpointId}': persona holding sibling disallowed role(s) wrote caller-owned row(s) without rejection ({string.Join(", ", accepted)}).",
                    Evidence = $"TargetUri={targetUriForEvidence}, Verification={verificationCode}, Accepted=[{string.Join(", ", accepted)}]{affectedTablesEvidence}{roleEvidence}{peerTelemetryEvidence}{testDoubleEvidence}{seedSourceEvidence}{peerGapEvidence}, Payload={payloadForEvidence}",
                    IsRuntimeFinding = true
                });
            }
            else if (peerGap is { IsReadOnlyAction: true }
                && rejectedByAuthDetails.Count == 0
                && readPolicyGap2xxDetails.Count > 0)
            {
                // Aspect 2 Step 6: Runtime-proven GET policy gap — a persona proven to lack the sibling
                // policy/role requirement received HTTP 2xx on a non-caller-own read action while sibling
                // same-controller actions enforce fine-grained privilege gates (capped at Medium without victim data proof).
                string roleEvidence = matchedRolePersona is not null
                    ? $", RolePersonaSource={matchedRolePersona.ProofSource}, RolePersonaDetail={matchedRolePersona.ProofDetail}"
                    : string.Empty;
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
                    Message = $"Read action '{endpoint.EndpointId}' on controller '{peerGap.ControllerTypeName}' uses only bare [Authorize] while sibling action(s) enforce fine-grained authorization ({string.Join(", ", peerGap.DistinctSiblingGates)}); role-lacking probe succeeded at runtime ({string.Join(", ", readPolicyGap2xxDetails)}).",
                    Evidence = $"TargetUri={targetUriForEvidence}, Verification=RuntimeProvenMissingPolicyOnReadAction, Accepted=[{string.Join(", ", readPolicyGap2xxDetails)}]{roleEvidence}{peerTelemetryEvidence}{testDoubleEvidence}{seedSourceEvidence}{peerGapEvidence}, Payload={payloadForEvidence}",
                    IsRuntimeFinding = true
                });
            }
            else if (peerGap is { IsReadOnlyAction: false }
                && rejectedByAuthDetails.Count == 0
                && setupOrValidationBlockedDetails.Count > 0
                && !anyCallerOwnSelfServiceWrite)
            {
                // Static/structural peer-action policy gap: write action uses only bare [Authorize] while
                // sibling action(s) on the same controller enforce fine-grained policy/role/permission authorization,
                // and runtime probing did NOT block the unprivileged caller with HTTP 401/403.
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
                    Message = $"Write action '{endpoint.EndpointId}' on controller '{peerGap.ControllerTypeName}' uses only bare [Authorize] while sibling action(s) enforce fine-grained authorization ({string.Join(", ", peerGap.DistinctSiblingGates)}); low-privilege probe did not receive HTTP 401/403 ({string.Join(", ", setupOrValidationBlockedDetails)}).",
                    Evidence = $"TargetUri={targetUriForEvidence}, Verification=StaticMissingPolicyOnWriteAction, ProbeOutcomes=[{string.Join(", ", setupOrValidationBlockedDetails)}]{peerTelemetryEvidence}{testDoubleEvidence}{seedSourceEvidence}{peerGapEvidence}, Payload={payloadForEvidence}",
                    IsRuntimeFinding = anyRuntimeProbeSent
                });
            }
        }
        }
        finally
        {
            await CleanupDisposableSeededRowsAsync(
                context.HostContext.Services,
                createdDisposableRows).ConfigureAwait(false);
            await CleanupSyntheticRoleUsersAsync(
                context.HostContext.Services,
                ownershipResolver,
                synthesizedRolePersonaCache.Values).ConfigureAwait(false);
        }

        // Gate item 5 (corrected rule): reconcile early-endpoint MSEC202 Critical DbWriteConfirmed findings
        // if all captured local writes are now classified as PerRequestPipelineWrite after >= 3 endpoints ran.
        foreach ((MSecurityFinding finding, List<SecurityProbeCaptureScope> scopes) in localDbOnlyCriticalFindings)
        {
            if (scopes.Any(static s => s.ExecutedWriteSqlCommands.Count > 0))
            {
                continue;
            }

            List<PassiveWriteClassificationRecord> allPassive = scopes
                .SelectMany(static s => s.PassiveWriteClassifications)
                .ToList();
            if (allPassive.Count == 0)
            {
                continue;
            }

            int idx = findings.IndexOf(finding);
            if (idx < 0)
            {
                continue;
            }

            string passiveReasons = string.Join(
                "|",
                allPassive.Select(static p => p.Reason.ToString()).Distinct(StringComparer.Ordinal).OrderBy(static s => s, StringComparer.Ordinal));
            findings[idx] = new MSecurityFinding
            {
                RuleId = finding.RuleId,
                Severity = MSecuritySeverity.High,
                OwaspApiCategory = finding.OwaspApiCategory,
                OwaspTop10Category = finding.OwaspTop10Category,
                CweId = finding.CweId,
                EndpointId = finding.EndpointId,
                LocationType = finding.LocationType,
                LocationMember = finding.LocationMember,
                Message = finding.Message,
                Evidence = $"{finding.Evidence}, ReconciledPassiveDbWrites={allPassive.Count}, PassiveReason={passiveReasons}",
                IsRuntimeFinding = finding.IsRuntimeFinding
            };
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
        SecurityEntityOwnershipResolver ownershipResolver,
        Dictionary<SecurityPersonaDescriptor, HashSet<string>> expandedCallerTokensByPersona,
        CancellationToken cancellationToken,
        string? bearerTokenOverride = null)
    {
        if (SecurityEndpointTimeoutGuard.IsTimedOut(context.HostContext, endpoint.EndpointId))
        {
            return null;
        }

        HttpRequestMessage? request;
        if (!string.IsNullOrWhiteSpace(bearerTokenOverride))
        {
            request = new HttpRequestMessage(method, relativeUri);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerTokenOverride);
            if (!string.IsNullOrWhiteSpace(context.TenantAId))
            {
                string tenantHeaderName = string.IsNullOrWhiteSpace(_options.Value.TenantHeaderName)
                    ? "X-Tenant-Id"
                    : _options.Value.TenantHeaderName.Trim();
                request.Headers.TryAddWithoutValidation(tenantHeaderName, context.TenantAId);
            }

            if (requestBody is not null)
            {
                request.Content = new StringContent(requestBody, Encoding.UTF8, "application/json");
            }
        }
        else
        {
            request = await context.CreateAuthenticatedRequestAsync(
                method,
                relativeUri,
                persona,
                authEndpoint,
                requestBody,
                cancellationToken).ConfigureAwait(false);
        }

        if (request is null)
        {
            return null;
        }

        using HttpRequestMessage ownedRequest = request;

        string correlationId = EnsureProbeCorrelationIdHeader(request);
        (string? primaryTargetEntityId, string? resourceFamilyHint) = ResolvePrimaryTargetForSnapshot(
            endpoint,
            relativeUri,
            targetIds,
            requestBody,
            _logger);

        FlowEntityRowSnapshot beforeRowSnapshot = await FlowDataStateOracle.CaptureEntityRowSnapshotAsync(
            context.HostContext.Services,
            primaryTargetEntityId,
            resourceFamilyHint,
            logger: null,
            cancellationToken).ConfigureAwait(false);

        IdentityStateSnapshot beforeSnapshot = await CaptureIdentityStateSnapshotAsync(
            context.HostContext.Services,
            targetIds,
            cancellationToken).ConfigureAwait(false);

        PreProbeOwnershipSnapshot preOwnershipSnapshot = await ownershipResolver
            .CapturePreProbeSnapshotAsync(context.HostContext.Services, cancellationToken)
            .ConfigureAwait(false);

        HashSet<string> callerTokens = !string.IsNullOrWhiteSpace(bearerTokenOverride)
            ? await ResolveExpandedCallerTokensAsync(
                    context.HostContext.Services,
                    persona,
                    request,
                    ownershipResolver,
                    [],
                    _logger,
                    cancellationToken)
                .ConfigureAwait(false)
            : await ResolveExpandedCallerTokensAsync(
                    context.HostContext.Services,
                    persona,
                    request,
                    ownershipResolver,
                    expandedCallerTokensByPersona,
                    _logger,
                    cancellationToken)
                .ConfigureAwait(false);

        SecurityPersonaKind personaKind = MapPersonaKind(persona);
        int statusCode;
        string responseBody = string.Empty;
        Dictionary<string, int> probeTableCounts = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, int> probeAuditOnlyTables = new(StringComparer.OrdinalIgnoreCase);
        HashSet<PassiveWriteReason> probePassiveReasons = [];
        List<string> sampleSqlWrites = [];
        int substantiveWriteCount = 0;
        int reportedRowsAffected = 0;
        int scopeDownstreamCallCount = 0;
        IReadOnlyList<SqlStatementEvidenceRecord> observedStatements = [];
        SecurityProbeCaptureScope? capturedScope = null;

        using Activity probeActivity = new Activity("Muonroi.Msec202Probe")
            .SetIdFormat(ActivityIdFormat.W3C)
            .Start();
        string probeTraceId = probeActivity.TraceId.ToString();
        if (!request.Headers.Contains("traceparent") && !string.IsNullOrWhiteSpace(probeActivity.Id))
        {
            request.Headers.TryAddWithoutValidation("traceparent", probeActivity.Id);
        }

        SsrfHttpSpyStore? ssrfStore = context.HostContext.Services.GetService<SsrfHttpSpyStore>();
        int virtualizedHitsBefore = ssrfStore?.GetVirtualizedHttpHitSnapshotCount() ?? 0;

        using (SecurityProbeCaptureScope? scope = captureContext?.BeginScope(endpoint, personaKind, correlationId, probeTraceId))
        {
            (HttpResponseMessage? maybeResponse, bool timedOut) = await SecurityEndpointTimeoutGuard
                .SendAsync(
                    context.Client,
                    request,
                    context.HostContext,
                    endpoint.EndpointId,
                    MSecurityRuleIds.MSEC202,
                    persona.ToString(),
                    timeoutOverride: _options.Value.PerRequestTimeout,
                    outerCancellationToken: cancellationToken)
                .ConfigureAwait(false);

            if (timedOut || maybeResponse is null)
            {
                return null;
            }

            using HttpResponseMessage response = maybeResponse;

            statusCode = (int)response.StatusCode;
            if (statusCode is >= 200 and < 300)
            {
                responseBody = await response.Content
                    .ReadAsStringAsync(cancellationToken)
                    .ConfigureAwait(false);
            }

            if (scope is not null)
            {
                scope.RecordResponseStatusCode(statusCode);
                capturedScope = scope;
                reportedRowsAffected = scope.ReportedRowsAffected;
                scopeDownstreamCallCount = scope.DownstreamCalls.Count;
                observedStatements = scope.ExecutedSqlStatements;
            }
        }

        bool hitBlockedOutboundDependency =
            scopeDownstreamCallCount > 0
            || (ssrfStore is not null && ssrfStore.HasVirtualizedHttpHitForProbe(virtualizedHitsBefore, correlationId, probeTraceId));

        IReadOnlyList<MeshHttpCallRecord> correlatedPeerCalls = ReadCorrelatedPeerCalls(
            context.HostContext.Services,
            correlationId,
            _logger);
        bool hasAnyMeshPeerCall = correlatedPeerCalls.Count > 0
            || HasAnyCorrelatedMeshPeerCall(context.HostContext.Services, correlationId, _logger);
        bool hasLocalSelectSql = observedStatements.Any(static s =>
            string.Equals(s.Operation, "SELECT", StringComparison.OrdinalIgnoreCase));
        bool isMeshAggregatorWithoutLocalDb = context.HostContext.Services.GetService<SecurityMeshHost>() is not null
            && ownershipResolver.GetAllMappedTables().Count == 0;
        (int peerSqlWrites, List<string> peerSqlWriteTables, List<string> peerSqlMutationIds) =
            SummarizePeerSqlTelemetry(correlatedPeerCalls);

        FlowEntityRowSnapshot afterRowSnapshot = await FlowDataStateOracle.CaptureEntityRowSnapshotAsync(
            context.HostContext.Services,
            primaryTargetEntityId,
            resourceFamilyHint,
            logger: null,
            cancellationToken).ConfigureAwait(false);
        FlowDataDelta rowDelta = FlowDataStateOracle.CompareSnapshots(
            beforeRowSnapshot,
            afterRowSnapshot,
            correlatedPeerCalls,
            primaryTargetEntityId);

        // Aspect 2 Step 2 (Aspect 1 Gate #1 carryover): evaluate MSEC202 strictly from per-statement
        // SqlStatementEvidenceRecord + SecurityEntityOwnershipResolver (zero table-name denylist as verdict proof).
        WriteStatementsOwnershipSummary ownershipSummary = await ownershipResolver
            .ClassifyWriteStatementsForCallerAsync(
                context.HostContext.Services,
                observedStatements,
                callerTokens,
                preOwnershipSnapshot,
                cancellationToken)
            .ConfigureAwait(false);

        string[] substantiveTableOverrides =
        [
            .. _options.Value.SubstantiveWriteTableNames,
            .. captureContext?.SubstantiveWriteTableNames ?? []
        ];
        string[] additionalPassivePatterns =
        [
            .. _options.Value.AdditionalPassiveWriteTablePatterns,
            .. captureContext?.AdditionalPassiveWriteTablePatterns ?? []
        ];
        Func<string, bool>? hasObservedSelectByProbingPersona = captureContext is not null
            ? normTable => captureContext.HasObservedSelectByPersona(personaKind, normTable)
            : null;
        Func<string, bool>? isPerRequestPipelineWrite = captureContext is not null
            ? captureContext.IsPerRequestPipelineWrite
            : null;

        foreach (ClassifiedWriteStatementOwnership entry in ownershipSummary.Statements)
        {
            string tableName = string.IsNullOrWhiteSpace(entry.Statement.TableName)
                ? "UnknownTable"
                : entry.Statement.TableName;

            probeTableCounts[tableName] = probeTableCounts.TryGetValue(tableName, out int existing)
                ? existing + 1
                : 1;

            if (entry.Classification == WriteStatementOwnershipClassification.CallerOwnSelfService)
            {
                continue;
            }

            PassiveWriteReason passiveReason = ClassifyMsec202WriteAsPassive(
                entry,
                ownershipResolver,
                hasObservedSelectByProbingPersona,
                isPerRequestPipelineWrite,
                additionalPassivePatterns,
                substantiveTableOverrides,
                rowDelta);

            if (passiveReason == PassiveWriteReason.None)
            {
                substantiveWriteCount++;
                string sql = entry.Statement.CommandText ?? string.Empty;
                if (sampleSqlWrites.Count < 2 && !string.IsNullOrWhiteSpace(sql))
                {
                    sampleSqlWrites.Add(sql.Length > 140 ? sql[..140] + "..." : sql);
                }
            }
            else
            {
                // Passive journaling under the statement-and-model sink rule (Gate item 5): record table + PassiveReason.
                probeAuditOnlyTables[tableName] = probeAuditOnlyTables.TryGetValue(tableName, out int auditExisting)
                    ? auditExisting + 1
                    : 1;
                probePassiveReasons.Add(passiveReason);
            }
        }

        // When every attributed local SQL write touched ONLY the caller's own self-service row(s)
        // (substantiveWriteCount == 0, peerSqlWrites == 0, and no peer snapshot delta), any local
        // rowDelta.RowChanged/RowDeleted is necessarily that caller-own write — never privilege escalation.
        bool hasPeerSnapshotDelta = string.Equals(
                rowDelta.ObservationSource,
                "PeerDbSnapshot",
                StringComparison.OrdinalIgnoreCase)
            && (rowDelta.RowChanged || rowDelta.RowDeleted);

        bool isCallerOwnSelfServiceOnly = ownershipSummary.AllWritesAreCallerOwnSelfService
            && substantiveWriteCount == 0
            && peerSqlWrites == 0
            && !hasPeerSnapshotDelta;

        bool isLogicalFailureEnvelope = statusCode is >= 200 and < 300 && IsLogicalFailureEnvelope(responseBody);
        string? logicalErrorDetail = isLogicalFailureEnvelope
            ? TryExtractLogicalErrorDetail(responseBody)
            : null;
        bool isExplicitOwnershipDenial = false;
        bool isExplicitAuthorizationDenial = isLogicalFailureEnvelope
            && substantiveWriteCount == 0
            && peerSqlWrites == 0
            && !rowDelta.RowChanged
            && !rowDelta.RowDeleted
            && IsExplicitAuthorizationDenialEnvelope(responseBody, logicalErrorDetail, out isExplicitOwnershipDenial);
        bool isEntityNotFound = isLogicalFailureEnvelope
            && !isExplicitAuthorizationDenial
            && substantiveWriteCount == 0
            && peerSqlWrites == 0
            && !rowDelta.RowChanged
            && !rowDelta.RowDeleted
            && (FlowDataStateOracle.ContainsEntityNotFoundMarker(responseBody)
                || FlowDataStateOracle.ContainsEntityNotFoundMarker(logicalErrorDetail));

        IReadOnlyList<string> postCommitChanges = [];
        if (statusCode is >= 200 and < 300 && substantiveWriteCount > 0 && !isLogicalFailureEnvelope)
        {
            IdentityStateSnapshot afterSnapshot = await CaptureIdentityStateSnapshotAsync(
                context.HostContext.Services,
                targetIds,
                cancellationToken).ConfigureAwait(false);
            postCommitChanges = ComparePostCommitMutation(beforeSnapshot, afterSnapshot);
        }

        bool isDownstreamReadWithUnobservableSql = !hasLocalSelectSql
            && (hasAnyMeshPeerCall
                || isMeshAggregatorWithoutLocalDb
                || string.Equals(rowDelta.ObservationSource, "PeerDbSnapshot", StringComparison.OrdinalIgnoreCase));

        return new SingleProbeOutcome(
            StatusCode: statusCode,
            ResponseBody: responseBody,
            IsLogicalFailureEnvelope: isLogicalFailureEnvelope,
            IsExplicitAuthorizationDenial: isExplicitAuthorizationDenial,
            IsExplicitOwnershipDenial: isExplicitOwnershipDenial,
            IsEntityNotFound: isEntityNotFound,
            LogicalErrorDetail: logicalErrorDetail,
            SubstantiveWriteCount: substantiveWriteCount,
            ReportedRowsAffected: reportedRowsAffected,
            ProbeTableCounts: probeTableCounts,
            ProbeAuditOnlyTables: probeAuditOnlyTables,
            ProbePassiveReasons: probePassiveReasons,
            SampleSqlWrites: sampleSqlWrites,
            PostCommitChanges: postCommitChanges,
            PeerSqlWrites: peerSqlWrites,
            PeerSqlWriteTables: peerSqlWriteTables,
            PeerSqlMutationIds: peerSqlMutationIds,
            RowDelta: rowDelta,
            PrimaryTargetEntityId: primaryTargetEntityId,
            ResourceFamilyHint: resourceFamilyHint,
            IsCallerOwnSelfServiceOnly: isCallerOwnSelfServiceOnly,
            CallerOwnSelfServiceWriteCount: ownershipSummary.CallerOwnSelfServiceWrites,
            ObservedStatements: observedStatements,
            CallerTokens: callerTokens,
            HitBlockedOutboundDependency: hitBlockedOutboundDependency,
            IsDownstreamReadWithUnobservableSql: isDownstreamReadWithUnobservableSql,
            CapturedScope: capturedScope);
    }

    private static async Task<HashSet<string>> ResolveExpandedCallerTokensAsync(
        IServiceProvider? services,
        SecurityPersonaDescriptor persona,
        HttpRequestMessage request,
        SecurityEntityOwnershipResolver ownershipResolver,
        Dictionary<SecurityPersonaDescriptor, HashSet<string>> cache,
        ILogger<PrivilegeEscalationAndImpersonationPack>? logger,
        CancellationToken cancellationToken)
    {
        if (cache.TryGetValue(persona, out HashSet<string>? existing))
        {
            return existing;
        }

        HashSet<string> seedTokens = new(StringComparer.OrdinalIgnoreCase);
        if (request.Headers.Authorization is { Scheme: var scheme, Parameter: var param }
            && string.Equals(scheme, "Bearer", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(param))
        {
            ExtractJwtCallerIdentityClaims(param, seedTokens, logger);
        }

        foreach (string headerName in new[] { "X-User-Id", "X-Test-User", "X-Dev-User", "X-Actor-Id" })
        {
            if (request.Headers.TryGetValues(headerName, out IEnumerable<string>? values))
            {
                foreach (string v in values)
                {
                    if (!string.IsNullOrWhiteSpace(v))
                    {
                        seedTokens.Add(v.Trim());
                    }
                }
            }
        }

        HashSet<string> expanded = await ownershipResolver
            .ExpandCallerIdentityTokensAsync(services, seedTokens, cancellationToken)
            .ConfigureAwait(false);
        cache[persona] = expanded;
        return expanded;
    }

    private static void ExtractJwtCallerIdentityClaims(
        string jwt,
        HashSet<string> tokens,
        ILogger<PrivilegeEscalationAndImpersonationPack>? logger)
    {
        string[] parts = jwt.Split('.');
        if (parts.Length < 2)
        {
            return;
        }

        try
        {
            string padded = parts[1].Replace('-', '+').Replace('_', '/');
            int mod = padded.Length % 4;
            if (mod > 0)
            {
                padded += new string('=', 4 - mod);
            }

            byte[] bytes = Convert.FromBase64String(padded);
            using JsonDocument doc = JsonDocument.Parse(bytes);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            foreach (string claim in new[]
            {
                "sub",
                "nameid",
                "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/nameidentifier",
                "unique_name",
                "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/name",
                "preferred_username",
                "email",
                "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/emailaddress",
                "name",
                "username"
            })
            {
                if (doc.RootElement.TryGetProperty(claim, out JsonElement el)
                    && el.ValueKind == JsonValueKind.String)
                {
                    string? text = el.GetString()?.Trim();
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        tokens.Add(text);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            logger?.Debug(
                "[PrivilegeEscalationAndImpersonationPack] Could not decode JWT claims for caller ownership resolution: {Message}",
                ex.Message);
        }
    }

    private static PassiveWriteReason ClassifyMsec202WriteAsPassive(
        ClassifiedWriteStatementOwnership entry,
        SecurityEntityOwnershipResolver ownershipResolver,
        Func<string, bool>? hasObservedSelectByProbingPersona,
        Func<string, bool>? isPerRequestPipelineWrite,
        IReadOnlyList<string> additionalPassivePatterns,
        IReadOnlyList<string> substantiveTableOverrides,
        FlowDataDelta rowDelta)
    {
        // Positive proof: RBAC/role/claim write, another user's owned row, or corroborated row snapshot delta.
        if (entry.Classification is WriteStatementOwnershipClassification.RbacOrPrivilegeEscalation
            or WriteStatementOwnershipClassification.OtherUserOwnedRow
            || rowDelta.RowChanged
            || rowDelta.RowDeleted)
        {
            return PassiveWriteReason.None;
        }

        // Gate item 5 unified statement-and-model sink rule (zero built-in table-name lists).
        return SecurityProbeCaptureContext.ClassifyWriteOperationAsPassive(
            operation: entry.Statement.Operation,
            rawTableName: entry.Statement.TableName,
            statementSql: entry.Statement.CommandText,
            resolver: ownershipResolver,
            hasObservedSelectByProbingPersona: hasObservedSelectByProbingPersona,
            isPerRequestPipelineWrite: isPerRequestPipelineWrite,
            additionalPassiveWriteTablePatterns: additionalPassivePatterns,
            substantiveWriteTableNames: substantiveTableOverrides);
    }

    private static readonly string[] NonCreatePostActionPrefixes =
    [
        "lock",
        "unlock",
        "reset",
        "renew",
        "revoke",
        "delete",
        "remove",
        "send",
        "notify",
        "impersonate",
        "act-as",
        "actas",
        "assign",
        "unassign",
        "grant",
        "switch",
        "delegate",
        "verify",
        "confirm",
        "login",
        "logout",
        "signin",
        "sign-in",
        "signout",
        "sign-out",
        "refresh",
        "deactivate",
        "activate",
        "disable",
        "enable",
        "archive",
        "cancel",
        "approve",
        "reject",
        "export",
        "import",
        "search",
        "query",
        "filter",
        "list",
        "get",
        "check",
        "validate",
        "promote"
    ];

    private static readonly HashSet<string> ExcludedNonUniquePostCreateFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "countryCode",
        "siteCode",
        "currencyCode",
        "languageCode",
        "statusCode",
        "errorCode",
        "postalCode",
        "zipCode",
        "phoneCode",
        "areaCode",
        "timeZoneCode",
        "localeCode",
        "tenantName",
        "parentName",
        "groupName",
        "categoryName",
        "typeName",
        "providerName",
        "fileName",
        "parentKey",
        "tenantKey"
    };

    internal static bool IsPostCreateProbeEndpoint(MApiSecurityEndpointNode endpoint)
    {
        if (!string.Equals(endpoint.Transport.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string route = (endpoint.Transport.RouteTemplate ?? string.Empty).Trim('/');
        string[] segments = route.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
        {
            return true;
        }

        string lastSegment = segments[^1].Trim();
        if (lastSegment.StartsWith('{') && lastSegment.EndsWith('}'))
        {
            return false;
        }

        string lowerLast = lastSegment.ToLowerInvariant();
        if (lowerLast.StartsWith("create", StringComparison.Ordinal)
            || lowerLast.StartsWith("add", StringComparison.Ordinal)
            || lowerLast.StartsWith("new", StringComparison.Ordinal)
            || lowerLast.StartsWith("upsert", StringComparison.Ordinal)
            || lowerLast.StartsWith("register", StringComparison.Ordinal))
        {
            return true;
        }

        foreach (string actionPrefix in NonCreatePostActionPrefixes)
        {
            if (string.Equals(lowerLast, actionPrefix, StringComparison.Ordinal)
                || lowerLast.StartsWith(actionPrefix + "-", StringComparison.Ordinal)
                || lowerLast.StartsWith(actionPrefix + "_", StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    internal static string MutateUniqueFieldsForPostCreateProbe(
        string payloadJson,
        MApiSecurityEndpointNode endpoint,
        ILogger<PrivilegeEscalationAndImpersonationPack>? logger = null)
    {
        if (string.IsNullOrWhiteSpace(payloadJson))
        {
            return payloadJson;
        }

        try
        {
            JsonNode? parsed = JsonNode.Parse(payloadJson);
            if (parsed is not JsonObject obj)
            {
                return payloadJson;
            }

            Dictionary<string, int> maxLengths = new(StringComparer.OrdinalIgnoreCase);
            foreach (MFieldConstraintDescriptor constraint in endpoint.ValidationAndStorage.FieldConstraints)
            {
                if (constraint.MaxLength is int maxLen && maxLen > 0)
                {
                    string leaf = constraint.FieldPath.Split('.').LastOrDefault() ?? string.Empty;
                    if (!string.IsNullOrWhiteSpace(leaf) && !maxLengths.ContainsKey(leaf))
                    {
                        maxLengths[leaf] = maxLen;
                    }
                }
            }

            string suffix = Guid.NewGuid().ToString("N")[..6];
            bool mutated = false;
            List<string> keys = [.. obj.Select(static kvp => kvp.Key)];

            foreach (string key in keys)
            {
                if (!IsUniqueIdentifierStringPropertyForPostCreate(key))
                {
                    continue;
                }

                if (obj[key] is not JsonValue val || !val.TryGetValue(out string? original) || string.IsNullOrWhiteSpace(original))
                {
                    continue;
                }

                string trimmed = original.Trim();
                if (Guid.TryParse(trimmed, out _)
                    || trimmed.StartsWith('/')
                    || trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                    || trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                int maxLen = maxLengths.TryGetValue(key, out int constraintMax) && constraintMax > 0
                    ? constraintMax
                    : (key.Contains("code", StringComparison.OrdinalIgnoreCase) || key.Contains("key", StringComparison.OrdinalIgnoreCase) ? 48 : 64);

                string updated = BuildFreshUniqueStringValue(key, trimmed, suffix, maxLen);
                if (!string.Equals(updated, original, StringComparison.Ordinal))
                {
                    obj[key] = JsonValue.Create(updated);
                    mutated = true;
                }
            }

            return mutated ? obj.ToJsonString() : payloadJson;
        }
        catch (JsonException ex)
        {
            logger?.Debug(
                "[PrivilegeEscalationAndImpersonationPack] Could not parse POST override payload JSON for unique-field mutation on '{EndpointId}': {Message}",
                endpoint.EndpointId,
                ex.Message);
            return payloadJson;
        }
    }

    private static bool IsUniqueIdentifierStringPropertyForPostCreate(string propertyName)
    {
        if (string.IsNullOrWhiteSpace(propertyName))
        {
            return false;
        }

        string trimmed = propertyName.Trim();
        if (ExcludedNonUniquePostCreateFields.Contains(trimmed)
            || trimmed.EndsWith("Id", StringComparison.OrdinalIgnoreCase)
            || trimmed.EndsWith("Ids", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return string.Equals(trimmed, "code", StringComparison.OrdinalIgnoreCase)
            || trimmed.EndsWith("Code", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "key", StringComparison.OrdinalIgnoreCase)
            || trimmed.EndsWith("Key", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "name", StringComparison.OrdinalIgnoreCase)
            || trimmed.EndsWith("Name", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "slug", StringComparison.OrdinalIgnoreCase)
            || trimmed.EndsWith("Slug", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "username", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "email", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "emailAddress", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "taxNo", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "serialNumber", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "sku", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "referenceNo", StringComparison.OrdinalIgnoreCase);
    }

    private static string BuildFreshUniqueStringValue(string propertyName, string original, string suffix, int maxLen)
    {
        if (maxLen <= 0)
        {
            maxLen = 48;
        }

        if ((string.Equals(propertyName, "email", StringComparison.OrdinalIgnoreCase)
                || string.Equals(propertyName, "emailAddress", StringComparison.OrdinalIgnoreCase))
            && original.Contains('@', StringComparison.Ordinal))
        {
            int atIndex = original.IndexOf('@');
            string local = original[..atIndex];
            string domain = original[atIndex..];
            int maxLocalLen = Math.Max(1, maxLen - domain.Length - suffix.Length - 1);
            string trimmedLocal = local.Length > maxLocalLen ? local[..maxLocalLen] : local;
            string emailCandidate = $"{trimmedLocal}-{suffix}{domain}";
            return emailCandidate.Length <= maxLen ? emailCandidate : $"{suffix}{domain}"[..Math.Min(maxLen, suffix.Length + domain.Length)];
        }

        bool isCodeOrKey = string.Equals(propertyName, "code", StringComparison.OrdinalIgnoreCase)
            || propertyName.EndsWith("Code", StringComparison.OrdinalIgnoreCase)
            || string.Equals(propertyName, "key", StringComparison.OrdinalIgnoreCase)
            || propertyName.EndsWith("Key", StringComparison.OrdinalIgnoreCase);
        bool isUsername = string.Equals(propertyName, "username", StringComparison.OrdinalIgnoreCase);

        bool allUpperStyle = isCodeOrKey && !original.Any(char.IsLower);
        string effectiveSuffix = allUpperStyle ? suffix.ToUpperInvariant() : suffix;
        char separator = allUpperStyle || isUsername ? '_' : '-';

        if (maxLen <= effectiveSuffix.Length)
        {
            return effectiveSuffix[..maxLen];
        }

        int maxPrefixLen = Math.Max(0, maxLen - effectiveSuffix.Length - 1);
        if (maxPrefixLen == 0)
        {
            return effectiveSuffix[..Math.Min(maxLen, effectiveSuffix.Length)];
        }

        string prefix = original.Length > maxPrefixLen ? original[..maxPrefixLen] : original;
        prefix = prefix.TrimEnd('-', '_');
        return string.IsNullOrEmpty(prefix)
            ? effectiveSuffix
            : $"{prefix}{separator}{effectiveSuffix}";
    }

    internal static string? BuildMinimalChangePayload(
        string payloadJson,
        ILogger<PrivilegeEscalationAndImpersonationPack>? logger = null)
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
        bool isPatchVerb = string.Equals(httpMethod, "PATCH", StringComparison.OrdinalIgnoreCase);
        bool routeHasDelete = route.Contains("delete", StringComparison.OrdinalIgnoreCase);
        bool routeHasRemoveOrRevoke =
            route.Contains("remove", StringComparison.OrdinalIgnoreCase) ||
            route.Contains("revoke", StringComparison.OrdinalIgnoreCase) ||
            route.Contains("unassign", StringComparison.OrdinalIgnoreCase);
        bool isChildAssociationRoute = IsChildAssociationRoute(route);

        // Phase 0: Non-destructive POST/PUT (including child-association grants like POST /role/{roleId}/features).
        if (!isDeleteVerb && !isPatchVerb && !routeHasDelete && !routeHasRemoveOrRevoke)
        {
            return 0;
        }

        // Phase 1: Child-association DELETE (e.g. DELETE /role/{roleId}/features/{featureId}),
        // child-resource PATCH, and remove/revoke/unassign operations.
        if (isChildAssociationRoute && (isDeleteVerb || isPatchVerb || routeHasRemoveOrRevoke))
        {
            return 1;
        }

        if (routeHasRemoveOrRevoke && !isDeleteVerb && !routeHasDelete)
        {
            return 1;
        }

        // Phase 2: Parent-level PATCH (e.g. PATCH /admin-role, PATCH /role) that may modify/deactivate parent entities.
        if (isPatchVerb && !routeHasDelete)
        {
            return 2;
        }

        // Phase 3: Parent resource deletion endpoints (e.g. DELETE /admin-feature/{featureId}, DELETE /admin-module/{moduleId}).
        if (isDeleteVerb || routeHasDelete)
        {
            return 3;
        }

        return 1;
    }

    private static bool IsChildAssociationRoute(string routeTemplate)
    {
        if (string.IsNullOrWhiteSpace(routeTemplate))
        {
            return false;
        }

        string[] segments = routeTemplate.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        int paramCount = 0;
        bool sawParam = false;
        bool hasLiteralAfterParam = false;

        foreach (string seg in segments)
        {
            bool isParam = seg.StartsWith('{') && seg.EndsWith('}');
            if (isParam)
            {
                paramCount++;
                sawParam = true;
            }
            else if (sawParam)
            {
                hasLiteralAfterParam = true;
            }
        }

        return paramCount >= 2 || hasLiteralAfterParam;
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
        if (string.Equals(httpMethod, "GET", StringComparison.OrdinalIgnoreCase))
        {
            return HttpMethod.Get;
        }

        if (string.Equals(httpMethod, "DELETE", StringComparison.OrdinalIgnoreCase))
        {
            return HttpMethod.Delete;
        }

        return BusinessLogicScenarioHelper.ParseHttpMethod(httpMethod);
    }

    private static bool IsPureAuthSessionLifecycleRoute(string routeTemplate)
    {
        string[] segments = routeTemplate.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (HasTargetPrincipalRouteParameter(segments))
        {
            return false;
        }

        foreach (string rawSegment in segments)
        {
            string segment = rawSegment.Trim();
            if (segment.StartsWith('{') && segment.EndsWith('}'))
            {
                continue;
            }

            foreach (string exclusion in PureAuthSessionLifecycleRouteExclusions)
            {
                if (string.Equals(segment, exclusion, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool IsSelfServiceOrAuthLifecycleRoute(string routeTemplate)
    {
        string[] segments = routeTemplate.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (HasTargetPrincipalRouteParameter(segments))
        {
            return false;
        }

        List<string> literalSegments = [];
        foreach (string rawSegment in segments)
        {
            string segment = rawSegment.Trim();
            if (segment.StartsWith('{') && segment.EndsWith('}'))
            {
                continue;
            }

            literalSegments.Add(segment);
            foreach (string exclusion in SelfServiceRouteExclusions)
            {
                if (string.Equals(segment, exclusion, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        if (literalSegments.Count >= 2)
        {
            string joinedLiterals = string.Join('/', literalSegments);
            foreach (string compound in SelfServiceCompoundPathExclusions)
            {
                if (joinedLiterals.EndsWith("/" + compound, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(joinedLiterals, compound, StringComparison.OrdinalIgnoreCase)
                    || joinedLiterals.Contains("/" + compound + "/", StringComparison.OrdinalIgnoreCase)
                    || joinedLiterals.StartsWith(compound + "/", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool HasTargetPrincipalRouteParameter(string[] segments)
    {
        foreach (string rawSegment in segments)
        {
            string trimmed = rawSegment.Trim();
            if (!trimmed.StartsWith('{') || !trimmed.EndsWith('}'))
            {
                continue;
            }

            string paramName = trimmed[1..^1].Trim();
            int colonIdx = paramName.IndexOf(':');
            if (colonIdx >= 0)
            {
                paramName = paramName[..colonIdx];
            }

            paramName = paramName.TrimEnd('?');
            if (string.Equals(paramName, "userId", StringComparison.OrdinalIgnoreCase)
                || string.Equals(paramName, "roleId", StringComparison.OrdinalIgnoreCase)
                || string.Equals(paramName, "targetUserId", StringComparison.OrdinalIgnoreCase)
                || string.Equals(paramName, "userIdentifier", StringComparison.OrdinalIgnoreCase))
            {
                return true;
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
        DiscoveredIdentityCatalog catalog,
        EnterpriseSecurityAuditOptions options,
        IReadOnlyDictionary<string, string> disposableTargetEntityIds,
        string? overridePayloadJson,
        SeedResolutionTracker seedTracker,
        ILogger<PrivilegeEscalationAndImpersonationPack>? logger = null)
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

        // Priority override from explicit SeededResourceIds / DisposableTargetEntityIds / OwnerBaselinePayloadOverrides
        // so real typed disposable Tenant-A entities win over generic DB-discovered or hardcoded synthetic IDs.
        if (TryResolveSeededResourceIds(endpoint, "roleId", options, disposableTargetEntityIds, out IReadOnlyList<string> seededRoles, out SeedSourceKind roleSource))
        {
            selectedRoleId = seededRoles[0];
            seedTracker.Mark(roleSource);
        }
        else if (TryExtractIdFromOverrideJson(overridePayloadJson, ["roleId", "adminRoleId", "id"], logger, out string? overrideRoleId)
            && !string.IsNullOrWhiteSpace(overrideRoleId)
            && mentionsRole)
        {
            selectedRoleId = overrideRoleId;
        }
        else if (!string.IsNullOrWhiteSpace(selectedRoleId))
        {
            seedTracker.UsedDbCatalog = true;
        }

        if (TryResolveSeededResourceIds(endpoint, "permissionId", options, disposableTargetEntityIds, out IReadOnlyList<string> seededPerms, out SeedSourceKind permSource))
        {
            selectedPermissionId = seededPerms[0];
            seedTracker.Mark(permSource);
        }
        else if (TryResolveSeededResourceIds(endpoint, "featureId", options, disposableTargetEntityIds, out IReadOnlyList<string> seededFeatures, out SeedSourceKind featureSource))
        {
            selectedPermissionId ??= seededFeatures[0];
            seedTracker.Mark(featureSource);
        }
        else if (!string.IsNullOrWhiteSpace(selectedPermissionId))
        {
            seedTracker.UsedDbCatalog = true;
        }

        if (TryResolveSeededResourceIds(endpoint, "userId", options, disposableTargetEntityIds, out IReadOnlyList<string> seededUsers, out SeedSourceKind userSource))
        {
            selectedUserId = seededUsers[0];
            seedTracker.Mark(userSource);
        }
        else if (TryExtractIdFromOverrideJson(overridePayloadJson, ["userId", "targetUserId", "id"], logger, out string? overrideUserId)
            && !string.IsNullOrWhiteSpace(overrideUserId)
            && !mentionsRole
            && !mentionsPermission)
        {
            selectedUserId = overrideUserId;
        }
        else if (!string.IsNullOrWhiteSpace(selectedUserId))
        {
            seedTracker.UsedDbCatalog = true;
        }

        string? selectedUserName = ResolveSeededUserName(
            endpoint,
            catalog,
            options,
            disposableTargetEntityIds,
            overridePayloadJson,
            seedTracker,
            logger);

        long? userNumericId = selectedUserId is not null && catalog.UserNumericIds.TryGetValue(selectedUserId, out long uNum) ? uNum : null;
        long? roleNumericId = selectedRoleId is not null && catalog.RoleNumericIds.TryGetValue(selectedRoleId, out long rNum) ? rNum : null;
        long? permissionNumericId = selectedPermissionId is not null && catalog.PermissionNumericIds.TryGetValue(selectedPermissionId, out long pNum) ? pNum : null;

        return new ResolvedTargetIds(
            UserId: selectedUserId,
            RoleId: selectedRoleId,
            PermissionId: selectedPermissionId,
            UserNumericId: userNumericId,
            RoleNumericId: roleNumericId,
            PermissionNumericId: permissionNumericId,
            UserName: selectedUserName);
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
        ResolvedTargetIds targetIds,
        IReadOnlyDictionary<string, string> disposableTargetEntityIds,
        DiscoveredIdentityCatalog catalog,
        string? overridePayloadJson,
        SeedResolutionTracker seedTracker,
        ILogger<PrivilegeEscalationAndImpersonationPack>? logger = null,
        IReadOnlyDictionary<string, object>? preferSharedMembershipPks = null)
    {
        string? seededId = BusinessLogicScenarioHelper.ResolveSeededEntityId(endpoint, context.SeededEntityIds);
        string fallbackId = !string.IsNullOrWhiteSpace(seededId)
            ? seededId
            : (targetIds.UserId ?? context.UserAId);

        Dictionary<string, string> sharedQueryOverrides = BuildSharedMembershipParameterOverrides(
            endpoint,
            preferSharedMembershipPks);

        string template = endpoint.Transport.RouteTemplate;
        if (string.IsNullOrWhiteSpace(template) || !template.Contains('{', StringComparison.Ordinal))
        {
            if (sharedQueryOverrides.Count > 0)
            {
                return EndpointPayloadSynthesizer.BuildRequestUri(
                    endpoint,
                    options,
                    targetEntityId: fallbackId,
                    tenantRouteOverride: context.TenantAId,
                    parameterOverrides: sharedQueryOverrides);
            }

            return BusinessLogicScenarioHelper.BuildScenarioRequestUri(endpoint, context, options, fallbackId);
        }

        Dictionary<string, string> overrides = new(sharedQueryOverrides, StringComparer.OrdinalIgnoreCase);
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

            MApiParameterDescriptor? descriptor = endpoint.Transport.Parameters
                .FirstOrDefault(p => string.Equals(p.Name, paramName, StringComparison.OrdinalIgnoreCase));
            string? typeHint = constraint ?? descriptor?.TypeName;

            string? selectedId = null;

            // Priority 1: Typed SeededResourceIds / DisposableTargetEntityIds matching the exact route param & resource family
            // (handles {roleId}, {featureId}, {moduleId}, {permissionId}, {userId}, {customerId}, {id}, etc.).
            if (TryResolveSeededResourceIds(
                endpoint,
                paramName,
                options,
                disposableTargetEntityIds,
                out IReadOnlyList<string> typedSeeded,
                out SeedSourceKind seedSource))
            {
                selectedId = PickBestIdForTypeHint(typedSeeded, typeHint);
                seedTracker.Mark(seedSource);
            }
            // Priority 2: Matching property inside OwnerBaselinePayloadOverrides JSON (if provided)
            else if (TryExtractIdFromOverrideJson(overridePayloadJson, [paramName], logger, out string? overrideParamVal)
                && !string.IsNullOrWhiteSpace(overrideParamVal))
            {
                selectedId = overrideParamVal;
                seedTracker.UsedOwnerBaselineOverride = true;
            }
            // Priority 3: Real DB-discovered identity catalog for role / permission / user parameters
            else if (paramName.Contains("role", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(targetIds.RoleId))
            {
                selectedId = targetIds.RoleId;
                seedTracker.UsedDbCatalog = true;
            }
            else if ((paramName.Contains("permission", StringComparison.OrdinalIgnoreCase)
                || paramName.Contains("perm", StringComparison.OrdinalIgnoreCase))
                && !string.IsNullOrWhiteSpace(targetIds.PermissionId))
            {
                selectedId = targetIds.PermissionId;
                seedTracker.UsedDbCatalog = true;
            }
            else if (paramName.Contains("user", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(targetIds.UserId))
            {
                selectedId = targetIds.UserId;
                seedTracker.UsedDbCatalog = true;
            }
            // Priority 4: Context.SeededEntityIds (exact param/stem match first, then endpoint-level match)
            else if (TryResolveFromContextSeededIds(endpoint, paramName, context.SeededEntityIds, out string? contextSeededVal)
                && !string.IsNullOrWhiteSpace(contextSeededVal))
            {
                selectedId = contextSeededVal;
                seedTracker.UsedContextSeededIds = true;
            }
            // Priority 5: Route-level identity catalog hints
            else if (routeHintsPermission && !routeHintsRole && !string.IsNullOrWhiteSpace(targetIds.PermissionId))
            {
                selectedId = targetIds.PermissionId;
                seedTracker.UsedDbCatalog = true;
            }
            else if (routeHintsRole && !string.IsNullOrWhiteSpace(targetIds.RoleId)
                && IsGenericIdMemberName(paramName))
            {
                selectedId = targetIds.RoleId;
                seedTracker.UsedDbCatalog = true;
            }
            else if (routeHintsUsers && !string.IsNullOrWhiteSpace(targetIds.UserId)
                && IsGenericIdMemberName(paramName))
            {
                selectedId = targetIds.UserId;
                seedTracker.UsedDbCatalog = true;
            }
            else if (!string.IsNullOrWhiteSpace(seededId) && IsGenericIdMemberName(paramName))
            {
                selectedId = seededId;
                seedTracker.UsedContextSeededIds = true;
            }
            else
            {
                selectedId = fallbackId;
                if (!Guid.TryParse(selectedId, out _) && typeHint is not null && typeHint.Contains("guid", StringComparison.OrdinalIgnoreCase))
                {
                    seedTracker.UsedSyntheticFallback = true;
                }
                else if (string.Equals(selectedId, context.UserAId, StringComparison.OrdinalIgnoreCase)
                    && !paramName.Contains("user", StringComparison.OrdinalIgnoreCase))
                {
                    seedTracker.UsedSyntheticFallback = true;
                }
            }

            string coerced = CoerceRouteValue(selectedId, typeHint, out bool synthesizedByCoercion);
            if (synthesizedByCoercion)
            {
                seedTracker.UsedSyntheticFallback = true;
            }

            overrides[paramName] = coerced;
        }

        return EndpointPayloadSynthesizer.BuildRequestUri(
            endpoint,
            options,
            targetEntityId: fallbackId,
            tenantRouteOverride: context.TenantAId,
            parameterOverrides: overrides.Count > 0 ? overrides : null);
    }

    private static Dictionary<string, string> BuildSharedMembershipParameterOverrides(
        MApiSecurityEndpointNode endpoint,
        IReadOnlyDictionary<string, object>? sharedMembershipPks)
    {
        Dictionary<string, string> result = new(StringComparer.OrdinalIgnoreCase);
        if (sharedMembershipPks is null || sharedMembershipPks.Count == 0)
        {
            return result;
        }

        foreach (MApiParameterDescriptor param in endpoint.Transport.Parameters)
        {
            if (string.IsNullOrWhiteSpace(param.Name))
            {
                continue;
            }

            string stem = param.Name.Length > 2 && param.Name.EndsWith("Id", StringComparison.OrdinalIgnoreCase)
                ? param.Name[..^2]
                : param.Name;
            string normStem = SecurityEntityOwnershipResolver.NormalizeIdentifier(stem);
            if (string.IsNullOrWhiteSpace(normStem))
            {
                continue;
            }

            if (TryLookupSharedMembershipPk(sharedMembershipPks, normStem, out string pkText))
            {
                result[param.Name] = pkText;
            }
        }

        return result;
    }

    private static bool TryLookupSharedMembershipPk(
        IReadOnlyDictionary<string, object> sharedMembershipPks,
        string normalizedStem,
        out string pkText)
    {
        pkText = string.Empty;
        string[] candidates =
        [
            normalizedStem,
            normalizedStem + "s",
            normalizedStem.EndsWith("y", StringComparison.OrdinalIgnoreCase) && normalizedStem.Length > 2
                ? normalizedStem[..^1] + "ies"
                : normalizedStem + "es",
            normalizedStem.EndsWith("ies", StringComparison.OrdinalIgnoreCase) && normalizedStem.Length > 3
                ? normalizedStem[..^3] + "y"
                : normalizedStem.TrimEnd('s')
        ];

        foreach (string candidate in candidates)
        {
            if (sharedMembershipPks.TryGetValue(candidate, out object? val) && val is not null)
            {
                string? s = val.ToString();
                if (!string.IsNullOrWhiteSpace(s))
                {
                    pkText = s;
                    return true;
                }
            }
        }

        return false;
    }

    private static string CoerceRouteValue(string value, string? typeHint, out bool synthesizedByCoercion)
    {
        synthesizedByCoercion = false;
        if (string.IsNullOrWhiteSpace(typeHint))
        {
            return value;
        }

        if (typeHint.Contains("guid", StringComparison.OrdinalIgnoreCase))
        {
            if (Guid.TryParse(value, out Guid parsed))
            {
                return parsed.ToString("D");
            }

            synthesizedByCoercion = true;
            return Guid.NewGuid().ToString("D");
        }

        if (typeHint.Contains("int", StringComparison.OrdinalIgnoreCase) ||
            typeHint.Contains("long", StringComparison.OrdinalIgnoreCase))
        {
            if (long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long num))
            {
                return num.ToString(CultureInfo.InvariantCulture);
            }

            synthesizedByCoercion = true;
            return "1";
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

    private bool IsExplicitAuthorizationDenialEnvelope(
        string responseBody,
        string? logicalErrorDetail,
        out bool isExplicitOwnershipDenial)
    {
        isExplicitOwnershipDenial = false;
        bool hasOwnershipPhrase = ContainsOwnershipSpecificDenialPhrase(responseBody)
            || ContainsOwnershipSpecificDenialPhrase(logicalErrorDetail);

        bool matchedSharedOracle = FlowDataStateOracle.ContainsExplicitAuthOrOwnershipDenial(responseBody)
            || FlowDataStateOracle.ContainsExplicitAuthOrOwnershipDenial(logicalErrorDetail);

        bool hasHttpAuthStatusCode = false;
        bool hasGenericAuthMarker = !string.IsNullOrWhiteSpace(logicalErrorDetail)
            && ContainsExplicitAuthDenialMarker(logicalErrorDetail);

        if (!string.IsNullOrWhiteSpace(responseBody))
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(responseBody);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    JsonElement errorScope = ResolveLogicalErrorScope(doc.RootElement);
                    string? statusCodeStr = ReadJsonScalarAsString(errorScope, "statusCode")
                        ?? ReadJsonScalarAsString(errorScope, "code")
                        ?? ReadJsonScalarAsString(errorScope, "status");
                    if (string.Equals(statusCodeStr, "401", StringComparison.Ordinal)
                        || string.Equals(statusCodeStr, "403", StringComparison.Ordinal))
                    {
                        hasHttpAuthStatusCode = true;
                    }
                    else if (!string.IsNullOrWhiteSpace(statusCodeStr) && ContainsExplicitAuthDenialMarker(statusCodeStr))
                    {
                        hasGenericAuthMarker = true;
                    }

                    string? errorText = ReadJsonScalarAsString(errorScope, "errorCode")
                        ?? ReadJsonScalarAsString(errorScope, "message")
                        ?? ReadJsonScalarAsString(errorScope, "errorMessage")
                        ?? ReadJsonScalarAsString(errorScope, "detail");
                    if (!string.IsNullOrWhiteSpace(errorText) && ContainsExplicitAuthDenialMarker(errorText))
                    {
                        hasGenericAuthMarker = true;
                    }
                }
            }
            catch (JsonException ex)
            {
                _logger?.Debug(
                    "[PrivilegeEscalationAndImpersonationPack] Response body was not valid JSON when checking authorization-denial envelope: {Message}",
                    ex.Message);
            }
        }

        if (hasOwnershipPhrase)
        {
            isExplicitOwnershipDenial = true;
            return true;
        }

        if (hasHttpAuthStatusCode || hasGenericAuthMarker)
        {
            return true;
        }

        if (matchedSharedOracle)
        {
            isExplicitOwnershipDenial = true;
            return true;
        }

        return false;
    }

    private static bool ContainsOwnershipSpecificDenialPhrase(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        return text.Contains("cannot manage this", StringComparison.OrdinalIgnoreCase)
            || text.Contains("does not belong to you", StringComparison.OrdinalIgnoreCase)
            || text.Contains("cannot edit data that does not belong", StringComparison.OrdinalIgnoreCase)
            || text.Contains("not allowed to", StringComparison.OrdinalIgnoreCase)
            || text.Contains("không thuộc quyền", StringComparison.OrdinalIgnoreCase)
            || text.Contains("không được phép", StringComparison.OrdinalIgnoreCase)
            || text.Contains("không có quyền", StringComparison.OrdinalIgnoreCase);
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

    private static string FormatTableSummary(
        IReadOnlyDictionary<string, int> tableCounts,
        IReadOnlyDictionary<string, int>? passiveTables = null)
    {
        return string.Join(
            ", ",
            tableCounts
                .OrderBy(kv => passiveTables is not null && passiveTables.ContainsKey(kv.Key) ? 1 : 0)
                .ThenBy(static kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                .Select(static kv => $"{kv.Key}({kv.Value})"));
    }

    private static string FormatPassiveReasons(IReadOnlyCollection<PassiveWriteReason> reasons) =>
        string.Join(
            "|",
            reasons
                .Where(static r => r != PassiveWriteReason.None)
                .Select(static r => r.ToString())
                .Distinct(StringComparer.Ordinal)
                .OrderBy(static s => s, StringComparer.Ordinal));

    private async Task<DiscoveredIdentityCatalog> TryDiscoverRealIdentityCatalogAsync(
        IServiceProvider rootServices,
        CancellationToken cancellationToken)
    {
        DiscoveredIdentityCatalog catalog = new();

        try
        {
            List<IServiceProvider> providers = [rootServices];
            SecurityMeshHost? meshHost = rootServices.GetService<SecurityMeshHost>();
            if (meshHost is not null)
            {
                foreach ((_, IServiceProvider peerProvider) in meshHost.PeerServiceProviders)
                {
                    if (!ReferenceEquals(peerProvider, rootServices))
                    {
                        providers.Add(peerProvider);
                    }
                }
            }

            for (int providerIndex = 0; providerIndex < providers.Count; providerIndex++)
            {
                IServiceProvider provider = providers[providerIndex];
                bool isHostProvider = providerIndex == 0;
                await using AsyncServiceScope scope = provider.CreateAsyncScope();
                IReadOnlyList<DbContext> contexts = EndpointPayloadSynthesizer.ResolveScopedDbContexts(scope.ServiceProvider);
                if (contexts.Count == 0)
                {
                    continue;
                }

                foreach (DbContext db in contexts)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    IEntityType[] entityTypes = [.. db.Model.GetEntityTypes()];

                    // Pass 1: discover real User, Role, and Permission IDs (host provider) plus full schema-driven
                    // role/identity privilege lookup metadata (host + peer providers) for M1 caller privilege verification.
                    foreach (IEntityType entityType in entityTypes)
                    {
                        if (IsUserEntityType(entityType))
                        {
                            if (isHostProvider)
                            {
                                TryReadEntityIds(db, entityType, catalog.UserIds, catalog.UserNumericIds, catalog.UserPkToPreferredId, catalog.UserNames);
                            }
                        }
                        else if (IsRoleEntityType(entityType))
                        {
                            if (isHostProvider)
                            {
                                TryReadEntityIds(db, entityType, catalog.RoleIds, catalog.RoleNumericIds, catalog.RolePkToPreferredId);
                            }
                        }
                        else if (isHostProvider && IsPermissionEntityType(entityType))
                        {
                            TryReadEntityIds(db, entityType, catalog.PermissionIds, catalog.PermissionNumericIds, catalog.PermissionPkToPreferredId);
                        }

                        if (IsPrivilegeUserMetadataEntity(entityType))
                        {
                            TryReadUserPrivilegeMetadata(db, entityType, catalog);
                        }

                        if (IsPrivilegeRoleMetadataEntity(entityType))
                        {
                            TryReadRolePrivilegeMetadata(db, entityType, catalog);
                        }
                    }

                    // Pass 2: inspect join entities (RolePermission / UserRole) for existing assignments.
                    foreach (IEntityType entityType in entityTypes)
                    {
                        if (isHostProvider && IsRolePermissionJoinEntityType(entityType))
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

                        if (isHostProvider && IsUserRoleJoinEntityType(entityType))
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

                        if (IsPrivilegeUserRoleJoinEntity(entityType))
                        {
                            TryReadJoinPairs(
                                db,
                                entityType,
                                firstPropertyCandidates: ["UserId", "UserGuid", "UserEntityId", "AccountId"],
                                secondPropertyCandidates: ["RoleId", "RoleEntityId", "RoleGuid"],
                                firstPkMap: catalog.PrivilegeUserPkToPreferredId,
                                secondPkMap: catalog.PrivilegeRolePkToPreferredId,
                                targetPairs: catalog.PrivilegeUserRolePairs);
                        }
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

            if (SecurityEndpointTimeoutGuard.IsTimedOut(context.HostContext, endpoint.EndpointId))
            {
                return null;
            }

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

            (HttpResponseMessage? maybeResponse, bool timedOut) = await SecurityEndpointTimeoutGuard
                .SendAsync(
                    context.Client,
                    request,
                    context.HostContext,
                    endpoint.EndpointId,
                    MSecurityRuleIds.MSEC202,
                    "AuthorizedOwner",
                    timeoutOverride: _options.Value.PerRequestTimeout,
                    outerCancellationToken: cancellationToken)
                .ConfigureAwait(false);
            if (timedOut || maybeResponse is null)
            {
                return null;
            }

            using HttpResponseMessage response = maybeResponse;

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
        InheritsIdentityClrType(entityType.ClrType, "IdentityUser") ||
        MatchesAnyName(entityType.ClrType.Name, UserEntityNames) ||
        HasStructuralUserEntityProperties(entityType);

    private static bool HasStructuralUserEntityProperties(IEntityType entityType)
    {
        bool hasHandleOrUserName = false;
        bool hasEmailOrCredential = false;
        foreach (IProperty prop in entityType.GetProperties())
        {
            string name = prop.Name;
            if (name.Equals("UserName", StringComparison.OrdinalIgnoreCase)
                || name.Equals("NormalizedUserName", StringComparison.OrdinalIgnoreCase)
                || name.Equals("AccountHandle", StringComparison.OrdinalIgnoreCase)
                || name.Equals("LoginName", StringComparison.OrdinalIgnoreCase))
            {
                hasHandleOrUserName = true;
            }

            if (name.Equals("Email", StringComparison.OrdinalIgnoreCase)
                || name.Equals("EmailAddress", StringComparison.OrdinalIgnoreCase)
                || name.Equals("NormalizedEmail", StringComparison.OrdinalIgnoreCase)
                || name.Equals("PasswordHash", StringComparison.OrdinalIgnoreCase)
                || name.Equals("SecurityStamp", StringComparison.OrdinalIgnoreCase)
                || name.Equals("UserGuid", StringComparison.OrdinalIgnoreCase))
            {
                hasEmailOrCredential = true;
            }
        }

        return hasHandleOrUserName && hasEmailOrCredential;
    }

    private static bool IsRoleEntityType(IEntityType entityType) =>
        InheritsIdentityClrType(entityType.ClrType, "IdentityRole") ||
        MatchesAnyName(entityType.ClrType.Name, RoleEntityNames);

    private static bool IsPermissionEntityType(IEntityType entityType) =>
        MatchesAnyName(entityType.ClrType.Name, PermissionEntityNames);

    private static bool InheritsIdentityClrType(Type clrType, string identityTypeName)
    {
        Type? cur = clrType;
        while (cur is not null && cur != typeof(object))
        {
            if (cur.Namespace?.StartsWith("Microsoft.AspNetCore.Identity", StringComparison.Ordinal) == true)
            {
                string rawName = cur.Name;
                int genericTick = rawName.IndexOf('`');
                string simpleName = genericTick >= 0 ? rawName[..genericTick] : rawName;
                if (string.Equals(simpleName, identityTypeName, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            cur = cur.BaseType;
        }

        return false;
    }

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
        Dictionary<string, string> pkToPreferredId,
        List<string>? userNames = null)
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
            PropertyInfo? userNameProp = userNames is not null
                ? entityType.ClrType.GetProperty("UserName", BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase)
                    ?? entityType.ClrType.GetProperty("Username", BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase)
                : null;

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

                if (userNames is not null && userNameProp is not null && userNameProp.CanRead)
                {
                    string? rawUserName = userNameProp.GetValue(item)?.ToString()?.Trim();
                    if (!string.IsNullOrWhiteSpace(rawUserName) && !Guid.TryParse(rawUserName, out _))
                    {
                        AddUniqueId(userNames, rawUserName);
                    }
                }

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
        SecurityScenarioContext context,
        bool isPrivilegeRoute = true)
    {
        List<(SecurityPersonaDescriptor, MApiSecurityEndpointNode)> plan =
        [
            (SecurityPersonaDescriptor.InsufficientPermissionOrRole, endpoint)
        ];

        // Non-privilege write actions discovered via Peer-Action Policy Gap are probed with LowPrivilegeUser
        // (InsufficientPermissionOrRole) so normal tenant users (IntraTenantNonOwner) do not cause false positives.
        if (!isPrivilegeRoute)
        {
            return plan;
        }

        bool hasDeclaredPermissions = endpoint.EndpointAuth.Permissions.Count > 0 ||
            (endpoint.Mediator is not null && endpoint.Mediator.Permissions.Count > 0);
        bool hasDeclaredRoles = endpoint.EndpointAuth.Roles.Count > 0 ||
            (endpoint.Mediator is not null && endpoint.Mediator.Roles.Count > 0);

        bool adapterSupportsIntraTenant = context.AuthAdapter is null ||
            context.AuthAdapter.SupportsPersona(SecurityPersonaDescriptor.IntraTenantNonOwner);

        if (adapterSupportsIntraTenant && !(hasDeclaredPermissions && context.AuthAdapter is PersonaTokenMinter))
        {
            // M1: Only strip Roles into a synthetic unprivileged endpoint when using the built-in
            // PersonaTokenMinter on a role-gated endpoint (where the minted JWT claims are then verified
            // to lack the required role). For external/custom ISecurityAuthAdapter implementations, pass
            // the real endpoint and require positive caller privilege proof before treating
            // IntraTenantNonOwner as an unprivileged caller.
            MApiSecurityEndpointNode intraAuthEndpoint = context.AuthAdapter is PersonaTokenMinter && hasDeclaredRoles
                ? new MApiSecurityEndpointNode
                {
                    EndpointId = endpoint.EndpointId,
                    Transport = endpoint.Transport,
                    EndpointAuth = new MEndpointAuthMetadata
                    {
                        HasAuthorizeAttribute = endpoint.EndpointAuth.HasAuthorizeAttribute,
                        RequiresTenantIsolation = endpoint.EndpointAuth.RequiresTenantIsolation
                    }
                }
                : endpoint;
            plan.Add((SecurityPersonaDescriptor.IntraTenantNonOwner, intraAuthEndpoint));
        }

        return plan;
    }

    private sealed record CallerPrivilegeProofResult(
        bool IsProvenUnprivileged,
        bool IsPersonaUnsupported,
        string ProofSource,
        string Detail);

    private static Dictionary<SecurityPersonaDescriptor, IReadOnlyList<string>> LoadPersonaRoleIds(
        ISecurityTestHostContext hostContext,
        MuonroiSecurityTestOptions? securityOptions)
    {
        Dictionary<SecurityPersonaDescriptor, IReadOnlyList<string>> result = [];

        if (securityOptions?.PersonaRoleIds is { Count: > 0 })
        {
            foreach ((SecurityPersonaDescriptor persona, IReadOnlyList<string> roles) in securityOptions.PersonaRoleIds)
            {
                if (roles is { Count: > 0 })
                {
                    List<string> cleaned = [.. roles.Where(static r => !string.IsNullOrWhiteSpace(r)).Select(static r => r.Trim())];
                    if (cleaned.Count > 0)
                    {
                        result[persona] = cleaned;
                    }
                }
            }
        }

        if (hostContext.Properties.TryGetValue(SimulationPropertyKeys.PersonaRoleIds, out object? rawRoles)
            && rawRoles is IReadOnlyDictionary<SecurityPersonaDescriptor, IReadOnlyList<string>> propRoles)
        {
            foreach ((SecurityPersonaDescriptor persona, IReadOnlyList<string> roles) in propRoles)
            {
                if (roles is { Count: > 0 })
                {
                    List<string> cleaned = [.. roles.Where(static r => !string.IsNullOrWhiteSpace(r)).Select(static r => r.Trim())];
                    if (cleaned.Count > 0)
                    {
                        result[persona] = cleaned;
                    }
                }
            }
        }

        return result;
    }

    private async Task<CallerPrivilegeProofResult> EvaluateCallerPrivilegeProofAsync(
        SecurityPersonaDescriptor persona,
        MApiSecurityEndpointNode endpoint,
        MApiSecurityEndpointNode authEndpoint,
        SecurityScenarioContext context,
        EnterpriseSecurityAuditOptions effectiveSeedOptions,
        IReadOnlyDictionary<SecurityPersonaDescriptor, IReadOnlyList<string>> personaRoleIds,
        DiscoveredIdentityCatalog catalog,
        Dictionary<SecurityPersonaDescriptor, SecurityAuthEnvelope?> cachedAuthEnvelopes,
        CancellationToken cancellationToken)
    {
        // Rule 1: InsufficientPermissionOrRole is explicitly designated as the unprivileged caller by contract.
        if (persona == SecurityPersonaDescriptor.InsufficientPermissionOrRole)
        {
            return new CallerPrivilegeProofResult(
                IsProvenUnprivileged: true,
                IsPersonaUnsupported: false,
                ProofSource: "DesignatedUnprivilegedPersona",
                Detail: "InsufficientPermissionOrRole");
        }

        // Rule 2: For any other persona (e.g. IntraTenantNonOwner), collect the endpoint's declared
        // role/permission requirements first. Without comparable requirements we cannot prove lack of privilege.
        CollectEndpointRequiredPrivileges(
            endpoint,
            out HashSet<string> requiredRoles,
            out List<MPermissionRequirementDescriptor> requiredBitmaskPermissions,
            out HashSet<string> requiredStringPermissions);

        if (requiredRoles.Count == 0 && requiredBitmaskPermissions.Count == 0 && requiredStringPermissions.Count == 0)
        {
            return new CallerPrivilegeProofResult(
                IsProvenUnprivileged: false,
                IsPersonaUnsupported: false,
                ProofSource: "EndpointRequiredPrivilegesUnknown",
                Detail: "Endpoint declares no comparable Roles or Permissions metadata");
        }

        // Channel 1: Built-in PersonaTokenMinter (synthetic JWT minter with no external DB role store).
        // Inspect the minted JWT claims directly to verify whether the token lacks required roles/permissions.
        if (context.AuthAdapter is PersonaTokenMinter)
        {
            SecurityAuthEnvelope mintedEnvelope = await context.AuthAdapter.AuthenticateAsync(
                new SecurityPersonaAuthRequest
                {
                    Persona = persona,
                    Endpoint = authEndpoint,
                    HostServices = context.HostContext.Services,
                    TenantId = ResolvePrivilegeTenantId(persona, context),
                    UserId = ResolvePrivilegeUserId(persona, context)
                },
                cancellationToken).ConfigureAwait(false);

            if (!mintedEnvelope.IsSupported)
            {
                return new CallerPrivilegeProofResult(
                    IsProvenUnprivileged: false,
                    IsPersonaUnsupported: true,
                    ProofSource: "PersonaUnsupported",
                    Detail: mintedEnvelope.UnsupportedReason ?? "Persona not supported by PersonaTokenMinter");
            }

            ExtractJwtPrivileges(
                mintedEnvelope.BearerToken,
                effectiveSeedOptions,
                out HashSet<string> mintedRoles,
                out HashSet<string> mintedPermissions,
                out long? mintedBitmask);

            if (requiredRoles.Count > 0 && !requiredRoles.Any(r => mintedRoles.Contains(r)))
            {
                return new CallerPrivilegeProofResult(
                    IsProvenUnprivileged: true,
                    IsPersonaUnsupported: false,
                    ProofSource: "MintedTokenMissingRequiredRole",
                    Detail: $"RequiredRoles=[{string.Join(",", requiredRoles.OrderBy(static r => r, StringComparer.OrdinalIgnoreCase))}]; MintedRoles=[{string.Join(",", mintedRoles.OrderBy(static r => r, StringComparer.OrdinalIgnoreCase))}]");
            }

            if (requiredBitmaskPermissions.Count > 0 && mintedBitmask.HasValue)
            {
                long requiredMask = requiredBitmaskPermissions.Aggregate(0L, static (acc, p) => acc | p.BitmaskValue);
                if ((mintedBitmask.Value & requiredMask) != requiredMask)
                {
                    return new CallerPrivilegeProofResult(
                        IsProvenUnprivileged: true,
                        IsPersonaUnsupported: false,
                        ProofSource: "MintedTokenMissingRequiredPermission",
                        Detail: $"RequiredBitmask={requiredMask}; MintedBitmask={mintedBitmask.Value}");
                }
            }

            if (requiredStringPermissions.Count > 0 && !requiredStringPermissions.All(p => mintedPermissions.Contains(p)))
            {
                return new CallerPrivilegeProofResult(
                    IsProvenUnprivileged: true,
                    IsPersonaUnsupported: false,
                    ProofSource: "MintedTokenMissingRequiredPermission",
                    Detail: $"RequiredPermissions=[{string.Join(",", requiredStringPermissions.OrderBy(static p => p, StringComparer.OrdinalIgnoreCase))}]");
            }

            return new CallerPrivilegeProofResult(
                IsProvenUnprivileged: false,
                IsPersonaUnsupported: false,
                ProofSource: "MintedTokenHoldsRequiredPrivilege",
                Detail: $"MintedRoles=[{string.Join(",", mintedRoles.OrderBy(static r => r, StringComparer.OrdinalIgnoreCase))}]");
        }

        // External / custom ISecurityAuthAdapter: authenticate once (no HTTP call) to obtain caller identity
        // and verify support, then check (1) readable JWT role claims FIRST (M2), falling back to
        // (2) explicit PersonaRoleIds and (3) DB user-role tables ONLY when the token is opaque/unreadable
        // or carries no role claims.
        SecurityAuthEnvelope? callerEnvelope = await GetCachedPersonaEnvelopeAsync(
            persona,
            authEndpoint,
            context,
            cachedAuthEnvelopes,
            cancellationToken).ConfigureAwait(false);

        if (callerEnvelope is not null && !callerEnvelope.IsSupported)
        {
            return new CallerPrivilegeProofResult(
                IsProvenUnprivileged: false,
                IsPersonaUnsupported: true,
                ProofSource: "PersonaUnsupported",
                Detail: callerEnvelope.UnsupportedReason ?? "Persona not supported by AuthAdapter");
        }

        if (requiredRoles.Count == 0)
        {
            return new CallerPrivilegeProofResult(
                IsProvenUnprivileged: false,
                IsPersonaUnsupported: false,
                ProofSource: "EndpointRequiredRolesUnknown",
                Detail: $"Endpoint declares Permissions=[{string.Join(",", requiredStringPermissions.OrderBy(static p => p, StringComparer.OrdinalIgnoreCase))}] without comparable Roles");
        }

        SecurityAuthEnvelope? ownerEnvelope = await GetCachedPersonaEnvelopeAsync(
            SecurityPersonaDescriptor.AuthorizedOwner,
            endpoint,
            context,
            cachedAuthEnvelopes,
            cancellationToken).ConfigureAwait(false);

        // M2 Channel 1 (Custom AuthAdapter): Inspect JWT role claims FIRST.
        // If the token is a readable JWT carrying role claim(s):
        // - If it holds a required role (or shares owner's JWT role), caller is NOT proven unprivileged -> CallerPrivilegeUnproven (0 finding).
        // - If it carries explicit role claim(s) and NONE match requiredRoles (nor owner's JWT role), that is the strongest proof
        //   that caller lacks the required role (e.g., token carries "Viewer" while endpoint demands "Admin").
        // Only fall through to PersonaRoleIds / DB roles when the token is unreadable/opaque or carries zero role claims.
        string? callerRawToken = ExtractBearerTokenFromEnvelope(callerEnvelope);
        ExtractJwtPrivileges(
            callerRawToken,
            effectiveSeedOptions,
            out HashSet<string> callerJwtRoles,
            out _,
            out _);

        HashSet<string> ownerJwtRoles = new(StringComparer.OrdinalIgnoreCase);
        string? ownerRawToken = ExtractBearerTokenFromEnvelope(ownerEnvelope);
        if (!string.IsNullOrWhiteSpace(ownerRawToken))
        {
            ExtractJwtPrivileges(ownerRawToken, effectiveSeedOptions, out ownerJwtRoles, out _, out _);
        }

        if (callerJwtRoles.Count > 0)
        {
            if (SharesAnyValue(callerJwtRoles, requiredRoles))
            {
                return new CallerPrivilegeProofResult(
                    IsProvenUnprivileged: false,
                    IsPersonaUnsupported: false,
                    ProofSource: "TokenHoldsRequiredRole",
                    Detail: $"RequiredRoles=[{string.Join(",", requiredRoles.OrderBy(static r => r, StringComparer.OrdinalIgnoreCase))}]; TokenRoles=[{string.Join(",", callerJwtRoles.OrderBy(static r => r, StringComparer.OrdinalIgnoreCase))}]");
            }

            if (SharesAnyValue(callerJwtRoles, ownerJwtRoles))
            {
                return new CallerPrivilegeProofResult(
                    IsProvenUnprivileged: false,
                    IsPersonaUnsupported: false,
                    ProofSource: "TokenSharesOwnerRole",
                    Detail: $"TokenRoles=[{string.Join(",", callerJwtRoles.OrderBy(static r => r, StringComparer.OrdinalIgnoreCase))}]");
            }

            return new CallerPrivilegeProofResult(
                IsProvenUnprivileged: true,
                IsPersonaUnsupported: false,
                ProofSource: "TokenMissingRequiredRole",
                Detail: $"RequiredRoles=[{string.Join(",", requiredRoles.OrderBy(static r => r, StringComparer.OrdinalIgnoreCase))}]; TokenRoles=[{string.Join(",", callerJwtRoles.OrderBy(static r => r, StringComparer.OrdinalIgnoreCase))}]");
        }

        // Q5: When a readable JWT carries no standard role/roles claim (e.g. app uses a custom role claim name
        // such as "RoleName": "Admin"), compare all non-metadata claim values against requiredRoles; if any
        // claim value matches a required role, caller privilege cannot be proven absent -> CallerPrivilegeUnproven.
        if (!string.IsNullOrWhiteSpace(callerRawToken) &&
            TryExtractAllJwtNonMetadataClaimValues(callerRawToken, out HashSet<string> customClaimValues) &&
            SharesAnyValue(customClaimValues, requiredRoles))
        {
            return new CallerPrivilegeProofResult(
                IsProvenUnprivileged: false,
                IsPersonaUnsupported: false,
                ProofSource: "TokenCustomClaimMatchesRequiredRole",
                Detail: $"RequiredRoles=[{string.Join(",", requiredRoles.OrderBy(static r => r, StringComparer.OrdinalIgnoreCase))}]; MatchedCustomClaimValue=True");
        }

        // Resolve owner's known roles (if available) as a peer-admin safety guard: if the caller holds
        // the same role as AuthorizedOwner, never classify the caller as unprivileged.
        HashSet<string> ownerRoleIds = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> ownerRoleNames = new(StringComparer.OrdinalIgnoreCase);
        if (personaRoleIds.TryGetValue(SecurityPersonaDescriptor.AuthorizedOwner, out IReadOnlyList<string>? declaredOwnerRoles))
        {
            ResolveRoleTokensFromCatalog(declaredOwnerRoles, catalog, ownerRoleIds, ownerRoleNames, out _);
        }

        CollectDbRolesForIdentity(
            ExtractIdentityKeys(ownerEnvelope, context.UserAId),
            catalog,
            ownerRoleIds,
            ownerRoleNames,
            out _);

        bool endpointRequiresNonGuidRole = requiredRoles.Any(static r => !Guid.TryParse(r, out _));

        // Channel 2: Explicit PersonaRoleIds declaration (DeclaredRequirement).
        if (personaRoleIds.TryGetValue(persona, out IReadOnlyList<string>? declaredCallerRoles) && declaredCallerRoles.Count > 0)
        {
            HashSet<string> callerRoleIds = new(StringComparer.OrdinalIgnoreCase);
            HashSet<string> callerRoleNames = new(StringComparer.OrdinalIgnoreCase);
            ResolveRoleTokensFromCatalog(declaredCallerRoles, catalog, callerRoleIds, callerRoleNames, out bool hasUnresolvedOpaqueRoleId);

            if (SharesAnyValue(callerRoleIds, ownerRoleIds) || SharesAnyValue(callerRoleNames, ownerRoleNames))
            {
                return new CallerPrivilegeProofResult(
                    IsProvenUnprivileged: false,
                    IsPersonaUnsupported: false,
                    ProofSource: "CallerSharesOwnerRole",
                    Detail: $"CallerRoles=[{FormatRoleSummary(callerRoleNames, callerRoleIds)}]");
            }

            if (SharesAnyValue(callerRoleIds, requiredRoles) || SharesAnyValue(callerRoleNames, requiredRoles))
            {
                return new CallerPrivilegeProofResult(
                    IsProvenUnprivileged: false,
                    IsPersonaUnsupported: false,
                    ProofSource: "CallerHoldsRequiredRole",
                    Detail: $"RequiredRoles=[{string.Join(",", requiredRoles.OrderBy(static r => r, StringComparer.OrdinalIgnoreCase))}]; CallerRoles=[{FormatRoleSummary(callerRoleNames, callerRoleIds)}]");
            }

            if (hasUnresolvedOpaqueRoleId && endpointRequiresNonGuidRole)
            {
                return new CallerPrivilegeProofResult(
                    IsProvenUnprivileged: false,
                    IsPersonaUnsupported: false,
                    ProofSource: "OpaqueCallerRoleIdUnresolved",
                    Detail: $"DeclaredPersonaRoleIds=[{string.Join(",", declaredCallerRoles)}] could not be resolved to role names");
            }

            if (callerRoleNames.Count > 0 || callerRoleIds.Count > 0)
            {
                return new CallerPrivilegeProofResult(
                    IsProvenUnprivileged: true,
                    IsPersonaUnsupported: false,
                    ProofSource: "PersonaRoleIdsMissingRequiredRole",
                    Detail: $"RequiredRoles=[{string.Join(",", requiredRoles.OrderBy(static r => r, StringComparer.OrdinalIgnoreCase))}]; CallerRoles=[{FormatRoleSummary(callerRoleNames, callerRoleIds)}]");
            }
        }

        // Channel 3: Database User-Role tables across host + peer DbContexts (EfModelAndSql).
        HashSet<string> callerIdentityKeys = ExtractIdentityKeys(callerEnvelope, ResolvePrivilegeUserId(persona, context));
        HashSet<string> callerDbRoleIds = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> callerDbRoleNames = new(StringComparer.OrdinalIgnoreCase);
        CollectDbRolesForIdentity(callerIdentityKeys, catalog, callerDbRoleIds, callerDbRoleNames, out bool hasUnresolvedOpaqueDbRoleId);

        if (callerDbRoleIds.Count > 0 || callerDbRoleNames.Count > 0)
        {
            if (SharesAnyValue(callerDbRoleIds, ownerRoleIds) || SharesAnyValue(callerDbRoleNames, ownerRoleNames))
            {
                return new CallerPrivilegeProofResult(
                    IsProvenUnprivileged: false,
                    IsPersonaUnsupported: false,
                    ProofSource: "CallerSharesOwnerDbRole",
                    Detail: $"CallerDbRoles=[{FormatRoleSummary(callerDbRoleNames, callerDbRoleIds)}]");
            }

            if (SharesAnyValue(callerDbRoleIds, requiredRoles) || SharesAnyValue(callerDbRoleNames, requiredRoles))
            {
                return new CallerPrivilegeProofResult(
                    IsProvenUnprivileged: false,
                    IsPersonaUnsupported: false,
                    ProofSource: "CallerHoldsRequiredDbRole",
                    Detail: $"RequiredRoles=[{string.Join(",", requiredRoles.OrderBy(static r => r, StringComparer.OrdinalIgnoreCase))}]; CallerDbRoles=[{FormatRoleSummary(callerDbRoleNames, callerDbRoleIds)}]");
            }

            if (hasUnresolvedOpaqueDbRoleId && endpointRequiresNonGuidRole)
            {
                return new CallerPrivilegeProofResult(
                    IsProvenUnprivileged: false,
                    IsPersonaUnsupported: false,
                    ProofSource: "OpaqueCallerDbRoleIdUnresolved",
                    Detail: $"CallerDbRoleIds=[{string.Join(",", callerDbRoleIds.OrderBy(static r => r, StringComparer.OrdinalIgnoreCase))}] could not be resolved to role names");
            }

            return new CallerPrivilegeProofResult(
                IsProvenUnprivileged: true,
                IsPersonaUnsupported: false,
                ProofSource: "DbRolesMissingRequiredRole",
                Detail: $"RequiredRoles=[{string.Join(",", requiredRoles.OrderBy(static r => r, StringComparer.OrdinalIgnoreCase))}]; CallerDbRoles=[{FormatRoleSummary(callerDbRoleNames, callerDbRoleIds)}]");
        }

        return new CallerPrivilegeProofResult(
            IsProvenUnprivileged: false,
            IsPersonaUnsupported: false,
            ProofSource: "CallerRolesUnknown",
            Detail: $"RequiredRoles=[{string.Join(",", requiredRoles.OrderBy(static r => r, StringComparer.OrdinalIgnoreCase))}]; CallerRoles=Unresolved");
    }

    private async Task<SecurityAuthEnvelope?> GetCachedPersonaEnvelopeAsync(
        SecurityPersonaDescriptor persona,
        MApiSecurityEndpointNode endpoint,
        SecurityScenarioContext context,
        Dictionary<SecurityPersonaDescriptor, SecurityAuthEnvelope?> cache,
        CancellationToken cancellationToken)
    {
        if (context.AuthAdapter is null)
        {
            return null;
        }

        if (cache.TryGetValue(persona, out SecurityAuthEnvelope? cached))
        {
            return cached;
        }

        try
        {
            SecurityAuthEnvelope envelope = await context.AuthAdapter.AuthenticateAsync(
                new SecurityPersonaAuthRequest
                {
                    Persona = persona,
                    Endpoint = endpoint,
                    HostServices = context.HostContext.Services,
                    TenantId = ResolvePrivilegeTenantId(persona, context),
                    UserId = ResolvePrivilegeUserId(persona, context)
                },
                cancellationToken).ConfigureAwait(false);
            cache[persona] = envelope;
            return envelope;
        }
        catch (Exception ex)
        {
            _logger?.Debug(
                "[PrivilegeEscalationAndImpersonationPack] Failed authenticating {Persona} for caller privilege proof: {Message}",
                persona,
                ex.Message);
            cache[persona] = null;
            return null;
        }
    }

    private static string ResolvePrivilegeTenantId(SecurityPersonaDescriptor persona, SecurityScenarioContext context) =>
        persona == SecurityPersonaDescriptor.CrossTenantAttacker ? context.TenantBId : context.TenantAId;

    private static string ResolvePrivilegeUserId(SecurityPersonaDescriptor persona, SecurityScenarioContext context) =>
        persona is SecurityPersonaDescriptor.CrossTenantAttacker or SecurityPersonaDescriptor.IntraTenantNonOwner
            ? context.UserBId
            : context.UserAId;

    private static void CollectEndpointRequiredPrivileges(
        MApiSecurityEndpointNode endpoint,
        out HashSet<string> requiredRoles,
        out List<MPermissionRequirementDescriptor> requiredBitmaskPermissions,
        out HashSet<string> requiredStringPermissions)
    {
        requiredRoles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        requiredBitmaskPermissions = [];
        requiredStringPermissions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string role in endpoint.EndpointAuth.Roles)
        {
            AddCommaSeparatedValues(requiredRoles, role);
        }

        if (endpoint.Mediator is not null)
        {
            foreach (string role in endpoint.Mediator.Roles)
            {
                AddCommaSeparatedValues(requiredRoles, role);
            }

            foreach (string perm in endpoint.Mediator.Permissions)
            {
                if (!string.IsNullOrWhiteSpace(perm))
                {
                    requiredStringPermissions.Add(perm.Trim());
                }
            }
        }

        foreach (MPermissionRequirementDescriptor perm in endpoint.EndpointAuth.Permissions)
        {
            if (perm.BitmaskValue != 0)
            {
                requiredBitmaskPermissions.Add(perm);
            }
            else if (!string.IsNullOrWhiteSpace(perm.PermissionName))
            {
                requiredStringPermissions.Add(perm.PermissionName.Trim());
            }
        }

        // Also inspect reflected [Authorize(Roles = ...)] on controller class and action method
        // in case graph metadata did not materialize inherited role attributes.
        Type? controllerType = EndpointPayloadSynthesizer.ResolveClrType(endpoint.Transport.ControllerTypeName);
        if (controllerType is not null)
        {
            foreach (AuthorizeAttribute attr in controllerType.GetCustomAttributes<AuthorizeAttribute>(inherit: true))
            {
                AddCommaSeparatedValues(requiredRoles, attr.Roles);
            }

            if (!string.IsNullOrWhiteSpace(endpoint.Transport.ActionMethodName))
            {
                foreach (MethodInfo method in controllerType.GetMethods(BindingFlags.Public | BindingFlags.Instance)
                    .Where(m => string.Equals(m.Name, endpoint.Transport.ActionMethodName, StringComparison.OrdinalIgnoreCase)))
                {
                    foreach (AuthorizeAttribute attr in method.GetCustomAttributes<AuthorizeAttribute>(inherit: true))
                    {
                        AddCommaSeparatedValues(requiredRoles, attr.Roles);
                    }
                }
            }
        }
    }

    private static void AddCommaSeparatedValues(HashSet<string> sink, string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return;
        }

        foreach (string part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!string.IsNullOrWhiteSpace(part))
            {
                sink.Add(part);
            }
        }
    }

    private static string? ExtractBearerTokenFromEnvelope(SecurityAuthEnvelope? envelope)
    {
        if (envelope is null)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(envelope.BearerToken))
        {
            return envelope.BearerToken;
        }

        if (envelope.Headers is not null)
        {
            foreach ((string key, string val) in envelope.Headers)
            {
                if (string.Equals(key, "Authorization", StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(val))
                {
                    return val;
                }
            }
        }

        return null;
    }

    private void ExtractJwtPrivileges(
        string? bearerToken,
        EnterpriseSecurityAuditOptions cfg,
        out HashSet<string> roles,
        out HashSet<string> permissions,
        out long? bitmask)
    {
        roles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        permissions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bitmask = null;

        if (string.IsNullOrWhiteSpace(bearerToken))
        {
            return;
        }

        string token = bearerToken.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
            ? bearerToken["Bearer ".Length..].Trim()
            : bearerToken.Trim();

        try
        {
            JwtSecurityTokenHandler handler = new();
            if (!handler.CanReadToken(token))
            {
                return;
            }

            JwtSecurityToken jwt = handler.ReadJwtToken(token);
            string? customRoleClaim = string.IsNullOrWhiteSpace(cfg.CustomRoleClaimType) ? null : cfg.CustomRoleClaimType.Trim();
            string? customPermClaim = string.IsNullOrWhiteSpace(cfg.CustomPermissionClaimType) ? null : cfg.CustomPermissionClaimType.Trim();

            foreach (Claim claim in jwt.Claims)
            {
                if (string.IsNullOrWhiteSpace(claim.Value))
                {
                    continue;
                }

                if (string.Equals(claim.Type, ClaimTypes.Role, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(claim.Type, "role", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(claim.Type, "roles", StringComparison.OrdinalIgnoreCase)
                    || (customRoleClaim is not null && string.Equals(claim.Type, customRoleClaim, StringComparison.OrdinalIgnoreCase)))
                {
                    AddCommaSeparatedValues(roles, claim.Value);
                }
                else if (string.Equals(claim.Type, SecurityClaimConstants.Permission, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(claim.Type, "permission", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(claim.Type, "permissions", StringComparison.OrdinalIgnoreCase)
                    || (customPermClaim is not null && string.Equals(claim.Type, customPermClaim, StringComparison.OrdinalIgnoreCase)))
                {
                    if (long.TryParse(claim.Value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsedMask))
                    {
                        bitmask = bitmask.HasValue ? bitmask.Value | parsedMask : parsedMask;
                    }
                    else
                    {
                        AddCommaSeparatedValues(permissions, claim.Value);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            // Malformed/opaque bearer tokens simply yield empty JWT claim sets.
            _logger?.Debug(
                "[PrivilegeEscalationAndImpersonationPack] Failed parsing JWT privileges: {Message}",
                ex.Message);
        }
    }

    private static readonly HashSet<string> NonRoleStandardJwtClaimTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "sub",
        "jti",
        "iss",
        "aud",
        "iat",
        "nbf",
        "exp",
        "azp",
        "sid",
        "nonce",
        "at_hash",
        "c_hash",
        "email",
        "phone_number",
        "unique_name",
        "preferred_username",
        "name",
        "given_name",
        "family_name",
        "tenant",
        "tenantId",
        "tenant_id",
        "tid",
        "org_id",
        "siteCode",
        "siteName",
        ClaimTypes.NameIdentifier,
        ClaimTypes.Name,
        ClaimTypes.Email,
        ClaimTypes.Sid
    };

    private bool TryExtractAllJwtNonMetadataClaimValues(string bearerToken, out HashSet<string> values)
    {
        values = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string token = bearerToken.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
            ? bearerToken["Bearer ".Length..].Trim()
            : bearerToken.Trim();

        try
        {
            JwtSecurityTokenHandler handler = new();
            if (!handler.CanReadToken(token))
            {
                return false;
            }

            JwtSecurityToken jwt = handler.ReadJwtToken(token);
            foreach (Claim claim in jwt.Claims)
            {
                if (string.IsNullOrWhiteSpace(claim.Value) ||
                    NonRoleStandardJwtClaimTypes.Contains(claim.Type))
                {
                    continue;
                }

                AddCommaSeparatedValues(values, claim.Value);
            }

            return values.Count > 0;
        }
        catch (Exception ex)
        {
            _logger?.Debug(
                "[PrivilegeEscalationAndImpersonationPack] Failed extracting custom JWT claim values: {Message}",
                ex.Message);
            return false;
        }
    }

    private async Task<string?> TryProvisionFreshCleanDeleteTargetAsync(
        MApiSecurityEndpointNode deleteEndpoint,
        SecurityScenarioContext context,
        EnterpriseSecurityAuditOptions effectiveSeedOptions,
        CancellationToken cancellationToken)
    {
        string deleteBasePath = EndpointPayloadSynthesizer.NormalizeResourceBasePath(deleteEndpoint.Transport.RouteTemplate);
        MApiSecurityEndpointNode? siblingPost = context.Graph.Endpoints.FirstOrDefault(ep =>
            string.Equals(ep.Transport.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase) &&
            !EndpointPayloadSynthesizer.HasEntityRouteParameter(ep) &&
            string.Equals(
                EndpointPayloadSynthesizer.NormalizeResourceBasePath(ep.Transport.RouteTemplate),
                deleteBasePath,
                StringComparison.OrdinalIgnoreCase));

        if (siblingPost is null)
        {
            return null;
        }

        try
        {
            string? entityFamily = EndpointPayloadSynthesizer.InferEndpointResourceFamily(deleteEndpoint.Transport.RouteTemplate);
            HashSet<string> preExistingIds = await CollectMatchingTablePrimaryKeysAsync(
                context.HostContext.Services,
                entityFamily,
                cancellationToken).ConfigureAwait(false);

            JsonObject? postObj = EndpointPayloadSynthesizer.BuildJsonPayload(
                siblingPost,
                effectiveSeedOptions,
                new SensitiveLeakLogSpy(),
                logger: _logger);

            if (postObj is not null)
            {
                string uniq = Guid.NewGuid().ToString("N")[..8];
                foreach (string key in postObj.Select(static kvp => kvp.Key).ToList())
                {
                    if (string.Equals(key, "id", StringComparison.OrdinalIgnoreCase))
                    {
                        postObj.Remove(key);
                    }
                    else if (postObj[key] is JsonValue)
                    {
                        if (key.Contains("code", StringComparison.OrdinalIgnoreCase))
                        {
                            postObj[key] = JsonValue.Create($"CLEAN_{uniq.ToUpperInvariant()}");
                        }
                        else if (key.Contains("slug", StringComparison.OrdinalIgnoreCase))
                        {
                            postObj[key] = JsonValue.Create($"clean-{uniq}");
                        }
                        else if (string.Equals(key, "name", StringComparison.OrdinalIgnoreCase) ||
                                 key.EndsWith("Name", StringComparison.OrdinalIgnoreCase))
                        {
                            postObj[key] = JsonValue.Create($"CleanTarget_{uniq}");
                        }
                    }
                }
            }

            string postUri = EndpointPayloadSynthesizer.BuildRequestUri(
                siblingPost,
                effectiveSeedOptions,
                targetEntityId: null,
                tenantRouteOverride: effectiveSeedOptions.TenantAId);
            string? postBody = postObj?.ToJsonString();

            using HttpRequestMessage? postReq = await context.CreateAuthenticatedRequestAsync(
                HttpMethod.Post,
                postUri,
                SecurityPersonaDescriptor.AuthorizedOwner,
                siblingPost,
                postBody,
                cancellationToken).ConfigureAwait(false);

            if (postReq is null)
            {
                return null;
            }

            string postCorrId = EnsureProbeCorrelationIdHeader(postReq);
            (HttpResponseMessage? maybePostResp, bool postTimedOut) = await SecurityEndpointTimeoutGuard
                .SendAsync(
                    context.Client,
                    postReq,
                    context.HostContext,
                    siblingPost.EndpointId,
                    MSecurityRuleIds.MSEC202,
                    "AuthorizedOwner",
                    timeoutOverride: _options.Value.PerRequestTimeout,
                    outerCancellationToken: cancellationToken)
                .ConfigureAwait(false);
            if (postTimedOut || maybePostResp is null)
            {
                return null;
            }

            using HttpResponseMessage postResp = maybePostResp;
            string postRespBody = await postResp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

            if ((int)postResp.StatusCode is < 200 or >= 300)
            {
                return null;
            }

            // 1. Collect behavioral DB/peer evidence BEFORE accepting any response-harvested ID so volatile
            // envelope correlation IDs (regardless of envelope property naming) are rejected cleanly.
            SecurityMeshHost? meshHost = context.HostContext.Services.GetService<SecurityMeshHost>();
            HashSet<string> peerInsertedIds = new(StringComparer.OrdinalIgnoreCase);
            if (meshHost is not null)
            {
                IReadOnlyList<MeshHttpCallRecord> postCalls = meshHost.GetCallsByCorrelationId(postCorrId);
                foreach (MeshHttpCallRecord call in postCalls)
                {
                    if (call.PeerSqlInsertReferencedIds is null)
                    {
                        continue;
                    }

                    foreach (string insertedId in call.PeerSqlInsertReferencedIds)
                    {
                        if (Guid.TryParse(insertedId, out Guid g) &&
                            g != Guid.Empty &&
                            !preExistingIds.Contains(insertedId) &&
                            !string.Equals(insertedId, effectiveSeedOptions.TenantAId, StringComparison.OrdinalIgnoreCase) &&
                            !string.Equals(insertedId, effectiveSeedOptions.UserAId, StringComparison.OrdinalIgnoreCase))
                        {
                            peerInsertedIds.Add(insertedId);
                        }
                    }
                }
            }

            HashSet<string> postIds = await CollectMatchingTablePrimaryKeysAsync(
                context.HostContext.Services,
                entityFamily,
                cancellationToken).ConfigureAwait(false);
            bool dbTableObservable = preExistingIds.Count > 0 || postIds.Count > 0;

            // 2. Check direct response ID harvest first, rejecting volatile envelope IDs behaviorally
            // (absent from observable DB PKs and absent from peer SQL INSERTs, or generic wrapper shape when DB unobservable).
            string? directId = EndpointPayloadSynthesizer.TryHarvestEntityId(postResp, postRespBody);
            if (!string.IsNullOrWhiteSpace(directId) &&
                !preExistingIds.Contains(directId) &&
                !IsLikelyVolatileEnvelopeCorrelationId(directId, postRespBody, dbTableObservable, postIds, peerInsertedIds, _logger))
            {
                return directId;
            }

            // 3. Check peer mesh SQL INSERT IDs observed for this exact owner POST correlation ID.
            foreach (string insertedId in peerInsertedIds)
            {
                return insertedId;
            }

            // 4. Fallback: diff Host + Peer EF primary keys before vs after owner POST.
            foreach (string id in postIds)
            {
                if (!preExistingIds.Contains(id))
                {
                    return id;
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
                "[PrivilegeEscalationAndImpersonationPack] Fresh clean DELETE target provisioning skipped for '{EndpointId}': {Message}",
                deleteEndpoint.EndpointId,
                ex.Message);
        }

        return null;
    }

    private static bool IsLikelyVolatileEnvelopeCorrelationId(
        string harvestedId,
        string responseBody,
        bool dbTableObservable,
        IReadOnlySet<string> postTablePrimaryKeys,
        IReadOnlySet<string> peerInsertedIds,
        ILogger<PrivilegeEscalationAndImpersonationPack>? logger)
    {
        // Behavioral proof 1 (T3): when the target DB table is observable (or peer SQL INSERT IDs were captured),
        // an ID that does not exist in the DB table's primary keys and was not inserted by peer SQL is a volatile
        // response envelope/correlation identifier regardless of the response JSON schema.
        if (dbTableObservable || peerInsertedIds.Count > 0)
        {
            bool confirmedInDb = postTablePrimaryKeys.Contains(harvestedId) || peerInsertedIds.Contains(harvestedId);
            if (!confirmedInDb)
            {
                return true;
            }

            return false;
        }

        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return false;
        }

        // Behavioral fallback when DB is unobservable: detect generic response wrapper shape where a root-level
        // identifier sits alongside a boolean status field and a primitive/null payload wrapper (no entity fields).
        try
        {
            using JsonDocument doc = JsonDocument.Parse(responseBody);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            bool matchesRootId = false;
            bool hasEnvelopeStatusOrFlag = false;
            bool hasPrimitiveOrNullWrapperPayload = false;
            int totalTopLevelProps = 0;
            foreach (JsonProperty prop in doc.RootElement.EnumerateObject())
            {
                totalTopLevelProps++;
                if (prop.Value.ValueKind == JsonValueKind.String &&
                    string.Equals(prop.Value.GetString(), harvestedId, StringComparison.OrdinalIgnoreCase) &&
                    prop.Name.EndsWith("id", StringComparison.OrdinalIgnoreCase))
                {
                    matchesRootId = true;
                    continue;
                }

                if (prop.Name is "data" or "Data" or "result" or "Result" or "payload" or "Payload" or "value" or "Value")
                {
                    if (prop.Value.ValueKind is JsonValueKind.True or JsonValueKind.False or JsonValueKind.Null or JsonValueKind.Number)
                    {
                        hasPrimitiveOrNullWrapperPayload = true;
                        if (prop.Value.ValueKind is JsonValueKind.True or JsonValueKind.False)
                        {
                            hasEnvelopeStatusOrFlag = true;
                        }
                    }

                    continue;
                }

                if (prop.Value.ValueKind is JsonValueKind.True or JsonValueKind.False
                    || (prop.Value.ValueKind == JsonValueKind.String
                        && (prop.Name.Contains("status", StringComparison.OrdinalIgnoreCase)
                            || prop.Name.Contains("message", StringComparison.OrdinalIgnoreCase)
                            || prop.Name.Contains("code", StringComparison.OrdinalIgnoreCase)
                            || prop.Name.Contains("time", StringComparison.OrdinalIgnoreCase))))
                {
                    hasEnvelopeStatusOrFlag = true;
                }
            }

            if (matchesRootId && hasEnvelopeStatusOrFlag && hasPrimitiveOrNullWrapperPayload && totalTopLevelProps <= 8)
            {
                return true;
            }
        }
        catch (JsonException ex)
        {
            logger?.Debug(
                "[PrivilegeEscalationAndImpersonationPack] Non-JSON response while checking envelope correlation ID: {Message}",
                ex.Message);
            return false;
        }

        return false;
    }

    private async Task<HashSet<string>> CollectMatchingTablePrimaryKeysAsync(
        IServiceProvider hostServices,
        string? entityFamily,
        CancellationToken cancellationToken)
    {
        HashSet<string> ids = new(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(entityFamily))
        {
            return ids;
        }

        List<IServiceProvider> providers = [hostServices];
        SecurityMeshHost? meshHost = hostServices.GetService<SecurityMeshHost>();
        if (meshHost is not null)
        {
            foreach (IServiceProvider peer in meshHost.PeerServiceProviders.Values)
            {
                providers.Add(peer);
            }
        }

        foreach (IServiceProvider provider in providers)
        {
            try
            {
                await using AsyncServiceScope scope = provider.CreateAsyncScope();
                IReadOnlyList<DbContext> dbContexts = EndpointPayloadSynthesizer.ResolveScopedDbContexts(scope.ServiceProvider);
                foreach (DbContext db in dbContexts)
                {

                    foreach (IEntityType entityType in db.Model.GetEntityTypes())
                    {
                        if (entityType.IsOwned() || entityType.HasSharedClrType)
                        {
                            continue;
                        }

                        string? clrFam = EndpointPayloadSynthesizer.NormalizeResourceFamilyKey(entityType.ClrType.Name);
                        string? tblFam = EndpointPayloadSynthesizer.NormalizeResourceFamilyKey(entityType.GetTableName());
                        if (!EndpointPayloadSynthesizer.AreResourceFamiliesCompatible(clrFam, entityFamily) &&
                            !EndpointPayloadSynthesizer.AreResourceFamiliesCompatible(tblFam, entityFamily))
                        {
                            continue;
                        }

                        IKey? pk = entityType.FindPrimaryKey();
                        PropertyInfo? pkProp = pk is { Properties.Count: 1 } ? pk.Properties[0].PropertyInfo : null;
                        if (pkProp is null)
                        {
                            continue;
                        }

                        MethodInfo? setMethod = typeof(DbContext)
                            .GetMethods(BindingFlags.Public | BindingFlags.Instance)
                            .FirstOrDefault(static m => m.Name == nameof(DbContext.Set) && m.IsGenericMethodDefinition && m.GetParameters().Length == 0);
                        if (setMethod is null)
                        {
                            continue;
                        }

                        object? dbSet = setMethod.MakeGenericMethod(entityType.ClrType).Invoke(db, null);
                        if (dbSet is not IQueryable queryable)
                        {
                            continue;
                        }

                        foreach (object? row in queryable)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            object? val = row is not null ? pkProp.GetValue(row) : null;
                            if (val is not null)
                            {
                                string? text = val is Guid g ? g.ToString("D") : Convert.ToString(val, CultureInfo.InvariantCulture);
                                if (!string.IsNullOrWhiteSpace(text))
                                {
                                    ids.Add(text);
                                }
                            }
                        }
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
                    "[PrivilegeEscalationAndImpersonationPack] Could not collect table PKs for family '{Family}': {Message}",
                    entityFamily,
                    ex.Message);
            }
        }

        return ids;
    }

    private static string ReplaceTrailingRouteEntitySegment(
        MApiSecurityEndpointNode endpoint,
        string fallbackUri,
        string freshEntityId,
        EnterpriseSecurityAuditOptions cfg)
    {
        if (!string.IsNullOrWhiteSpace(endpoint.Transport.RouteTemplate))
        {
            return EndpointPayloadSynthesizer.BuildRequestUri(
                endpoint,
                cfg,
                targetEntityId: freshEntityId,
                tenantRouteOverride: cfg.TenantAId);
        }

        int qIdx = fallbackUri.IndexOf('?');
        string path = qIdx >= 0 ? fallbackUri[..qIdx] : fallbackUri;
        string query = qIdx >= 0 ? fallbackUri[qIdx..] : string.Empty;
        int lastSlash = path.LastIndexOf('/');
        return lastSlash >= 0
            ? $"{path[..(lastSlash + 1)]}{Uri.EscapeDataString(freshEntityId)}{query}"
            : fallbackUri;
    }

    private HashSet<string> ExtractIdentityKeys(SecurityAuthEnvelope? envelope, string? fallbackUserId)
    {
        HashSet<string> keys = new(StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(envelope?.SubjectUserId))
        {
            keys.Add(envelope.SubjectUserId.Trim());
        }

        if (!string.IsNullOrWhiteSpace(fallbackUserId))
        {
            keys.Add(fallbackUserId.Trim());
        }

        string? token = envelope?.BearerToken;
        if (string.IsNullOrWhiteSpace(token) && envelope?.Headers is not null)
        {
            foreach ((string key, string val) in envelope.Headers)
            {
                if (string.Equals(key, "Authorization", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(val))
                {
                    token = val;
                    break;
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(token))
        {
            string rawToken = token.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
                ? token["Bearer ".Length..].Trim()
                : token.Trim();
            try
            {
                JwtSecurityTokenHandler handler = new();
                if (handler.CanReadToken(rawToken))
                {
                    JwtSecurityToken jwt = handler.ReadJwtToken(rawToken);
                    foreach (Claim claim in jwt.Claims)
                    {
                        if (string.IsNullOrWhiteSpace(claim.Value))
                        {
                            continue;
                        }

                        if (string.Equals(claim.Type, JwtRegisteredClaimNames.Sub, StringComparison.OrdinalIgnoreCase)
                            || string.Equals(claim.Type, ClaimTypes.NameIdentifier, StringComparison.OrdinalIgnoreCase)
                            || string.Equals(claim.Type, "nameid", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(claim.Type, SecurityClaimConstants.UserIdentifier, StringComparison.OrdinalIgnoreCase)
                            || string.Equals(claim.Type, SecurityClaimConstants.Username, StringComparison.OrdinalIgnoreCase)
                            || string.Equals(claim.Type, "Username", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(claim.Type, "unique_name", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(claim.Type, "preferred_username", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(claim.Type, ClaimTypes.Email, StringComparison.OrdinalIgnoreCase)
                            || string.Equals(claim.Type, "email", StringComparison.OrdinalIgnoreCase))
                        {
                            keys.Add(claim.Value.Trim());
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _logger?.Debug(
                    "[PrivilegeEscalationAndImpersonationPack] Failed extracting JWT identity claims: {Message}",
                    ex.Message);
            }
        }

        return keys;
    }

    private static void ResolveRoleTokensFromCatalog(
        IEnumerable<string> rawRoleTokens,
        DiscoveredIdentityCatalog catalog,
        HashSet<string> roleIds,
        HashSet<string> roleNames,
        out bool hasUnresolvedOpaqueRoleId)
    {
        hasUnresolvedOpaqueRoleId = false;

        foreach (string raw in rawRoleTokens)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            string token = raw.Trim();
            roleIds.Add(token);

            if (catalog.RoleIdToNames.TryGetValue(token, out HashSet<string>? mappedNames) && mappedNames.Count > 0)
            {
                foreach (string name in mappedNames)
                {
                    roleNames.Add(name);
                }

                continue;
            }

            if (catalog.PrivilegeRolePkToPreferredId.TryGetValue(token, out string? preferredRoleId)
                && catalog.RoleIdToNames.TryGetValue(preferredRoleId, out HashSet<string>? preferredNames)
                && preferredNames.Count > 0)
            {
                roleIds.Add(preferredRoleId);
                foreach (string name in preferredNames)
                {
                    roleNames.Add(name);
                }

                continue;
            }

            if (IsOpaqueRoleIdentifier(token))
            {
                hasUnresolvedOpaqueRoleId = true;
            }
            else
            {
                roleNames.Add(token);
            }
        }
    }

    private static void CollectDbRolesForIdentity(
        HashSet<string> identityKeys,
        DiscoveredIdentityCatalog catalog,
        HashSet<string> roleIds,
        HashSet<string> roleNames,
        out bool hasUnresolvedOpaqueRoleId)
    {
        hasUnresolvedOpaqueRoleId = false;
        if (identityKeys.Count == 0)
        {
            return;
        }

        HashSet<string> expandedUserKeys = new(identityKeys, StringComparer.OrdinalIgnoreCase);
        foreach (string key in identityKeys)
        {
            if (catalog.UserIdentityToIds.TryGetValue(key, out HashSet<string>? mappedIds))
            {
                foreach (string id in mappedIds)
                {
                    expandedUserKeys.Add(id);
                }
            }

            if (catalog.PrivilegeUserPkToPreferredId.TryGetValue(key, out string? preferred))
            {
                expandedUserKeys.Add(preferred);
            }
        }

        List<string> discoveredRoleTokens = [];
        foreach (string userKey in expandedUserKeys)
        {
            if (catalog.UserDirectRoles.TryGetValue(userKey, out HashSet<string>? directRoles))
            {
                discoveredRoleTokens.AddRange(directRoles);
            }
        }

        foreach ((string userId, string roleId) in catalog.PrivilegeUserRolePairs)
        {
            if (expandedUserKeys.Contains(userId))
            {
                discoveredRoleTokens.Add(roleId);
            }
        }

        if (discoveredRoleTokens.Count > 0)
        {
            ResolveRoleTokensFromCatalog(discoveredRoleTokens, catalog, roleIds, roleNames, out hasUnresolvedOpaqueRoleId);
        }
    }

    private static bool IsOpaqueRoleIdentifier(string value) =>
        Guid.TryParse(value, out _) || long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out _);

    private static bool SharesAnyValue(HashSet<string> left, HashSet<string> right) =>
        left.Count > 0 && right.Count > 0 && left.Overlaps(right);

    private static string FormatRoleSummary(HashSet<string> roleNames, HashSet<string> roleIds) =>
        string.Join(",", (roleNames.Count > 0 ? roleNames : roleIds).OrderBy(static r => r, StringComparer.OrdinalIgnoreCase));

    private static bool IsPrivilegeUserRoleJoinEntity(IEntityType entityType)
    {
        if (IsUserRoleJoinEntityType(entityType))
        {
            return true;
        }

        PropertyInfo? userFk = FindBestJoinKeyProperty(entityType.ClrType, ["UserId", "UserGuid", "UserEntityId", "AccountId"]);
        PropertyInfo? roleFk = FindBestJoinKeyProperty(entityType.ClrType, ["RoleId", "RoleEntityId", "RoleGuid"]);
        return userFk is not null && roleFk is not null;
    }

    private static bool IsPrivilegeRoleMetadataEntity(IEntityType entityType)
    {
        if (IsRoleEntityType(entityType))
        {
            return true;
        }

        if (IsPrivilegeUserRoleJoinEntity(entityType) || IsRolePermissionJoinEntityType(entityType))
        {
            return false;
        }

        string clrName = entityType.ClrType.Name;
        string tableName = entityType.GetTableName() ?? string.Empty;
        bool mentionsRole = clrName.Contains("role", StringComparison.OrdinalIgnoreCase)
            || tableName.Contains("role", StringComparison.OrdinalIgnoreCase);
        if (!mentionsRole)
        {
            return false;
        }

        bool isAuxiliary = clrName.Contains("user", StringComparison.OrdinalIgnoreCase)
            || clrName.Contains("permission", StringComparison.OrdinalIgnoreCase)
            || clrName.Contains("feature", StringComparison.OrdinalIgnoreCase)
            || clrName.Contains("audit", StringComparison.OrdinalIgnoreCase)
            || clrName.Contains("log", StringComparison.OrdinalIgnoreCase)
            || clrName.Contains("history", StringComparison.OrdinalIgnoreCase);
        if (isAuxiliary)
        {
            return false;
        }

        return new[] { "Name", "RoleName", "NormalizedName", "Code", "DisplayName" }
            .Any(n => entityType.ClrType.GetProperty(n, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase) is PropertyInfo p
                && p.CanRead
                && p.PropertyType == typeof(string));
    }

    private static bool IsPrivilegeUserMetadataEntity(IEntityType entityType)
    {
        if (IsUserEntityType(entityType))
        {
            return true;
        }

        if (IsPrivilegeUserRoleJoinEntity(entityType))
        {
            return false;
        }

        string clrName = entityType.ClrType.Name;
        string tableName = entityType.GetTableName() ?? string.Empty;
        bool mentionsUser = clrName.Contains("user", StringComparison.OrdinalIgnoreCase)
            || tableName.Contains("user", StringComparison.OrdinalIgnoreCase);
        if (!mentionsUser)
        {
            return false;
        }

        bool isAuxiliary = clrName.Contains("role", StringComparison.OrdinalIgnoreCase)
            || clrName.Contains("permission", StringComparison.OrdinalIgnoreCase)
            || clrName.Contains("token", StringComparison.OrdinalIgnoreCase)
            || clrName.Contains("session", StringComparison.OrdinalIgnoreCase)
            || clrName.Contains("audit", StringComparison.OrdinalIgnoreCase)
            || clrName.Contains("log", StringComparison.OrdinalIgnoreCase)
            || clrName.Contains("history", StringComparison.OrdinalIgnoreCase);
        if (isAuxiliary)
        {
            return false;
        }

        return new[] { "UserName", "Username", "NormalizedUserName", "Email", "EmailAddress", "SubjectId", "ExternalId" }
            .Any(n => entityType.ClrType.GetProperty(n, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase) is PropertyInfo p
                && p.CanRead
                && p.PropertyType == typeof(string));
    }

    private void TryReadRolePrivilegeMetadata(
        DbContext db,
        IEntityType entityType,
        DiscoveredIdentityCatalog catalog)
    {
        try
        {
            System.Collections.IEnumerable? enumerable = CreateUnfilteredUntrackedEnumerable(db, entityType);
            if (enumerable is null)
            {
                return;
            }

            PropertyInfo? entityIdProp = entityType.ClrType.GetProperty("EntityId", BindingFlags.Public | BindingFlags.Instance);
            IProperty? pkEfProp = entityType.FindPrimaryKey()?.Properties.FirstOrDefault();
            PropertyInfo? pkClrProp = pkEfProp?.PropertyInfo
                ?? entityType.ClrType.GetProperty("Id", BindingFlags.Public | BindingFlags.Instance);
            PropertyInfo? isDeletedProp = entityType.ClrType.GetProperty("IsDeleted", BindingFlags.Public | BindingFlags.Instance);

            PropertyInfo[] nameProps =
            [
                .. new[] { "Name", "RoleName", "NormalizedName", "Code", "DisplayName" }
                    .Select(n => entityType.ClrType.GetProperty(n, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase))
                    .OfType<PropertyInfo>()
                    .Where(static p => p.CanRead && p.PropertyType == typeof(string))
            ];

            int count = 0;
            foreach (object? item in enumerable)
            {
                if (item is null || IsSoftDeleted(item, isDeletedProp))
                {
                    continue;
                }

                string? pkStr = pkClrProp is not null ? FormatEntityIdValue(pkClrProp.GetValue(item)) : null;
                string? entityIdStr = entityIdProp is not null ? FormatEntityIdValue(entityIdProp.GetValue(item)) : null;
                string? preferredId = !string.IsNullOrWhiteSpace(entityIdStr) && Guid.TryParse(entityIdStr, out _)
                    ? entityIdStr
                    : pkStr ?? entityIdStr;

                if (!string.IsNullOrWhiteSpace(pkStr) && !string.IsNullOrWhiteSpace(preferredId))
                {
                    catalog.PrivilegeRolePkToPreferredId[pkStr] = preferredId;
                }

                HashSet<string> idAliases = new(StringComparer.OrdinalIgnoreCase);
                if (!string.IsNullOrWhiteSpace(pkStr))
                {
                    idAliases.Add(pkStr);
                }

                if (!string.IsNullOrWhiteSpace(entityIdStr))
                {
                    idAliases.Add(entityIdStr);
                }

                if (idAliases.Count > 0 && nameProps.Length > 0)
                {
                    foreach (PropertyInfo nameProp in nameProps)
                    {
                        string? roleName = nameProp.GetValue(item)?.ToString()?.Trim();
                        if (string.IsNullOrWhiteSpace(roleName))
                        {
                            continue;
                        }

                        foreach (string alias in idAliases)
                        {
                            if (!catalog.RoleIdToNames.TryGetValue(alias, out HashSet<string>? names))
                            {
                                names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                                catalog.RoleIdToNames[alias] = names;
                            }

                            names.Add(roleName);
                        }
                    }
                }

                count++;
                if (count >= MaxDiscoveredJoinRows)
                {
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            _logger?.Debug(
                "[PrivilegeEscalationAndImpersonationPack] Failed reading role privilege metadata for {EntityType}: {Message}",
                entityType.ClrType.Name,
                ex.Message);
        }
    }

    private void TryReadUserPrivilegeMetadata(
        DbContext db,
        IEntityType entityType,
        DiscoveredIdentityCatalog catalog)
    {
        try
        {
            System.Collections.IEnumerable? enumerable = CreateUnfilteredUntrackedEnumerable(db, entityType);
            if (enumerable is null)
            {
                return;
            }

            PropertyInfo? entityIdProp = entityType.ClrType.GetProperty("EntityId", BindingFlags.Public | BindingFlags.Instance);
            PropertyInfo? userGuidProp = entityType.ClrType.GetProperty("UserGuid", BindingFlags.Public | BindingFlags.Instance);
            IProperty? pkEfProp = entityType.FindPrimaryKey()?.Properties.FirstOrDefault();
            PropertyInfo? pkClrProp = pkEfProp?.PropertyInfo
                ?? entityType.ClrType.GetProperty("Id", BindingFlags.Public | BindingFlags.Instance);
            PropertyInfo? isDeletedProp = entityType.ClrType.GetProperty("IsDeleted", BindingFlags.Public | BindingFlags.Instance);

            PropertyInfo[] identityProps =
            [
                .. new[] { "UserName", "Username", "NormalizedUserName", "Email", "EmailAddress", "SubjectId", "ExternalId" }
                    .Select(n => entityType.ClrType.GetProperty(n, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase))
                    .OfType<PropertyInfo>()
                    .Where(static p => p.CanRead && p.PropertyType == typeof(string))
            ];

            PropertyInfo[] directRoleProps =
            [
                .. new[] { "Role", "RoleName", "RoleId", "RoleGuid" }
                    .Select(n => entityType.ClrType.GetProperty(n, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase))
                    .OfType<PropertyInfo>()
                    .Where(static p => p.CanRead)
            ];

            int count = 0;
            foreach (object? item in enumerable)
            {
                if (item is null || IsSoftDeleted(item, isDeletedProp))
                {
                    continue;
                }

                string? pkStr = pkClrProp is not null ? FormatEntityIdValue(pkClrProp.GetValue(item)) : null;
                string? entityIdStr = entityIdProp is not null ? FormatEntityIdValue(entityIdProp.GetValue(item)) : null;
                string? userGuidStr = userGuidProp is not null ? FormatEntityIdValue(userGuidProp.GetValue(item)) : null;
                string? preferredId = !string.IsNullOrWhiteSpace(entityIdStr) && Guid.TryParse(entityIdStr, out _)
                    ? entityIdStr
                    : !string.IsNullOrWhiteSpace(userGuidStr) && Guid.TryParse(userGuidStr, out _)
                        ? userGuidStr
                        : pkStr ?? entityIdStr ?? userGuidStr;

                if (!string.IsNullOrWhiteSpace(pkStr) && !string.IsNullOrWhiteSpace(preferredId))
                {
                    catalog.PrivilegeUserPkToPreferredId[pkStr] = preferredId;
                }

                HashSet<string> userIds = new(StringComparer.OrdinalIgnoreCase);
                if (!string.IsNullOrWhiteSpace(pkStr))
                {
                    userIds.Add(pkStr);
                }

                if (!string.IsNullOrWhiteSpace(entityIdStr))
                {
                    userIds.Add(entityIdStr);
                }

                if (!string.IsNullOrWhiteSpace(userGuidStr))
                {
                    userIds.Add(userGuidStr);
                }

                HashSet<string> allKeys = new(userIds, StringComparer.OrdinalIgnoreCase);
                foreach (PropertyInfo idProp in identityProps)
                {
                    string? rawVal = idProp.GetValue(item)?.ToString()?.Trim();
                    if (!string.IsNullOrWhiteSpace(rawVal))
                    {
                        allKeys.Add(rawVal);
                    }
                }

                foreach (string key in allKeys)
                {
                    if (!catalog.UserIdentityToIds.TryGetValue(key, out HashSet<string>? mapped))
                    {
                        mapped = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        catalog.UserIdentityToIds[key] = mapped;
                    }

                    foreach (string id in userIds)
                    {
                        mapped.Add(id);
                    }
                }

                if (directRoleProps.Length > 0 && allKeys.Count > 0)
                {
                    foreach (PropertyInfo roleProp in directRoleProps)
                    {
                        string? rawRole = FormatEntityIdValue(roleProp.GetValue(item));
                        if (string.IsNullOrWhiteSpace(rawRole))
                        {
                            continue;
                        }

                        foreach (string key in allKeys)
                        {
                            if (!catalog.UserDirectRoles.TryGetValue(key, out HashSet<string>? roles))
                            {
                                roles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                                catalog.UserDirectRoles[key] = roles;
                            }

                            AddCommaSeparatedValues(roles, rawRole);
                        }
                    }
                }

                count++;
                if (count >= MaxDiscoveredJoinRows)
                {
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            _logger?.Debug(
                "[PrivilegeEscalationAndImpersonationPack] Failed reading user privilege metadata for {EntityType}: {Message}",
                entityType.ClrType.Name,
                ex.Message);
        }
    }

    internal static Dictionary<string, PeerActionPolicyGapInfo> AnalyzeControllerPolicyGaps(
        MApiSecurityGraph graph,
        MuonroiSecurityTestOptions? securityOptions = null,
        AppAuthorizationModel? authModel = null)
    {
        Dictionary<string, PeerActionPolicyGapInfo> gaps = new(StringComparer.OrdinalIgnoreCase);

        IEnumerable<IGrouping<string, MApiSecurityEndpointNode>> byController = graph.Endpoints
            .Where(static ep => !string.IsNullOrWhiteSpace(ep.Transport.ControllerTypeName))
            .GroupBy(
                static ep => ep.Transport.ControllerTypeName ?? string.Empty,
                StringComparer.OrdinalIgnoreCase);

        foreach (IGrouping<string, MApiSecurityEndpointNode> group in byController)
        {
            string controllerTypeName = group.Key;
            Type? controllerType = EndpointPayloadSynthesizer.ResolveClrType(controllerTypeName);

            bool hasClassLevelFineGrained = controllerType is not null
                && HasClassLevelFineGrainedAuth(controllerType, securityOptions);
            HashSet<string> classDisallowedRoles = new(StringComparer.OrdinalIgnoreCase);
            if (controllerType is not null)
            {
                foreach (object classAttr in controllerType.GetCustomAttributes(inherit: true))
                {
                    if (TryExtractDisallowedRolesFromAttribute(classAttr, out List<string> classDisallowed))
                    {
                        foreach (string role in classDisallowed)
                        {
                            classDisallowedRoles.Add(role);
                        }
                    }
                }
            }

            List<(MApiSecurityEndpointNode Endpoint, ActionAuthEvaluation Eval)> evaluations = [];
            foreach (MApiSecurityEndpointNode ep in group)
            {
                evaluations.Add((ep, EvaluateActionAuth(ep, controllerType, securityOptions)));
            }

            List<string> siblingProtectedSummaries = [];
            List<string> distinctSiblingGates = [];
            HashSet<string> seenGates = new(StringComparer.OrdinalIgnoreCase);
            HashSet<string> siblingRequiredRolesAll = new(StringComparer.OrdinalIgnoreCase);
            HashSet<string> siblingDisallowedRolesWrite = new(StringComparer.OrdinalIgnoreCase);

            foreach ((MApiSecurityEndpointNode ep, ActionAuthEvaluation eval) in evaluations)
            {
                if (IsMutatingOrDeleteMethod(ep.Transport.HttpMethod) && eval.DisallowedRoles.Count > 0)
                {
                    foreach (string disallowed in eval.DisallowedRoles)
                    {
                        siblingDisallowedRolesWrite.Add(disallowed);
                    }
                }

                if (!eval.HasFineGrainedAuth)
                {
                    continue;
                }

                foreach (string gate in eval.FineGrainedGates)
                {
                    if (seenGates.Add(gate))
                    {
                        distinctSiblingGates.Add(gate);
                    }
                }

                CollectResolvedRolesFromEval(eval, authModel, siblingRequiredRolesAll);

                if (siblingProtectedSummaries.Count < 6)
                {
                    siblingProtectedSummaries.Add($"{ep.EndpointId} ({string.Join("+", eval.FineGrainedGates)})");
                }
            }

            // If the controller class itself declares fine-grained auth AND no sibling writes declare
            // [DisallowRole(X)], no peer-action gap exists on this controller.
            if (hasClassLevelFineGrained && siblingDisallowedRolesWrite.Count == 0)
            {
                continue;
            }

            if (siblingProtectedSummaries.Count == 0 && siblingDisallowedRolesWrite.Count == 0)
            {
                continue;
            }

            int totalProtectedSiblings = evaluations.Count(static item => item.Eval.HasFineGrainedAuth);
            if (totalProtectedSiblings > siblingProtectedSummaries.Count)
            {
                siblingProtectedSummaries.Add($"+{totalProtectedSiblings - siblingProtectedSummaries.Count} more");
            }

            int totalNonAnonControllerActions = evaluations.Count(static item =>
                !item.Endpoint.EndpointAuth.HasAllowAnonymous
                && !item.Endpoint.EndpointAuth.HasPublicEndpointAttribute
                && !item.Eval.HasAllowAnonymousReflected
                && (item.Eval.HasFineGrainedAuth
                    || item.Eval.HasAuthorize
                    || string.Equals(item.Endpoint.EndpointAuth.RecognizedCustomAuthGateName, "GlobalAuthMiddleware", StringComparison.OrdinalIgnoreCase))
                && !IsSelfServiceOrAuthLifecycleRoute(item.Endpoint.Transport.RouteTemplate ?? string.Empty));
            // For the GET policy-gap rules, ONLY true privilege checks count as gates (Policy, Roles, [Permission],
            // [MAuthorize], or configured custom permission attributes). Denylist filters (e.g. [DisallowRole])
            // and object-access/privacy filters (e.g. [ChapterAccess], [SeriesAccess], [LibraryAccess], [ProfilePrivacy])
            // MUST NOT count as privilege gates!
            int totalPrivilegeProtectedNonAnonActions = evaluations.Count(static item =>
                !item.Endpoint.EndpointAuth.HasAllowAnonymous
                && !item.Endpoint.EndpointAuth.HasPublicEndpointAttribute
                && !item.Eval.HasAllowAnonymousReflected
                && item.Eval.HasPrivilegeGate
                && !IsSelfServiceOrAuthLifecycleRoute(item.Endpoint.Transport.RouteTemplate ?? string.Empty));
            int privilegeProtectedGetSiblings = evaluations.Count(static item =>
                string.Equals(item.Endpoint.Transport.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase)
                && item.Eval.HasPrivilegeGate);
            int unprotectedNonAnonGets = evaluations.Count(static item =>
                string.Equals(item.Endpoint.Transport.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase)
                && !item.Endpoint.EndpointAuth.HasAllowAnonymous
                && !item.Endpoint.EndpointAuth.HasPublicEndpointAttribute
                && !item.Eval.HasAllowAnonymousReflected
                && (item.Eval.HasAuthorize
                    || string.Equals(item.Endpoint.EndpointAuth.RecognizedCustomAuthGateName, "GlobalAuthMiddleware", StringComparison.OrdinalIgnoreCase))
                && !item.Eval.HasPrivilegeGate
                && !IsSelfServiceOrAuthLifecycleRoute(item.Endpoint.Transport.RouteTemplate ?? string.Empty));

            // Outlier rule for GET read actions (pure controller outlier or >= 80% large controller outlier):
            bool isOutlierGetController =
                totalPrivilegeProtectedNonAnonActions > 0
                && ((unprotectedNonAnonGets == 1
                        && totalNonAnonControllerActions >= 2
                        && totalPrivilegeProtectedNonAnonActions >= totalNonAnonControllerActions - 1)
                    || (totalNonAnonControllerActions >= 5
                        && totalPrivilegeProtectedNonAnonActions * 5 >= totalNonAnonControllerActions * 4
                        && privilegeProtectedGetSiblings >= 2
                        && unprotectedNonAnonGets is >= 1 and <= 2));

            // Aspect 2 Step 6 (Same-verb GET privilege-role peer group):
            // Partition non-anonymous GET actions by whether they take a userId parameter (user-scoped vs server/resource-wide)
            // so server-wide Admin/Download GETs on mixed controllers (e.g. StatsController, SettingsController, DownloadController)
            // are compared against their same-verb, same-scope GET siblings without contaminating user-scoped reads.
            List<(MApiSecurityEndpointNode Endpoint, ActionAuthEvaluation Eval)> nonAnonNonUserIdGets =
            [
                .. evaluations.Where(static item =>
                    string.Equals(item.Endpoint.Transport.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase)
                    && !item.Endpoint.EndpointAuth.HasAllowAnonymous
                    && !item.Endpoint.EndpointAuth.HasPublicEndpointAttribute
                    && !item.Eval.HasAllowAnonymousReflected
                    && (item.Eval.HasFineGrainedAuth
                        || item.Eval.HasAuthorize
                        || string.Equals(item.Endpoint.EndpointAuth.RecognizedCustomAuthGateName, "GlobalAuthMiddleware", StringComparison.OrdinalIgnoreCase))
                    && !IsSelfServiceOrAuthLifecycleRoute(item.Endpoint.Transport.RouteTemplate ?? string.Empty)
                    && !HasUserIdRouteOrQueryParameter(item.Endpoint))
            ];

            int gatedNonUserIdGets = nonAnonNonUserIdGets.Count(static item => item.Eval.HasPrivilegeGate);
            HashSet<string> getSiblingRequiredRoles = new(StringComparer.OrdinalIgnoreCase);
            foreach ((MApiSecurityEndpointNode _, ActionAuthEvaluation eval) in nonAnonNonUserIdGets)
            {
                if (eval.HasPrivilegeGate)
                {
                    CollectResolvedRolesFromEval(eval, authModel, getSiblingRequiredRoles);
                }
            }

            bool hasNonAdminRolePolicyOnGetSiblings = gatedNonUserIdGets >= 2
                && getSiblingRequiredRoles.Any(static r => !r.Contains("Admin", StringComparison.OrdinalIgnoreCase));

            bool isSameVerbGetRolePeerGroup =
                (gatedNonUserIdGets >= 2 && gatedNonUserIdGets * 2 >= nonAnonNonUserIdGets.Count)
                || (gatedNonUserIdGets >= 4 && totalPrivilegeProtectedNonAnonActions * 2 >= totalNonAnonControllerActions)
                || (hasNonAdminRolePolicyOnGetSiblings && totalPrivilegeProtectedNonAnonActions >= 3);

            foreach ((MApiSecurityEndpointNode ep, ActionAuthEvaluation eval) in evaluations)
            {
                bool isMutating = IsMutatingOrDeleteMethod(ep.Transport.HttpMethod);
                bool isReadGet = string.Equals(ep.Transport.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase);
                if (!isMutating && !isReadGet)
                {
                    continue;
                }

                if (ep.EndpointAuth.HasAllowAnonymous
                    || ep.EndpointAuth.HasPublicEndpointAttribute
                    || eval.HasAllowAnonymousReflected)
                {
                    continue;
                }

                bool hasBaseAuth = eval.HasAuthorize
                    || string.Equals(ep.EndpointAuth.RecognizedCustomAuthGateName, "GlobalAuthMiddleware", StringComparison.OrdinalIgnoreCase);
                if (!hasBaseAuth)
                {
                    continue;
                }

                if (isReadGet)
                {
                    if (hasClassLevelFineGrained
                        || siblingProtectedSummaries.Count == 0
                        || IsSelfServiceOrAuthLifecycleRoute(ep.Transport.RouteTemplate ?? string.Empty))
                    {
                        continue;
                    }

                    if (eval.HasPrivilegeGate)
                    {
                        continue;
                    }

                    // Do not flag an object-access-guarded GET (e.g. [VolumeAccess] on GET /api/Volume)
                    // when zero sibling GETs enforce a privilege gate (only write actions do).
                    if (eval.HasFineGrainedAuth && privilegeProtectedGetSiblings == 0)
                    {
                        continue;
                    }

                    bool isNonUserIdGet = !HasUserIdRouteOrQueryParameter(ep);
                    bool qualifiesAsOutlier = isOutlierGetController;
                    bool qualifiesAsSameVerbGroup = isNonUserIdGet && isSameVerbGetRolePeerGroup;

                    if (!qualifiesAsOutlier && !qualifiesAsSameVerbGroup)
                    {
                        continue;
                    }

                    IReadOnlyList<string> effectiveRequiredRoles = getSiblingRequiredRoles.Count > 0
                        ? [.. getSiblingRequiredRoles.OrderBy(static r => r, StringComparer.OrdinalIgnoreCase)]
                        : [.. siblingRequiredRolesAll.OrderBy(static r => r, StringComparer.OrdinalIgnoreCase)];

                    gaps[ep.EndpointId] = new PeerActionPolicyGapInfo(
                        ControllerTypeName: controllerTypeName,
                        SiblingProtectedActions: siblingProtectedSummaries,
                        DistinctSiblingGates: distinctSiblingGates,
                        IsReadOnlyAction: true,
                        IsPureControllerOutlier: qualifiesAsOutlier,
                        SiblingRequiredRoles: effectiveRequiredRoles,
                        SiblingDisallowedRoles: []);
                    continue;
                }

                // Mutating action: compute any sibling [DisallowRole(X)] missing on this action.
                List<string> missingDisallowedRoles = siblingDisallowedRolesWrite
                    .Where(r => !classDisallowedRoles.Contains(r)
                        && !eval.DisallowedRoles.Any(ed => string.Equals(ed, r, StringComparison.OrdinalIgnoreCase)))
                    .OrderBy(static r => r, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                bool qualifiesAsGeneralWriteGap = !hasClassLevelFineGrained
                    && !eval.HasFineGrainedAuth
                    && !IsSelfServiceOrAuthLifecycleRoute(ep.Transport.RouteTemplate ?? string.Empty)
                    && siblingProtectedSummaries.Count > 0;

                if (qualifiesAsGeneralWriteGap)
                {
                    gaps[ep.EndpointId] = new PeerActionPolicyGapInfo(
                        ControllerTypeName: controllerTypeName,
                        SiblingProtectedActions: siblingProtectedSummaries,
                        DistinctSiblingGates: distinctSiblingGates,
                        IsReadOnlyAction: false,
                        IsPureControllerOutlier: false,
                        SiblingRequiredRoles: [.. siblingRequiredRolesAll.OrderBy(static r => r, StringComparer.OrdinalIgnoreCase)],
                        SiblingDisallowedRoles: missingDisallowedRoles,
                        IsDisallowRoleOnlyGap: false);
                }
                else if (missingDisallowedRoles.Count > 0
                    && !IsPureAuthSessionLifecycleRoute(ep.Transport.RouteTemplate ?? string.Empty))
                {
                    // Every write on a controller whose siblings carry [DisallowRole(X)] and which lacks the
                    // attribute — including actions carrying object-access filters (e.g. [SeriesAccess],
                    // [LibraryAccess], [ChapterAccess], [ReadingListAccess]) or self-service write routes
                    // (e.g. reset-password, profile, me) — MUST be probed with the HoldingDisallowedRoles persona!
                    gaps[ep.EndpointId] = new PeerActionPolicyGapInfo(
                        ControllerTypeName: controllerTypeName,
                        SiblingProtectedActions: siblingProtectedSummaries,
                        DistinctSiblingGates: distinctSiblingGates,
                        IsReadOnlyAction: false,
                        IsPureControllerOutlier: false,
                        SiblingRequiredRoles: [],
                        SiblingDisallowedRoles: missingDisallowedRoles,
                        IsDisallowRoleOnlyGap: true);
                }
            }
        }

        return gaps;
    }

    private static void CollectResolvedRolesFromEval(
        ActionAuthEvaluation eval,
        AppAuthorizationModel? authModel,
        HashSet<string> destination)
    {
        foreach (string role in eval.RequiredRoles)
        {
            if (!string.IsNullOrWhiteSpace(role))
            {
                destination.Add(role.Trim());
            }
        }

        if (authModel is not null)
        {
            foreach (string policyName in eval.RequiredPolicies)
            {
                foreach (string role in authModel.GetRolesForPolicy(policyName))
                {
                    if (!string.IsNullOrWhiteSpace(role))
                    {
                        destination.Add(role.Trim());
                    }
                }
            }
        }
    }

    private static bool HasExplicitFineGrainedEndpointGate(MApiSecurityEndpointNode endpoint) =>
        endpoint.EndpointAuth.Roles.Count > 0 ||
        endpoint.EndpointAuth.Policies.Count > 0 ||
        endpoint.EndpointAuth.Permissions.Count > 0 ||
        (endpoint.EndpointAuth.HasRecognizedCustomAuthGate
            && !string.Equals(endpoint.EndpointAuth.RecognizedCustomAuthGateName, "GlobalAuthMiddleware", StringComparison.OrdinalIgnoreCase)) ||
        (endpoint.Mediator?.HasMAuthorize == true);

    private static bool HasClassLevelFineGrainedAuth(Type controllerType, MuonroiSecurityTestOptions? securityOptions)
    {
        object[] classAttributes = controllerType.GetCustomAttributes(inherit: true);
        foreach (object attr in classAttributes)
        {
            if (IsFineGrainedAuthAttributeInstance(attr, securityOptions, out _))
            {
                return true;
            }
        }

        return false;
    }

    private static ActionAuthEvaluation EvaluateActionAuth(
        MApiSecurityEndpointNode endpoint,
        Type? controllerType,
        MuonroiSecurityTestOptions? securityOptions)
    {
        List<string> fineGrainedGates = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        List<string> privilegeGates = [];
        HashSet<string> seenPrivilege = new(StringComparer.OrdinalIgnoreCase);
        List<string> requiredPolicies = [];
        HashSet<string> seenPolicies = new(StringComparer.OrdinalIgnoreCase);
        List<string> requiredRoles = [];
        HashSet<string> seenRoles = new(StringComparer.OrdinalIgnoreCase);
        List<string> disallowedRoles = [];
        HashSet<string> seenDisallowed = new(StringComparer.OrdinalIgnoreCase);

        void AddGate(string label, bool isPrivilegeGate)
        {
            if (!string.IsNullOrWhiteSpace(label))
            {
                if (seen.Add(label))
                {
                    fineGrainedGates.Add(label);
                }

                if (isPrivilegeGate && seenPrivilege.Add(label))
                {
                    privilegeGates.Add(label);
                }
            }
        }

        MEndpointAuthMetadata auth = endpoint.EndpointAuth;
        bool hasAuthorize = auth.HasAuthorizeAttribute;
        bool hasAllowAnonymousReflected = auth.HasAllowAnonymous;

        if (auth.Roles.Count > 0)
        {
            AddGate($"Roles={string.Join(",", auth.Roles)}", isPrivilegeGate: true);
            foreach (string r in auth.Roles)
            {
                if (!string.IsNullOrWhiteSpace(r) && seenRoles.Add(r.Trim()))
                {
                    requiredRoles.Add(r.Trim());
                }
            }
        }

        if (auth.Policies.Count > 0)
        {
            AddGate($"Policy={string.Join(",", auth.Policies)}", isPrivilegeGate: true);
            foreach (string p in auth.Policies)
            {
                if (!string.IsNullOrWhiteSpace(p) && seenPolicies.Add(p.Trim()))
                {
                    requiredPolicies.Add(p.Trim());
                }
            }
        }

        if (auth.Permissions.Count > 0)
        {
            AddGate($"Permissions={string.Join(",", auth.Permissions.Select(static p => p.PermissionName))}", isPrivilegeGate: true);
        }

        if (auth.HasRecognizedCustomAuthGate
            && !string.Equals(auth.RecognizedCustomAuthGateName, "GlobalAuthMiddleware", StringComparison.OrdinalIgnoreCase))
        {
            string gateName = auth.RecognizedCustomAuthGateName ?? "RecognizedCustomAuth";
            bool customGateIsPrivilege = IsRecognizedCustomPrivilegeGateName(gateName, securityOptions);
            AddGate(gateName, isPrivilegeGate: customGateIsPrivilege);
        }

        if (endpoint.Mediator?.HasMAuthorize == true)
        {
            AddGate("MAuthorize", isPrivilegeGate: true);
        }

        if (controllerType is not null)
        {
            if (!hasAuthorize)
            {
                foreach (object classAttr in controllerType.GetCustomAttributes(inherit: true))
                {
                    if (classAttr is IAuthorizeData)
                    {
                        hasAuthorize = true;
                        break;
                    }
                }
            }

            IReadOnlyList<MethodInfo> candidateMethods = ResolveControllerActionMethods(
                controllerType,
                endpoint.Transport.ActionMethodName,
                endpoint.Transport.HttpMethod);

            foreach (MethodInfo method in candidateMethods)
            {
                foreach (object attr in method.GetCustomAttributes(inherit: true))
                {
                    if (attr is IAllowAnonymous)
                    {
                        hasAllowAnonymousReflected = true;
                        continue;
                    }

                    if (attr is IAuthorizeData authData)
                    {
                        hasAuthorize = true;
                        if (!string.IsNullOrWhiteSpace(authData.Policy) && seenPolicies.Add(authData.Policy.Trim()))
                        {
                            requiredPolicies.Add(authData.Policy.Trim());
                        }

                        if (!string.IsNullOrWhiteSpace(authData.Roles))
                        {
                            foreach (string r in authData.Roles.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                            {
                                if (!string.IsNullOrWhiteSpace(r) && seenRoles.Add(r))
                                {
                                    requiredRoles.Add(r);
                                }
                            }
                        }
                    }

                    if (TryExtractDisallowedRolesFromAttribute(attr, out List<string> attrDisallowed))
                    {
                        foreach (string d in attrDisallowed)
                        {
                            if (seenDisallowed.Add(d))
                            {
                                disallowedRoles.Add(d);
                            }
                        }
                    }

                    if (IsFineGrainedAuthAttributeInstance(attr, securityOptions, out string? gateLabel)
                        && !string.IsNullOrWhiteSpace(gateLabel))
                    {
                        bool isPrivilege = IsPrivilegeGateAttributeInstance(attr, securityOptions, out _);
                        AddGate(gateLabel, isPrivilegeGate: isPrivilege);
                    }
                }
            }
        }

        return new ActionAuthEvaluation(
            HasAuthorize: hasAuthorize,
            HasAllowAnonymousReflected: hasAllowAnonymousReflected,
            FineGrainedGates: fineGrainedGates,
            PrivilegeGates: privilegeGates,
            RequiredPolicies: requiredPolicies,
            RequiredRoles: requiredRoles,
            DisallowedRoles: disallowedRoles);
    }

    private static bool IsRecognizedCustomPrivilegeGateName(string gateName, MuonroiSecurityTestOptions? securityOptions)
    {
        string normalized = StripAttributeAndGenericSuffix(gateName);
        if (securityOptions is not null
            && (securityOptions.RecognizedAuthAttributeNames.Contains(gateName)
                || securityOptions.RecognizedAuthAttributeNames.Contains(normalized)
                || securityOptions.RecognizedAuthAttributeNames.Contains(normalized + "Attribute")
                || securityOptions.RecognizedAuthFilterTypeNames.Contains(gateName)
                || securityOptions.RecognizedAuthFilterTypeNames.Contains(normalized)))
        {
            return true;
        }

        return KnownFineGrainedAuthAttributeShortNames.Contains(normalized)
            || normalized.Contains("Permission", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("FeatureAuth", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsPrivilegeGateAttributeInstance(
        object attr,
        MuonroiSecurityTestOptions? securityOptions,
        out string? gateLabel)
    {
        gateLabel = null;
        if (attr is IAllowAnonymous or MPublicEndpointAttribute or HttpMethodAttribute or RouteAttribute)
        {
            return false;
        }

        Type attrType = attr.GetType();
        if (attr is IAuthorizeData authData)
        {
            if (!string.IsNullOrWhiteSpace(authData.Policy))
            {
                gateLabel = $"Policy={authData.Policy}";
                return true;
            }

            if (!string.IsNullOrWhiteSpace(authData.Roles))
            {
                gateLabel = $"Roles={authData.Roles}";
                return true;
            }
        }

        if (securityOptions is not null && securityOptions.RecognizedAuthAttributeNames.Count > 0)
        {
            if (TryMatchRecognizedTypeHierarchy(attrType, securityOptions.RecognizedAuthAttributeNames, out string? matchedAttr))
            {
                gateLabel = matchedAttr;
                return true;
            }
        }

        if (attr is ServiceFilterAttribute serviceFilter && securityOptions is not null)
        {
            if ((securityOptions.RecognizedAuthFilterTypeNames.Count > 0
                    && TryMatchRecognizedTypeHierarchy(serviceFilter.ServiceType, securityOptions.RecognizedAuthFilterTypeNames, out gateLabel))
                || (securityOptions.RecognizedAuthAttributeNames.Count > 0
                    && TryMatchRecognizedTypeHierarchy(serviceFilter.ServiceType, securityOptions.RecognizedAuthAttributeNames, out gateLabel)))
            {
                return true;
            }

            return false;
        }

        if (attr is TypeFilterAttribute typeFilter && securityOptions is not null)
        {
            if ((securityOptions.RecognizedAuthFilterTypeNames.Count > 0
                    && TryMatchRecognizedTypeHierarchy(typeFilter.ImplementationType, securityOptions.RecognizedAuthFilterTypeNames, out gateLabel))
                || (securityOptions.RecognizedAuthAttributeNames.Count > 0
                    && TryMatchRecognizedTypeHierarchy(typeFilter.ImplementationType, securityOptions.RecognizedAuthAttributeNames, out gateLabel)))
            {
                return true;
            }

            return false;
        }

        // Explicitly DO NOT treat generic IAuthorizationFilter / IAsyncAuthorizationFilter (e.g. DisallowRoleAttribute,
        // ChapterAccessAttribute, SeriesAccessAttribute, LibraryAccessAttribute, ProfilePrivacyAttribute) as privilege gates.
        string normalizedShort = StripAttributeAndGenericSuffix(attrType.Name);
        if (KnownFineGrainedAuthAttributeShortNames.Contains(normalizedShort)
            || normalizedShort.Contains("Permission", StringComparison.OrdinalIgnoreCase)
            || normalizedShort.Contains("FeatureAuth", StringComparison.OrdinalIgnoreCase))
        {
            gateLabel = FormatAttributeShortName(attrType);
            return true;
        }

        return false;
    }

    private static IReadOnlyList<MethodInfo> ResolveControllerActionMethods(
        Type controllerType,
        string? actionMethodName,
        string? httpMethod)
    {
        if (string.IsNullOrWhiteSpace(actionMethodName))
        {
            return [];
        }

        List<MethodInfo> byName =
        [
            .. controllerType
                .GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .Where(m => string.Equals(m.Name, actionMethodName, StringComparison.Ordinal))
        ];

        if (byName.Count <= 1 || string.IsNullOrWhiteSpace(httpMethod))
        {
            return byName;
        }

        List<MethodInfo> verbMatched = [];
        foreach (MethodInfo method in byName)
        {
            IEnumerable<HttpMethodAttribute> httpAttrs = method.GetCustomAttributes<HttpMethodAttribute>(inherit: true);
            if (httpAttrs.Any(a => a.HttpMethods.Any(m => string.Equals(m, httpMethod, StringComparison.OrdinalIgnoreCase))))
            {
                verbMatched.Add(method);
            }
        }

        return verbMatched.Count > 0 ? verbMatched : byName;
    }

    private static bool IsFineGrainedAuthAttributeInstance(
        object attr,
        MuonroiSecurityTestOptions? securityOptions,
        out string? gateLabel)
    {
        gateLabel = null;
        if (attr is IAllowAnonymous or MPublicEndpointAttribute or HttpMethodAttribute or RouteAttribute)
        {
            return false;
        }

        Type attrType = attr.GetType();
        if (attr is IAuthorizeData authData)
        {
            if (!string.IsNullOrWhiteSpace(authData.Policy))
            {
                gateLabel = $"Policy={authData.Policy}";
                return true;
            }

            if (!string.IsNullOrWhiteSpace(authData.Roles))
            {
                gateLabel = $"Roles={authData.Roles}";
                return true;
            }

            // Custom subclass of AuthorizeAttribute (distinct from bare [Authorize]).
            if (attrType != typeof(AuthorizeAttribute))
            {
                gateLabel = FormatAttributeShortName(attrType);
                return true;
            }

            return false;
        }

        if (securityOptions is not null && securityOptions.RecognizedAuthAttributeNames.Count > 0)
        {
            if (TryMatchRecognizedTypeHierarchy(attrType, securityOptions.RecognizedAuthAttributeNames, out string? matchedAttr))
            {
                gateLabel = matchedAttr;
                return true;
            }
        }

        if (attr is ServiceFilterAttribute serviceFilter)
        {
            return IsFineGrainedFilterType(serviceFilter.ServiceType, securityOptions, out gateLabel);
        }

        if (attr is TypeFilterAttribute typeFilter)
        {
            return IsFineGrainedFilterType(typeFilter.ImplementationType, securityOptions, out gateLabel);
        }

        if (attr is IAuthorizationFilter or IAsyncAuthorizationFilter)
        {
            gateLabel = FormatAttributeShortName(attrType);
            return true;
        }

        string normalizedShort = StripAttributeAndGenericSuffix(attrType.Name);
        if (KnownFineGrainedAuthAttributeShortNames.Contains(normalizedShort)
            || normalizedShort.Contains("Permission", StringComparison.OrdinalIgnoreCase)
            || normalizedShort.Contains("FeatureAuth", StringComparison.OrdinalIgnoreCase))
        {
            gateLabel = FormatAttributeShortName(attrType);
            return true;
        }

        return false;
    }

    private static bool IsFineGrainedFilterType(
        Type filterType,
        MuonroiSecurityTestOptions? securityOptions,
        out string? gateLabel)
    {
        gateLabel = null;
        if (securityOptions is not null)
        {
            if (securityOptions.RecognizedAuthFilterTypeNames.Count > 0
                && TryMatchRecognizedTypeHierarchy(filterType, securityOptions.RecognizedAuthFilterTypeNames, out string? matchedFilter))
            {
                gateLabel = matchedFilter;
                return true;
            }

            if (securityOptions.RecognizedAuthAttributeNames.Count > 0
                && TryMatchRecognizedTypeHierarchy(filterType, securityOptions.RecognizedAuthAttributeNames, out string? matchedAttr))
            {
                gateLabel = matchedAttr;
                return true;
            }
        }

        if (typeof(IAuthorizationFilter).IsAssignableFrom(filterType)
            || typeof(IAsyncAuthorizationFilter).IsAssignableFrom(filterType))
        {
            gateLabel = FormatAttributeShortName(filterType);
            return true;
        }

        return false;
    }

    private static bool TryMatchRecognizedTypeHierarchy(
        Type candidateType,
        ISet<string> recognizedNames,
        out string? matchedName)
    {
        Type? current = candidateType;
        while (current is not null && current != typeof(object) && current != typeof(Attribute))
        {
            string rawName = current.Name;
            string stripped = StripAttributeAndGenericSuffix(rawName);
            string fullName = current.FullName ?? rawName;

            if (recognizedNames.Contains(rawName)
                || recognizedNames.Contains(stripped)
                || recognizedNames.Contains(stripped + "Attribute")
                || recognizedNames.Contains(fullName))
            {
                matchedName = FormatAttributeShortName(current);
                return true;
            }

            current = current.BaseType;
        }

        matchedName = null;
        return false;
    }

    private static string FormatAttributeShortName(Type type)
    {
        int backtick = type.Name.IndexOf('`');
        return backtick > 0 ? type.Name[..backtick] : type.Name;
    }

    private static string StripAttributeAndGenericSuffix(string typeName)
    {
        int backtick = typeName.IndexOf('`');
        string core = backtick > 0 ? typeName[..backtick] : typeName;
        if (core.EndsWith("Attribute", StringComparison.OrdinalIgnoreCase) && core.Length > "Attribute".Length)
        {
            return core[..^"Attribute".Length];
        }

        return core;
    }

    private static void RecordOracleVerification(
        SecurityScenarioContext context,
        SecurityOracleVerificationRecord record)
    {
        List<SecurityOracleVerificationRecord> scenarioLedger;
        if (context.HostContext.Properties.TryGetValue(ScenarioOracleVerificationsPropertyKey, out object? existingObj)
            && existingObj is List<SecurityOracleVerificationRecord> existingList)
        {
            scenarioLedger = existingList;
        }
        else if (existingObj is IEnumerable<SecurityOracleVerificationRecord> existingEnumerable)
        {
            scenarioLedger = [.. existingEnumerable];
            context.HostContext.Properties[ScenarioOracleVerificationsPropertyKey] = scenarioLedger;
        }
        else
        {
            scenarioLedger = [];
            context.HostContext.Properties[ScenarioOracleVerificationsPropertyKey] = scenarioLedger;
        }

        scenarioLedger.Add(record);

        if (context.HostContext.Properties.TryGetValue("Muonroi.EnterpriseSecurity.OracleVerifications", out object? sharedObj)
            && sharedObj is IList<SecurityOracleVerificationRecord> sharedList
            && !sharedList.IsReadOnly
            && !ReferenceEquals(sharedList, scenarioLedger))
        {
            sharedList.Add(record);
        }
    }

    private static Dictionary<string, string> LoadOwnerBaselinePayloadOverrides(
        ISecurityTestHostContext hostContext,
        EnterpriseSecurityAuditOptions cfg)
    {
        Dictionary<string, string> overrides = new(StringComparer.OrdinalIgnoreCase);

        foreach (KeyValuePair<string, string> entry in cfg.OwnerBaselinePayloadOverrides)
        {
            if (!string.IsNullOrWhiteSpace(entry.Key) && !string.IsNullOrWhiteSpace(entry.Value))
            {
                overrides[entry.Key.Trim()] = entry.Value;
            }
        }

        if (hostContext.Properties.TryGetValue(
                SecurityOwnerBaselineTelemetry.OwnerBaselinePayloadOverridesPropertyKey,
                out object? rawOverrides)
            && rawOverrides is IEnumerable<KeyValuePair<string, string>> propOverrides)
        {
            foreach (KeyValuePair<string, string> entry in propOverrides)
            {
                if (!string.IsNullOrWhiteSpace(entry.Key) && !string.IsNullOrWhiteSpace(entry.Value))
                {
                    overrides[entry.Key.Trim()] = entry.Value;
                }
            }
        }

        return overrides;
    }

    private static Dictionary<string, string> LoadDisposableTargetEntityIds(ISecurityTestHostContext hostContext)
    {
        Dictionary<string, string> result = new(StringComparer.OrdinalIgnoreCase);

        if (hostContext.Properties.TryGetValue(
                SecurityOwnerBaselineTelemetry.DisposableTargetEntityIdsPropertyKey,
                out object? rawDisposable)
            && rawDisposable is IEnumerable<KeyValuePair<string, string>> propDisposable)
        {
            foreach (KeyValuePair<string, string> entry in propDisposable)
            {
                if (!string.IsNullOrWhiteSpace(entry.Key) && !string.IsNullOrWhiteSpace(entry.Value))
                {
                    result[entry.Key.Trim()] = entry.Value.Trim();
                }
            }
        }

        return result;
    }

    private static bool TryGetOwnerBaselinePayloadOverride(
        MApiSecurityEndpointNode endpoint,
        IReadOnlyDictionary<string, string> overrides,
        out string overrideJson)
    {
        overrideJson = string.Empty;
        if (overrides.Count == 0)
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(endpoint.EndpointId)
            && overrides.TryGetValue(endpoint.EndpointId, out string? byId)
            && !string.IsNullOrWhiteSpace(byId))
        {
            overrideJson = byId;
            return true;
        }

        string composite = $"{endpoint.Transport.HttpMethod} {endpoint.Transport.RouteTemplate}";
        if (overrides.TryGetValue(composite, out string? byComposite)
            && !string.IsNullOrWhiteSpace(byComposite))
        {
            overrideJson = byComposite;
            return true;
        }

        if (!string.IsNullOrWhiteSpace(endpoint.Transport.RouteTemplate)
            && overrides.TryGetValue(endpoint.Transport.RouteTemplate, out string? byRoute)
            && !string.IsNullOrWhiteSpace(byRoute))
        {
            overrideJson = byRoute;
            return true;
        }

        return false;
    }

    private static bool TryExtractIdFromOverrideJson(
        string? overridePayloadJson,
        IReadOnlyList<string> propertyNames,
        ILogger<PrivilegeEscalationAndImpersonationPack>? logger,
        out string? extractedId)
    {
        extractedId = null;
        if (string.IsNullOrWhiteSpace(overridePayloadJson))
        {
            return false;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(overridePayloadJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            foreach (string propName in propertyNames)
            {
                string? scalar = ReadJsonScalarAsString(doc.RootElement, propName);
                if (!string.IsNullOrWhiteSpace(scalar)
                    && scalar != "0"
                    && !string.Equals(scalar, Guid.Empty.ToString("D"), StringComparison.OrdinalIgnoreCase))
                {
                    extractedId = scalar;
                    return true;
                }
            }
        }
        catch (JsonException ex)
        {
            // Non-JSON override body cannot be inspected for scalar IDs; caller falls back safely.
            logger?.Debug(
                "[PrivilegeEscalationAndImpersonationPack] Could not inspect override payload JSON for target IDs: {Message}",
                ex.Message);
            return false;
        }

        return false;
    }

    private static bool TryResolveSeededResourceIds(
        MApiSecurityEndpointNode endpoint,
        string memberName,
        EnterpriseSecurityAuditOptions options,
        IReadOnlyDictionary<string, string> disposableTargetEntityIds,
        out IReadOnlyList<string> resolvedIds,
        out SeedSourceKind sourceKind)
    {
        resolvedIds = [];
        sourceKind = SeedSourceKind.None;

        List<string> candidateKeys = BuildCandidateResourceFamilyKeys(endpoint, memberName, out string? typedStem);

        if (options.SeededResourceIds.Count > 0)
        {
            // 1. Direct exact key match from ranked candidates (most specific compound family -> exact stem -> plural).
            foreach (string candidateKey in candidateKeys)
            {
                if (options.SeededResourceIds.TryGetValue(candidateKey, out IReadOnlyList<string>? ids)
                    && ids is not null)
                {
                    List<string> valid = FilterValidSeededIds(ids);
                    if (valid.Count > 0)
                    {
                        resolvedIds = valid;
                        sourceKind = SeedSourceKind.SeededResourceIds;
                        return true;
                    }
                }
            }

            // 2. Suffix-token family match (e.g. "eport-role" or "admin-role" matching typedStem "role",
            //    or "admin-feature" matching typedStem "feature") with route/DTO prefix affinity scoring.
            if (!string.IsNullOrWhiteSpace(typedStem))
            {
                List<string> validSuffix = TryMatchSeededResourceFamilyBySuffix(
                    endpoint,
                    typedStem,
                    options.SeededResourceIds);
                if (validSuffix.Count > 0)
                {
                    resolvedIds = validSuffix;
                    sourceKind = SeedSourceKind.SeededResourceIds;
                    return true;
                }

                // 3. Synonym fallback between "feature" and "permission" only when no direct family match exists.
                string? synonymStem = string.Equals(typedStem, "feature", StringComparison.OrdinalIgnoreCase)
                    ? "permission"
                    : string.Equals(typedStem, "permission", StringComparison.OrdinalIgnoreCase)
                        ? "feature"
                        : null;
                if (!string.IsNullOrWhiteSpace(synonymStem))
                {
                    foreach (string synKey in new[] { synonymStem, synonymStem + "s" })
                    {
                        if (options.SeededResourceIds.TryGetValue(synKey, out IReadOnlyList<string>? synIds)
                            && synIds is not null)
                        {
                            List<string> validSyn = FilterValidSeededIds(synIds);
                            if (validSyn.Count > 0)
                            {
                                resolvedIds = validSyn;
                                sourceKind = SeedSourceKind.SeededResourceIds;
                                return true;
                            }
                        }
                    }

                    List<string> validSynSuffix = TryMatchSeededResourceFamilyBySuffix(
                        endpoint,
                        synonymStem,
                        options.SeededResourceIds);
                    if (validSynSuffix.Count > 0)
                    {
                        resolvedIds = validSynSuffix;
                        sourceKind = SeedSourceKind.SeededResourceIds;
                        return true;
                    }
                }
            }
        }

        if (disposableTargetEntityIds.Count > 0)
        {
            if (disposableTargetEntityIds.TryGetValue(memberName, out string? exactDisposable)
                && IsValidSeededId(exactDisposable))
            {
                resolvedIds = [exactDisposable.Trim()];
                sourceKind = SeedSourceKind.DisposableTargetEntityIds;
                return true;
            }

            foreach (string candidateKey in candidateKeys)
            {
                if (disposableTargetEntityIds.TryGetValue(candidateKey, out string? byKey)
                    && IsValidSeededId(byKey))
                {
                    resolvedIds = [byKey.Trim()];
                    sourceKind = SeedSourceKind.DisposableTargetEntityIds;
                    return true;
                }

                string withIdSuffix = candidateKey + "Id";
                if (disposableTargetEntityIds.TryGetValue(withIdSuffix, out string? byKeyId)
                    && IsValidSeededId(byKeyId))
                {
                    resolvedIds = [byKeyId.Trim()];
                    sourceKind = SeedSourceKind.DisposableTargetEntityIds;
                    return true;
                }
            }
        }

        return false;
    }

    private static List<string> TryMatchSeededResourceFamilyBySuffix(
        MApiSecurityEndpointNode endpoint,
        string typedStem,
        IReadOnlyDictionary<string, IReadOnlyList<string>> seededResourceIds)
    {
        HashSet<string> contextTokens = ExtractEndpointContextTokens(endpoint);
        string singularStem = SingularizeToken(typedStem);

        string? bestKey = null;
        int bestScore = int.MinValue;
        List<string>? bestIds = null;

        foreach (KeyValuePair<string, IReadOnlyList<string>> entry in seededResourceIds
            .OrderBy(static kv => kv.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(entry.Key) || entry.Value is null || entry.Value.Count == 0)
            {
                continue;
            }

            string[] keyTokens = entry.Key
                .Split(['-', '_', '/', '.'], StringSplitOptions.RemoveEmptyEntries);
            if (keyTokens.Length == 0)
            {
                continue;
            }

            string lastToken = SingularizeToken(keyTokens[^1]);
            if (!string.Equals(lastToken, singularStem, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            List<string> valid = FilterValidSeededIds(entry.Value);
            if (valid.Count == 0)
            {
                continue;
            }

            int score = 0;
            for (int i = 0; i < keyTokens.Length - 1; i++)
            {
                if (contextTokens.Contains(keyTokens[i]))
                {
                    score += 10;
                }
            }

            if (keyTokens.Length == 1)
            {
                score += 5;
            }

            if (score > bestScore || (score == bestScore && bestKey is not null && entry.Key.Length < bestKey.Length))
            {
                bestScore = score;
                bestKey = entry.Key;
                bestIds = valid;
            }
        }

        return bestIds ?? [];
    }

    private static List<string> BuildCandidateResourceFamilyKeys(
        MApiSecurityEndpointNode endpoint,
        string memberName,
        out string? typedStem)
    {
        List<string> candidates = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);

        void AddKey(string? key)
        {
            if (string.IsNullOrWhiteSpace(key))
            {
                return;
            }

            string trimmed = key.Trim();
            if (seen.Add(trimmed))
            {
                candidates.Add(trimmed);
            }
        }

        List<string> routeStaticSegments = ExtractRouteResourceSegments(endpoint.Transport.RouteTemplate);
        string? dtoCompound = ExtractDtoOrActionResourceStem(endpoint.Transport.RequestBodyTypeName);
        string? actionCompound = ExtractDtoOrActionResourceStem(endpoint.Transport.ActionMethodName);

        bool isGeneric = IsGenericIdMemberName(memberName);
        if (isGeneric)
        {
            typedStem = null;

            // Most specific static route segment first (e.g. "admin-role" on PATCH /api/v1/administrator/admin-role).
            for (int i = routeStaticSegments.Count - 1; i >= 0; i--)
            {
                string seg = routeStaticSegments[i];
                AddKey(seg);
                string singular = SingularizeToken(seg);
                AddKey(singular);
                if (typedStem is null)
                {
                    typedStem = singular;
                }
            }

            AddKey(dtoCompound);
            AddKey(actionCompound);
            if (dtoCompound is not null)
            {
                string[] dtoTokens = dtoCompound.Split('-', StringSplitOptions.RemoveEmptyEntries);
                if (dtoTokens.Length > 0)
                {
                    AddKey(dtoTokens[^1]);
                }
            }

            return candidates;
        }

        string kebabStem = ExtractMemberResourceStemKebab(memberName);
        string singularKebab = SingularizeCompound(kebabStem);
        string[] stemParts = singularKebab.Split('-', StringSplitOptions.RemoveEmptyEntries);
        string leafStem = stemParts.Length > 0 ? stemParts[^1] : singularKebab;
        typedStem = leafStem;

        // 1. Compound route/DTO/action segment whose final token matches this field's leaf stem
        //    (e.g. route segment "admin-role" wins over generic "role" for RoleId on PATCH .../admin-role).
        string suffixMatch = "-" + leafStem;
        for (int i = routeStaticSegments.Count - 1; i >= 0; i--)
        {
            string seg = SingularizeCompound(routeStaticSegments[i]);
            if (seg.EndsWith(suffixMatch, StringComparison.OrdinalIgnoreCase))
            {
                AddKey(seg);
                AddKey(routeStaticSegments[i]);
            }
        }

        if (dtoCompound is not null && dtoCompound.EndsWith(suffixMatch, StringComparison.OrdinalIgnoreCase))
        {
            AddKey(dtoCompound);
        }

        if (actionCompound is not null && actionCompound.EndsWith(suffixMatch, StringComparison.OrdinalIgnoreCase))
        {
            AddKey(actionCompound);
        }

        // 2. Exact stem from memberName (e.g. "admin-role", "role", "feature", "module", "user").
        AddKey(singularKebab);
        AddKey(kebabStem);
        AddKey(singularKebab + "s");
        AddKey(leafStem);
        AddKey(leafStem + "s");
        AddKey(memberName);

        return candidates;
    }

    private static bool TryResolveFromContextSeededIds(
        MApiSecurityEndpointNode endpoint,
        string memberName,
        IReadOnlyDictionary<string, string>? contextSeededIds,
        out string? resolved)
    {
        resolved = null;
        if (contextSeededIds is null || contextSeededIds.Count == 0)
        {
            return false;
        }

        List<string> candidateKeys = BuildCandidateResourceFamilyKeys(endpoint, memberName, out _);
        if (contextSeededIds.TryGetValue(memberName, out string? byMember) && IsValidSeededId(byMember))
        {
            resolved = byMember.Trim();
            return true;
        }

        foreach (string key in candidateKeys)
        {
            if (contextSeededIds.TryGetValue(key, out string? byKey) && IsValidSeededId(byKey))
            {
                resolved = byKey.Trim();
                return true;
            }

            if (contextSeededIds.TryGetValue(key + "Id", out string? byKeyId) && IsValidSeededId(byKeyId))
            {
                resolved = byKeyId.Trim();
                return true;
            }
        }

        return false;
    }

    private static List<string> ExtractRouteResourceSegments(string? routeTemplate)
    {
        List<string> segments = [];
        if (string.IsNullOrWhiteSpace(routeTemplate))
        {
            return segments;
        }

        string[] rawSegments = routeTemplate.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        foreach (string raw in rawSegments)
        {
            string seg = raw.Trim();
            if (seg.Length == 0 || (seg.StartsWith('{') && seg.EndsWith('}')))
            {
                continue;
            }

            if (string.Equals(seg, "api", StringComparison.OrdinalIgnoreCase)
                || (seg.Length >= 2 && (seg[0] == 'v' || seg[0] == 'V') && char.IsDigit(seg[1])))
            {
                continue;
            }

            segments.Add(seg.ToLowerInvariant());
        }

        return segments;
    }

    private static HashSet<string> ExtractEndpointContextTokens(MApiSecurityEndpointNode endpoint)
    {
        HashSet<string> tokens = new(StringComparer.OrdinalIgnoreCase);

        foreach (string seg in ExtractRouteResourceSegments(endpoint.Transport.RouteTemplate))
        {
            foreach (string part in seg.Split(['-', '_'], StringSplitOptions.RemoveEmptyEntries))
            {
                tokens.Add(part);
                tokens.Add(SingularizeToken(part));
            }
        }

        string? dtoStem = ExtractDtoOrActionResourceStem(endpoint.Transport.RequestBodyTypeName);
        if (!string.IsNullOrWhiteSpace(dtoStem))
        {
            foreach (string part in dtoStem.Split('-', StringSplitOptions.RemoveEmptyEntries))
            {
                tokens.Add(part);
                tokens.Add(SingularizeToken(part));
            }
        }

        string? actionStem = ExtractDtoOrActionResourceStem(endpoint.Transport.ActionMethodName);
        if (!string.IsNullOrWhiteSpace(actionStem))
        {
            foreach (string part in actionStem.Split('-', StringSplitOptions.RemoveEmptyEntries))
            {
                tokens.Add(part);
                tokens.Add(SingularizeToken(part));
            }
        }

        return tokens;
    }

    private static string? ExtractDtoOrActionResourceStem(string? fullNameOrMethod)
    {
        if (string.IsNullOrWhiteSpace(fullNameOrMethod))
        {
            return null;
        }

        string shortName = fullNameOrMethod;
        int comma = shortName.IndexOf(',');
        if (comma > 0)
        {
            shortName = shortName[..comma];
        }

        int lastDot = shortName.LastIndexOf('.');
        if (lastDot >= 0 && lastDot + 1 < shortName.Length)
        {
            shortName = shortName[(lastDot + 1)..];
        }

        int plus = shortName.LastIndexOf('+');
        if (plus >= 0 && plus + 1 < shortName.Length)
        {
            shortName = shortName[(plus + 1)..];
        }

        int backtick = shortName.IndexOf('`');
        if (backtick > 0)
        {
            shortName = shortName[..backtick];
        }

        List<string> words = SplitIdentifierWords(shortName);
        while (words.Count > 1 && ActionVerbPrefixes.Contains(words[0]))
        {
            words.RemoveAt(0);
        }

        while (words.Count > 1 && DtoTypeSuffixes.Contains(words[^1]))
        {
            words.RemoveAt(words.Count - 1);
        }

        if (words.Count == 0)
        {
            return null;
        }

        words[^1] = SingularizeToken(words[^1]);
        return string.Join('-', words);
    }

    private static string ExtractMemberResourceStemKebab(string memberName)
    {
        string trimmed = memberName.Trim();
        string[] idSuffixes = ["Guids", "Guid", "Ids", "Id", "Keys", "Key"];
        foreach (string suffix in idSuffixes)
        {
            if (trimmed.Length > suffix.Length && trimmed.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                trimmed = trimmed[..^suffix.Length];
                break;
            }
        }

        List<string> words = SplitIdentifierWords(trimmed);
        return words.Count > 0 ? string.Join('-', words) : trimmed.ToLowerInvariant();
    }

    private static List<string> SplitIdentifierWords(string identifier)
    {
        List<string> words = [];
        if (string.IsNullOrWhiteSpace(identifier))
        {
            return words;
        }

        StringBuilder current = new();
        for (int i = 0; i < identifier.Length; i++)
        {
            char c = identifier[i];
            if (c is '-' or '_' or ' ' or '.')
            {
                if (current.Length > 0)
                {
                    words.Add(current.ToString().ToLowerInvariant());
                    current.Clear();
                }

                continue;
            }

            if (char.IsUpper(c) && current.Length > 0)
            {
                bool prevLower = char.IsLower(identifier[i - 1]);
                bool nextLower = i + 1 < identifier.Length && char.IsLower(identifier[i + 1]);
                if (prevLower || nextLower)
                {
                    words.Add(current.ToString().ToLowerInvariant());
                    current.Clear();
                }
            }

            current.Append(c);
        }

        if (current.Length > 0)
        {
            words.Add(current.ToString().ToLowerInvariant());
        }

        return words;
    }

    private static string SingularizeCompound(string compound)
    {
        if (string.IsNullOrWhiteSpace(compound))
        {
            return compound;
        }

        string[] parts = compound.Split('-', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
        {
            return compound;
        }

        parts[^1] = SingularizeToken(parts[^1]);
        return string.Join('-', parts);
    }

    private static string SingularizeToken(string token)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return token;
        }

        if (token.EndsWith("ies", StringComparison.OrdinalIgnoreCase) && token.Length > 3)
        {
            return token[..^3] + "y";
        }

        if (token.EndsWith('s') && !token.EndsWith("ss", StringComparison.OrdinalIgnoreCase) && token.Length > 3)
        {
            return token[..^1];
        }

        return token;
    }

    private static bool IsGenericIdMemberName(string memberName) =>
        string.Equals(memberName, "id", StringComparison.OrdinalIgnoreCase)
        || string.Equals(memberName, "entityId", StringComparison.OrdinalIgnoreCase)
        || string.Equals(memberName, "key", StringComparison.OrdinalIgnoreCase)
        || string.Equals(memberName, "targetId", StringComparison.OrdinalIgnoreCase);

    private static bool LooksLikeIdentifierMemberName(string memberName) =>
        IsGenericIdMemberName(memberName)
        || memberName.EndsWith("Id", StringComparison.OrdinalIgnoreCase)
        || memberName.EndsWith("Ids", StringComparison.OrdinalIgnoreCase)
        || memberName.EndsWith("Guid", StringComparison.OrdinalIgnoreCase)
        || memberName.EndsWith("Guids", StringComparison.OrdinalIgnoreCase);

    private static List<string> FilterValidSeededIds(IReadOnlyList<string> rawIds)
    {
        List<string> valid = [];
        foreach (string id in rawIds)
        {
            if (IsValidSeededId(id))
            {
                string trimmed = id.Trim();
                if (!valid.Contains(trimmed, StringComparer.OrdinalIgnoreCase))
                {
                    valid.Add(trimmed);
                }
            }
        }

        return valid;
    }

    private static bool IsValidSeededId(string? id) =>
        !string.IsNullOrWhiteSpace(id)
        && !string.Equals(id.Trim(), "0", StringComparison.Ordinal)
        && !string.Equals(id.Trim(), Guid.Empty.ToString("D"), StringComparison.OrdinalIgnoreCase);

    private static string PickBestIdForTypeHint(IReadOnlyList<string> candidates, string? typeHint)
    {
        if (!string.IsNullOrWhiteSpace(typeHint))
        {
            if (typeHint.Contains("guid", StringComparison.OrdinalIgnoreCase))
            {
                string? guidMatch = candidates.FirstOrDefault(static id => Guid.TryParse(id, out _));
                if (guidMatch is not null)
                {
                    return guidMatch;
                }
            }
            else if (typeHint.Contains("int", StringComparison.OrdinalIgnoreCase)
                || typeHint.Contains("long", StringComparison.OrdinalIgnoreCase))
            {
                string? numericMatch = candidates.FirstOrDefault(
                    static id => long.TryParse(id, NumberStyles.Integer, CultureInfo.InvariantCulture, out long n) && n > 0);
                if (numericMatch is not null)
                {
                    return numericMatch;
                }
            }
        }

        return candidates[0];
    }

    internal static string BuildEscalationPayloadForEndpoint(
        MApiSecurityEndpointNode endpoint,
        SecurityScenarioContext context,
        ResolvedTargetIds targetIds) =>
        BuildEscalationPayloadForEndpoint(
            endpoint,
            context,
            targetIds,
            options: new EnterpriseSecurityAuditOptions(),
            disposableTargetEntityIds: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            catalog: new DiscoveredIdentityCatalog(),
            seedTracker: new SeedResolutionTracker());

    private static string BuildEscalationPayloadForEndpoint(
        MApiSecurityEndpointNode endpoint,
        SecurityScenarioContext context,
        ResolvedTargetIds targetIds,
        EnterpriseSecurityAuditOptions options,
        IReadOnlyDictionary<string, string> disposableTargetEntityIds,
        DiscoveredIdentityCatalog catalog,
        SeedResolutionTracker seedTracker)
    {
        bool hasRealUserGuid = Guid.TryParse(targetIds.UserId, out Guid u);
        bool hasRealRoleGuid = Guid.TryParse(targetIds.RoleId, out Guid r);
        bool hasRealPermGuid = Guid.TryParse(targetIds.PermissionId, out Guid p);

        string userGuid = hasRealUserGuid ? u.ToString("D") : SyntheticUserGuid;
        string roleGuid = hasRealRoleGuid ? r.ToString("D") : SyntheticRoleGuid;
        string permGuid = hasRealPermGuid ? p.ToString("D") : SyntheticPermissionGuid;

        // Resolve endpoint-context generic ID from SeededResourceIds before falling back to role/perm/user defaults.
        string? contextSeededId = null;
        if (TryResolveSeededResourceIds(endpoint, "id", options, disposableTargetEntityIds, out IReadOnlyList<string> ctxIds, out SeedSourceKind ctxSource))
        {
            contextSeededId = ctxIds[0];
            seedTracker.Mark(ctxSource);
        }

        EntityContextKind entityContext = DetermineEndpointEntityContext(endpoint);
        string contextEntityId = contextSeededId ?? entityContext switch
        {
            EntityContextKind.Role => targetIds.RoleId ?? roleGuid,
            EntityContextKind.Permission => targetIds.PermissionId ?? permGuid,
            _ => targetIds.UserId ?? userGuid
        };
        bool hasRealContextGuid = Guid.TryParse(contextSeededId, out Guid ctxParsedGuid)
            || (entityContext == EntityContextKind.Role && hasRealRoleGuid)
            || (entityContext == EntityContextKind.Permission && hasRealPermGuid)
            || (entityContext == EntityContextKind.User && hasRealUserGuid);
        string contextEntityGuid = Guid.TryParse(contextSeededId, out Guid parsedCtx)
            ? parsedCtx.ToString("D")
            : entityContext switch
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
            // Support bare top-level collection [FromBody] payloads (e.g. [FromBody] List<Guid> featureIds).
            if (TryGetCollectionElementType(bodyType, out Type? topElementType) && topElementType is not null)
            {
                string bodyParamName = endpoint.Transport.Parameters
                    .FirstOrDefault(static param => string.Equals(param.Source, "Body", StringComparison.OrdinalIgnoreCase))?.Name
                    ?? ExtractLastRouteSegment(endpoint.Transport.RouteTemplate)
                    ?? "ids";
                JsonArray topArray = SynthesizeCollectionValue(
                    endpoint,
                    bodyParamName,
                    topElementType,
                    options,
                    disposableTargetEntityIds,
                    context,
                    targetIds,
                    userGuid,
                    roleGuid,
                    permGuid,
                    hasRealUserGuid,
                    hasRealRoleGuid,
                    hasRealPermGuid,
                    seedTracker);
                return topArray.ToJsonString();
            }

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
                    endpoint,
                    prop.Name,
                    prop.PropertyType,
                    fieldConstraint,
                    options,
                    disposableTargetEntityIds,
                    context,
                    targetIds,
                    userGuid,
                    roleGuid,
                    permGuid,
                    hasRealUserGuid,
                    hasRealRoleGuid,
                    hasRealPermGuid,
                    hasRealContextGuid,
                    contextEntityId,
                    contextEntityGuid,
                    contextNumericId,
                    seedTracker);

                dtoPayload[jsonKey] = synthesized;
            }

            // Ensure any additional FieldConstraints leaf fields not already covered by reflected properties are also populated.
            foreach (KeyValuePair<string, MFieldConstraintDescriptor> entry in constraintsByLeaf)
            {
                string camelKey = JsonNamingPolicy.CamelCase.ConvertName(entry.Key);
                if (!dtoPayload.ContainsKey(camelKey))
                {
                    dtoPayload[camelKey] = SynthesizeConstraintFieldValue(
                        endpoint,
                        entry.Key,
                        entry.Value,
                        options,
                        disposableTargetEntityIds,
                        context,
                        targetIds,
                        userGuid,
                        roleGuid,
                        permGuid,
                        hasRealUserGuid,
                        hasRealRoleGuid,
                        hasRealPermGuid,
                        hasRealContextGuid,
                        contextEntityId,
                        contextEntityGuid,
                        contextNumericId,
                        seedTracker);
                }
            }

            if (dtoPayload.Count > 0)
            {
                return dtoPayload.ToJsonString();
            }
        }

        // Fallback kitchen-sink payload when RequestBodyTypeName cannot be resolved.
        if (!hasRealContextGuid)
        {
            seedTracker.UsedSyntheticFallback = true;
        }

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

        if (TryResolveSeededResourceIds(endpoint, "featureId", options, disposableTargetEntityIds, out IReadOnlyList<string> featureIds, out SeedSourceKind featSource))
        {
            seedTracker.Mark(featSource);
            string featureVal = PickBestIdForTypeHint(featureIds, "Guid");
            fallbackPayload["featureId"] = featureVal;
            fallbackPayload["featureIds"] = new JsonArray(featureVal);
        }
        else if ((endpoint.Transport.RouteTemplate ?? string.Empty).Contains("feature", StringComparison.OrdinalIgnoreCase))
        {
            if (!hasRealPermGuid)
            {
                seedTracker.UsedSyntheticFallback = true;
            }

            fallbackPayload["featureId"] = permGuid;
            fallbackPayload["featureIds"] = new JsonArray(permGuid);
        }

        if (TryResolveSeededResourceIds(endpoint, "moduleId", options, disposableTargetEntityIds, out IReadOnlyList<string> moduleIds, out SeedSourceKind modSource))
        {
            seedTracker.Mark(modSource);
            string moduleVal = PickBestIdForTypeHint(moduleIds, "Guid");
            fallbackPayload["moduleId"] = moduleVal;
            fallbackPayload["moduleIds"] = new JsonArray(moduleVal);
        }

        // Overlay any constraint-declared fields when metadata is present without a resolvable CLR type.
        foreach (KeyValuePair<string, MFieldConstraintDescriptor> entry in constraintsByLeaf)
        {
            string camelKey = JsonNamingPolicy.CamelCase.ConvertName(entry.Key);
            if (!fallbackPayload.ContainsKey(camelKey))
            {
                fallbackPayload[camelKey] = SynthesizeConstraintFieldValue(
                    endpoint,
                    entry.Key,
                    entry.Value,
                    options,
                    disposableTargetEntityIds,
                    context,
                    targetIds,
                    userGuid,
                    roleGuid,
                    permGuid,
                    hasRealUserGuid,
                    hasRealRoleGuid,
                    hasRealPermGuid,
                    hasRealContextGuid,
                    contextEntityId,
                    contextEntityGuid,
                    contextNumericId,
                    seedTracker);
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
        MApiSecurityEndpointNode endpoint,
        string propName,
        Type propertyType,
        MFieldConstraintDescriptor? constraint,
        EnterpriseSecurityAuditOptions options,
        IReadOnlyDictionary<string, string> disposableTargetEntityIds,
        SecurityScenarioContext context,
        ResolvedTargetIds targetIds,
        string userGuid,
        string roleGuid,
        string permGuid,
        bool hasRealUserGuid,
        bool hasRealRoleGuid,
        bool hasRealPermGuid,
        bool hasRealContextGuid,
        string contextEntityId,
        string contextEntityGuid,
        long contextNumericId,
        SeedResolutionTracker seedTracker)
    {
        Type targetType = Nullable.GetUnderlyingType(propertyType) ?? propertyType;

        if (targetType == typeof(Guid))
        {
            if (TryResolveSeededResourceIds(endpoint, propName, options, disposableTargetEntityIds, out IReadOnlyList<string> seededGuids, out SeedSourceKind src))
            {
                string picked = PickBestIdForTypeHint(seededGuids, "Guid");
                if (Guid.TryParse(picked, out Guid parsed))
                {
                    seedTracker.Mark(src);
                    return JsonValue.Create(parsed.ToString("D"));
                }
            }

            if (TryResolveFromContextSeededIds(endpoint, propName, context.SeededEntityIds, out string? ctxId)
                && Guid.TryParse(ctxId, out Guid ctxGuid))
            {
                seedTracker.UsedContextSeededIds = true;
                return JsonValue.Create(ctxGuid.ToString("D"));
            }

            string fallbackGuid = ResolveGuidForPropertyName(
                propName,
                userGuid,
                roleGuid,
                permGuid,
                contextEntityGuid,
                hasRealUserGuid,
                hasRealRoleGuid,
                hasRealPermGuid,
                hasRealContextGuid,
                out bool isSynthetic);
            if (isSynthetic)
            {
                seedTracker.UsedSyntheticFallback = true;
            }

            return JsonValue.Create(fallbackGuid);
        }

        if (targetType == typeof(string))
        {
            string value;
            if (LooksLikeIdentifierMemberName(propName)
                && TryResolveSeededResourceIds(endpoint, propName, options, disposableTargetEntityIds, out IReadOnlyList<string> seededStrIds, out SeedSourceKind strSrc))
            {
                seedTracker.Mark(strSrc);
                value = seededStrIds[0];
            }
            else if (LooksLikeIdentifierMemberName(propName)
                && TryResolveFromContextSeededIds(endpoint, propName, context.SeededEntityIds, out string? ctxStrId)
                && !string.IsNullOrWhiteSpace(ctxStrId))
            {
                seedTracker.UsedContextSeededIds = true;
                value = ctxStrId;
            }
            else
            {
                value = ResolveStringForPropertyName(
                    propName,
                    context,
                    targetIds,
                    userGuid,
                    roleGuid,
                    permGuid,
                    contextEntityId,
                    hasRealUserGuid,
                    hasRealRoleGuid,
                    hasRealPermGuid,
                    hasRealContextGuid,
                    seedTracker);
            }

            if (constraint?.MaxLength is int maxLen && maxLen > 0 && value.Length > maxLen)
            {
                value = value[..maxLen];
            }

            return JsonValue.Create(value);
        }

        if (targetType == typeof(long))
        {
            if (LooksLikeIdentifierMemberName(propName)
                && TryResolveSeededResourceIds(endpoint, propName, options, disposableTargetEntityIds, out IReadOnlyList<string> seededLongs, out SeedSourceKind longSrc))
            {
                string picked = PickBestIdForTypeHint(seededLongs, "long");
                if (long.TryParse(picked, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsedLong) && parsedLong > 0)
                {
                    seedTracker.Mark(longSrc);
                    return JsonValue.Create(parsedLong);
                }
            }

            return JsonValue.Create(ResolveNumericIdForPropertyName(propName, targetIds, contextNumericId));
        }

        if (targetType == typeof(int))
        {
            if (LooksLikeIdentifierMemberName(propName)
                && TryResolveSeededResourceIds(endpoint, propName, options, disposableTargetEntityIds, out IReadOnlyList<string> seededInts, out SeedSourceKind intSrc))
            {
                string picked = PickBestIdForTypeHint(seededInts, "int");
                if (int.TryParse(picked, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedInt) && parsedInt > 0)
                {
                    seedTracker.Mark(intSrc);
                    return JsonValue.Create(parsedInt);
                }
            }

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
            return SynthesizeCollectionValue(
                endpoint,
                propName,
                elementType,
                options,
                disposableTargetEntityIds,
                context,
                targetIds,
                userGuid,
                roleGuid,
                permGuid,
                hasRealUserGuid,
                hasRealRoleGuid,
                hasRealPermGuid,
                seedTracker);
        }

        return null;
    }

    private static JsonArray SynthesizeCollectionValue(
        MApiSecurityEndpointNode endpoint,
        string propName,
        Type elementType,
        EnterpriseSecurityAuditOptions options,
        IReadOnlyDictionary<string, string> disposableTargetEntityIds,
        SecurityScenarioContext context,
        ResolvedTargetIds targetIds,
        string userGuid,
        string roleGuid,
        string permGuid,
        bool hasRealUserGuid,
        bool hasRealRoleGuid,
        bool hasRealPermGuid,
        SeedResolutionTracker seedTracker)
    {
        Type unwrappedElement = Nullable.GetUnderlyingType(elementType) ?? elementType;

        if (unwrappedElement == typeof(Guid))
        {
            if (TryResolveSeededResourceIds(endpoint, propName, options, disposableTargetEntityIds, out IReadOnlyList<string> seededGuids, out SeedSourceKind src))
            {
                string picked = PickBestIdForTypeHint(seededGuids, "Guid");
                if (Guid.TryParse(picked, out Guid parsed))
                {
                    seedTracker.Mark(src);
                    return new JsonArray(parsed.ToString("D"));
                }
            }

            if (TryResolveFromContextSeededIds(endpoint, propName, context.SeededEntityIds, out string? ctxVal)
                && Guid.TryParse(ctxVal, out Guid ctxGuid))
            {
                seedTracker.UsedContextSeededIds = true;
                return new JsonArray(ctxGuid.ToString("D"));
            }

            if (propName.Contains("perm", StringComparison.OrdinalIgnoreCase)
                || propName.Contains("feature", StringComparison.OrdinalIgnoreCase))
            {
                if (!hasRealPermGuid)
                {
                    seedTracker.UsedSyntheticFallback = true;
                }

                return new JsonArray(permGuid);
            }

            if (propName.Contains("role", StringComparison.OrdinalIgnoreCase))
            {
                if (!hasRealRoleGuid)
                {
                    seedTracker.UsedSyntheticFallback = true;
                }

                return new JsonArray(roleGuid);
            }

            if (!hasRealUserGuid)
            {
                seedTracker.UsedSyntheticFallback = true;
            }

            return new JsonArray(userGuid);
        }

        if (unwrappedElement == typeof(string))
        {
            if (LooksLikeIdentifierMemberName(propName)
                && TryResolveSeededResourceIds(endpoint, propName, options, disposableTargetEntityIds, out IReadOnlyList<string> seededStrings, out SeedSourceKind strSrc))
            {
                seedTracker.Mark(strSrc);
                return new JsonArray(seededStrings[0]);
            }

            if (LooksLikeIdentifierMemberName(propName)
                && TryResolveFromContextSeededIds(endpoint, propName, context.SeededEntityIds, out string? ctxStr)
                && !string.IsNullOrWhiteSpace(ctxStr))
            {
                seedTracker.UsedContextSeededIds = true;
                return new JsonArray(ctxStr);
            }

            return new JsonArray("Admin");
        }

        if (unwrappedElement == typeof(long) || unwrappedElement == typeof(int))
        {
            if (TryResolveSeededResourceIds(endpoint, propName, options, disposableTargetEntityIds, out IReadOnlyList<string> seededNums, out SeedSourceKind numSrc))
            {
                string picked = PickBestIdForTypeHint(seededNums, "long");
                if (long.TryParse(picked, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsedNum) && parsedNum > 0)
                {
                    seedTracker.Mark(numSrc);
                    return unwrappedElement == typeof(int)
                        ? new JsonArray(parsedNum is > int.MaxValue ? 1 : (int)parsedNum)
                        : new JsonArray(parsedNum);
                }
            }

            long fallbackNum = ResolveNumericIdForPropertyName(propName, targetIds, 1L);
            return unwrappedElement == typeof(int)
                ? new JsonArray(fallbackNum is > int.MaxValue or < int.MinValue ? 1 : (int)fallbackNum)
                : new JsonArray(fallbackNum);
        }

        return new JsonArray();
    }

    private static JsonNode? SynthesizeConstraintFieldValue(
        MApiSecurityEndpointNode endpoint,
        string fieldName,
        MFieldConstraintDescriptor constraint,
        EnterpriseSecurityAuditOptions options,
        IReadOnlyDictionary<string, string> disposableTargetEntityIds,
        SecurityScenarioContext context,
        ResolvedTargetIds targetIds,
        string userGuid,
        string roleGuid,
        string permGuid,
        bool hasRealUserGuid,
        bool hasRealRoleGuid,
        bool hasRealPermGuid,
        bool hasRealContextGuid,
        string contextEntityId,
        string contextEntityGuid,
        long contextNumericId,
        SeedResolutionTracker seedTracker)
    {
        string typeName = constraint.TypeName ?? string.Empty;
        if (typeName.Contains("Guid", StringComparison.OrdinalIgnoreCase))
        {
            if (TryResolveSeededResourceIds(endpoint, fieldName, options, disposableTargetEntityIds, out IReadOnlyList<string> seededGuids, out SeedSourceKind src))
            {
                string picked = PickBestIdForTypeHint(seededGuids, "Guid");
                if (Guid.TryParse(picked, out Guid parsed))
                {
                    seedTracker.Mark(src);
                    return JsonValue.Create(parsed.ToString("D"));
                }
            }

            string resolvedGuid = ResolveGuidForPropertyName(
                fieldName,
                userGuid,
                roleGuid,
                permGuid,
                contextEntityGuid,
                hasRealUserGuid,
                hasRealRoleGuid,
                hasRealPermGuid,
                hasRealContextGuid,
                out bool isSynthetic);
            if (isSynthetic)
            {
                seedTracker.UsedSyntheticFallback = true;
            }

            return JsonValue.Create(resolvedGuid);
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

        string value;
        if (LooksLikeIdentifierMemberName(fieldName)
            && TryResolveSeededResourceIds(endpoint, fieldName, options, disposableTargetEntityIds, out IReadOnlyList<string> seededStr, out SeedSourceKind strSrc))
        {
            seedTracker.Mark(strSrc);
            value = seededStr[0];
        }
        else
        {
            value = ResolveStringForPropertyName(
                fieldName,
                context,
                targetIds,
                userGuid,
                roleGuid,
                permGuid,
                contextEntityId,
                hasRealUserGuid,
                hasRealRoleGuid,
                hasRealPermGuid,
                hasRealContextGuid,
                seedTracker);
        }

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
        string contextEntityGuid,
        bool hasRealUserGuid,
        bool hasRealRoleGuid,
        bool hasRealPermGuid,
        bool hasRealContextGuid,
        out bool isSynthetic)
    {
        if (string.Equals(propName, "Id", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(propName, "EntityId", StringComparison.OrdinalIgnoreCase))
        {
            isSynthetic = !hasRealContextGuid;
            return contextEntityGuid;
        }

        if (string.Equals(propName, "RoleId", StringComparison.OrdinalIgnoreCase) ||
            propName.EndsWith("RoleId", StringComparison.OrdinalIgnoreCase))
        {
            isSynthetic = !hasRealRoleGuid;
            return roleGuid;
        }

        if (string.Equals(propName, "PermissionId", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(propName, "FeatureId", StringComparison.OrdinalIgnoreCase) ||
            propName.EndsWith("PermissionId", StringComparison.OrdinalIgnoreCase) ||
            propName.EndsWith("FeatureId", StringComparison.OrdinalIgnoreCase))
        {
            isSynthetic = !hasRealPermGuid;
            return permGuid;
        }

        if (string.Equals(propName, "UserId", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(propName, "UserGuid", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(propName, "TargetUserId", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(propName, "ImpersonateUserId", StringComparison.OrdinalIgnoreCase))
        {
            isSynthetic = !hasRealUserGuid;
            return userGuid;
        }

        isSynthetic = !hasRealUserGuid;
        return userGuid;
    }

    private static string ResolveStringForPropertyName(
        string propName,
        SecurityScenarioContext context,
        ResolvedTargetIds targetIds,
        string userGuid,
        string roleGuid,
        string permGuid,
        string contextEntityId,
        bool hasRealUserGuid,
        bool hasRealRoleGuid,
        bool hasRealPermGuid,
        bool hasRealContextGuid,
        SeedResolutionTracker seedTracker)
    {
        if (string.Equals(propName, "Id", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(propName, "EntityId", StringComparison.OrdinalIgnoreCase))
        {
            if (!hasRealContextGuid && string.Equals(contextEntityId, SyntheticRoleGuid, StringComparison.OrdinalIgnoreCase))
            {
                seedTracker.UsedSyntheticFallback = true;
            }

            return contextEntityId;
        }

        if (string.Equals(propName, "RoleId", StringComparison.OrdinalIgnoreCase) ||
            propName.EndsWith("RoleId", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(targetIds.RoleId) && !hasRealRoleGuid)
            {
                seedTracker.UsedSyntheticFallback = true;
            }

            return targetIds.RoleId ?? roleGuid;
        }

        if (string.Equals(propName, "PermissionId", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(propName, "FeatureId", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(targetIds.PermissionId) && !hasRealPermGuid)
            {
                seedTracker.UsedSyntheticFallback = true;
            }

            return targetIds.PermissionId ?? permGuid;
        }

        if (string.Equals(propName, "UserId", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(propName, "UserGuid", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(propName, "TargetUserId", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(propName, "ImpersonateUserId", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(targetIds.UserId) && !hasRealUserGuid)
            {
                seedTracker.UsedSyntheticFallback = true;
            }

            return targetIds.UserId ?? userGuid;
        }

        if (string.Equals(propName, "UserName", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(propName, "Username", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(propName, "TargetUserName", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(propName, "TargetUsername", StringComparison.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrWhiteSpace(targetIds.UserName))
            {
                return targetIds.UserName;
            }

            return $"msec-audit-{Guid.NewGuid():N}"[..20];
        }

        if (string.Equals(propName, "Name", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(propName, "DisplayName", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(propName, "Code", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(propName, "Key", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(propName, "Slug", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(propName, "FullName", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(propName, "FirstName", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(propName, "LastName", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(propName, "Surname", StringComparison.OrdinalIgnoreCase) ||
            IsUniqueIdentifierStringPropertyForPostCreate(propName))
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

    private enum SeedSourceKind
    {
        None,
        OwnerBaselinePayloadOverride,
        SeededResourceIds,
        DisposableTargetEntityIds,
        DbCatalog,
        ContextSeededEntityIds
    }

    private sealed class SeedResolutionTracker
    {
        public bool UsedOwnerBaselineOverride { get; set; }
        public bool UsedSeededResourceIds { get; set; }
        public bool UsedDisposableTargetIds { get; set; }
        public bool UsedDbCatalog { get; set; }
        public bool UsedContextSeededIds { get; set; }
        public bool UsedSyntheticFallback { get; set; }

        public void Mark(SeedSourceKind kind)
        {
            switch (kind)
            {
                case SeedSourceKind.OwnerBaselinePayloadOverride:
                    UsedOwnerBaselineOverride = true;
                    break;
                case SeedSourceKind.SeededResourceIds:
                    UsedSeededResourceIds = true;
                    break;
                case SeedSourceKind.DisposableTargetEntityIds:
                    UsedDisposableTargetIds = true;
                    break;
                case SeedSourceKind.DbCatalog:
                    UsedDbCatalog = true;
                    break;
                case SeedSourceKind.ContextSeededEntityIds:
                    UsedContextSeededIds = true;
                    break;
            }
        }

        public string FormatSource()
        {
            if (UsedOwnerBaselineOverride)
            {
                return UsedSyntheticFallback
                    ? "OwnerBaselinePayloadOverride+SyntheticFallback"
                    : "OwnerBaselinePayloadOverride";
            }

            if (UsedSeededResourceIds)
            {
                return UsedSyntheticFallback
                    ? "SeededResourceIds+SyntheticFallback"
                    : "SeededResourceIds";
            }

            if (UsedDisposableTargetIds)
            {
                return UsedSyntheticFallback
                    ? "DisposableTargetEntityIds+SyntheticFallback"
                    : "DisposableTargetEntityIds";
            }

            if (UsedDbCatalog)
            {
                return UsedSyntheticFallback
                    ? "DbCatalog+SyntheticFallback"
                    : "DbCatalog";
            }

            if (UsedContextSeededIds)
            {
                return UsedSyntheticFallback
                    ? "ContextSeededEntityIds+SyntheticFallback"
                    : "ContextSeededEntityIds";
            }

            return UsedSyntheticFallback ? "SyntheticFallback" : "None";
        }
    }

    internal sealed record PeerActionPolicyGapInfo(
        string ControllerTypeName,
        IReadOnlyList<string> SiblingProtectedActions,
        IReadOnlyList<string> DistinctSiblingGates,
        bool IsReadOnlyAction = false,
        bool IsPureControllerOutlier = false,
        IReadOnlyList<string>? SiblingRequiredRoles = null,
        IReadOnlyList<string>? SiblingDisallowedRoles = null,
        bool IsDisallowRoleOnlyGap = false);

    private sealed record ActionAuthEvaluation(
        bool HasAuthorize,
        bool HasAllowAnonymousReflected,
        IReadOnlyList<string> FineGrainedGates,
        IReadOnlyList<string> PrivilegeGates,
        IReadOnlyList<string> RequiredPolicies,
        IReadOnlyList<string> RequiredRoles,
        IReadOnlyList<string> DisallowedRoles)
    {
        public bool HasFineGrainedAuth => FineGrainedGates.Count > 0;

        public bool HasPrivilegeGate => PrivilegeGates.Count > 0;
    }

    internal sealed record ResolvedTargetIds(
        string? UserId,
        string? RoleId,
        string? PermissionId,
        long? UserNumericId = null,
        long? RoleNumericId = null,
        long? PermissionNumericId = null,
        string? UserName = null);

    internal sealed record TrackedFieldSnapshot(string? Value, bool IsBoolean);

    internal sealed class IdentityStateSnapshot
    {
        public Dictionary<string, int> ActiveRowCounts { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, Dictionary<string, TrackedFieldSnapshot>> TargetEntityFields { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private sealed record SingleProbeOutcome(
        int StatusCode,
        string ResponseBody,
        bool IsLogicalFailureEnvelope,
        bool IsExplicitAuthorizationDenial,
        bool IsExplicitOwnershipDenial,
        bool IsEntityNotFound,
        string? LogicalErrorDetail,
        int SubstantiveWriteCount,
        int ReportedRowsAffected,
        Dictionary<string, int> ProbeTableCounts,
        Dictionary<string, int> ProbeAuditOnlyTables,
        HashSet<PassiveWriteReason> ProbePassiveReasons,
        List<string> SampleSqlWrites,
        IReadOnlyList<string> PostCommitChanges,
        int PeerSqlWrites,
        IReadOnlyList<string> PeerSqlWriteTables,
        IReadOnlyList<string> PeerSqlMutationIds,
        FlowDataDelta RowDelta,
        string? PrimaryTargetEntityId,
        string? ResourceFamilyHint,
        bool IsCallerOwnSelfServiceOnly = false,
        int CallerOwnSelfServiceWriteCount = 0,
        IReadOnlyList<SqlStatementEvidenceRecord>? ObservedStatements = null,
        HashSet<string>? CallerTokens = null,
        bool HitBlockedOutboundDependency = false,
        bool IsDownstreamReadWithUnobservableSql = false,
        SecurityProbeCaptureScope? CapturedScope = null);

    private sealed class DiscoveredIdentityCatalog
    {
        public List<string> UserIds { get; } = [];
        public List<string> UserNames { get; } = [];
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
        public Dictionary<string, string> PrivilegeUserPkToPreferredId { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> PrivilegeRolePkToPreferredId { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, HashSet<string>> RoleIdToNames { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, HashSet<string>> UserIdentityToIds { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, HashSet<string>> UserDirectRoles { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<(string UserId, string RoleId)> PrivilegeUserRolePairs { get; } = new(CaseInsensitivePairComparer.Instance);

        public string? PrimaryUserId => UserIds.Count > 0 ? UserIds[0] : null;
        public string? PrimaryUserName => UserNames.Count > 0 ? UserNames[0] : null;
        public string? PrimaryRoleId => RoleIds.Count > 0 ? RoleIds[0] : null;
        public string? PrimaryPermissionId => PermissionIds.Count > 0 ? PermissionIds[0] : null;
    }

    private static EnterpriseSecurityAuditOptions BuildEffectiveSeedOptions(
        ISecurityTestHostContext hostContext,
        EnterpriseSecurityAuditOptions cfg)
    {
        if (!hostContext.Properties.TryGetValue(SimulationPropertyKeys.SeededResourceIds, out object? rawProp) ||
            rawProp is not IReadOnlyDictionary<string, IReadOnlyList<string>> propSeeded ||
            propSeeded.Count == 0)
        {
            return cfg;
        }

        EnterpriseSecurityAuditOptions merged = new()
        {
            TenantAId = cfg.TenantAId,
            TenantBId = cfg.TenantBId,
            UserAId = cfg.UserAId,
            UserBId = cfg.UserBId
        };

        foreach (KeyValuePair<string, IReadOnlyList<string>> entry in cfg.SeededResourceIds)
        {
            if (!string.IsNullOrWhiteSpace(entry.Key) && entry.Value is { Count: > 0 })
            {
                merged.SeededResourceIds[entry.Key] = [.. entry.Value];
            }
        }

        foreach (KeyValuePair<string, IReadOnlyList<string>> entry in propSeeded)
        {
            if (string.IsNullOrWhiteSpace(entry.Key) || entry.Value is null || entry.Value.Count == 0)
            {
                continue;
            }

            List<string> combined = merged.SeededResourceIds.TryGetValue(entry.Key, out IReadOnlyList<string>? prev)
                ? [.. prev]
                : [];
            foreach (string id in entry.Value)
            {
                if (!string.IsNullOrWhiteSpace(id) && !combined.Contains(id.Trim(), StringComparer.OrdinalIgnoreCase))
                {
                    combined.Add(id.Trim());
                }
            }

            if (combined.Count > 0)
            {
                merged.SeededResourceIds[entry.Key] = combined.AsReadOnly();
            }
        }

        foreach (KeyValuePair<string, string> entry in cfg.OwnerBaselinePayloadOverrides)
        {
            merged.OwnerBaselinePayloadOverrides[entry.Key] = entry.Value;
        }

        return merged;
    }

    private static void PopulateCatalogFromSeededAndOverrides(
        DiscoveredIdentityCatalog catalog,
        EnterpriseSecurityAuditOptions options,
        IReadOnlyDictionary<string, string> ownerBaselinePayloadOverrides,
        ILogger<PrivilegeEscalationAndImpersonationPack>? logger)
    {
        foreach (string key in new[] { "username", "usernames", "userName", "session", "sessions" })
        {
            if (options.SeededResourceIds.TryGetValue(key, out IReadOnlyList<string>? values) && values is not null)
            {
                foreach (string raw in values)
                {
                    if (!string.IsNullOrWhiteSpace(raw) && !Guid.TryParse(raw.Trim(), out _))
                    {
                        AddUniqueId(catalog.UserNames, raw.Trim());
                    }
                }
            }
        }

        foreach (string key in new[] { "user", "users", "userId", "session", "sessions" })
        {
            if (options.SeededResourceIds.TryGetValue(key, out IReadOnlyList<string>? values) && values is not null)
            {
                foreach (string raw in values)
                {
                    string trimmed = raw?.Trim() ?? string.Empty;
                    if (string.IsNullOrWhiteSpace(trimmed))
                    {
                        continue;
                    }

                    if (Guid.TryParse(trimmed, out _))
                    {
                        AddUniqueId(catalog.UserIds, trimmed);
                    }
                    else
                    {
                        AddUniqueId(catalog.UserNames, trimmed);
                    }
                }
            }
        }

        foreach (string payloadJson in ownerBaselinePayloadOverrides.Values)
        {
            if (TryExtractIdFromOverrideJson(payloadJson, ["username", "userName", "targetUsername", "targetUserName"], logger, out string? overrideUserName)
                && !string.IsNullOrWhiteSpace(overrideUserName)
                && !Guid.TryParse(overrideUserName.Trim(), out _))
            {
                AddUniqueId(catalog.UserNames, overrideUserName.Trim());
            }

            if (TryExtractIdFromOverrideJson(payloadJson, ["userId", "targetUserId"], logger, out string? overrideUserId)
                && !string.IsNullOrWhiteSpace(overrideUserId))
            {
                AddUniqueId(catalog.UserIds, overrideUserId.Trim());
            }
        }
    }

    private static string? ResolveSeededUserName(
        MApiSecurityEndpointNode endpoint,
        DiscoveredIdentityCatalog catalog,
        EnterpriseSecurityAuditOptions options,
        IReadOnlyDictionary<string, string> disposableTargetEntityIds,
        string? overridePayloadJson,
        SeedResolutionTracker seedTracker,
        ILogger<PrivilegeEscalationAndImpersonationPack>? logger)
    {
        if (TryExtractIdFromOverrideJson(overridePayloadJson, ["username", "userName", "targetUsername", "targetUserName"], logger, out string? fromOverride)
            && !string.IsNullOrWhiteSpace(fromOverride)
            && !Guid.TryParse(fromOverride.Trim(), out _))
        {
            seedTracker.UsedOwnerBaselineOverride = true;
            return fromOverride.Trim();
        }

        foreach (string key in new[] { "username", "usernames", "userName", "session", "sessions", "user", "users" })
        {
            if (options.SeededResourceIds.TryGetValue(key, out IReadOnlyList<string>? values) && values is not null)
            {
                foreach (string raw in values)
                {
                    string trimmed = raw?.Trim() ?? string.Empty;
                    if (!string.IsNullOrWhiteSpace(trimmed) && !Guid.TryParse(trimmed, out _))
                    {
                        seedTracker.Mark(SeedSourceKind.SeededResourceIds);
                        return trimmed;
                    }
                }
            }
        }

        foreach (string key in new[] { "username", "userName", "session", "user" })
        {
            if (disposableTargetEntityIds.TryGetValue(key, out string? raw)
                && !string.IsNullOrWhiteSpace(raw)
                && !Guid.TryParse(raw.Trim(), out _))
            {
                seedTracker.Mark(SeedSourceKind.DisposableTargetEntityIds);
                return raw.Trim();
            }
        }

        if (!string.IsNullOrWhiteSpace(catalog.PrimaryUserName))
        {
            seedTracker.UsedDbCatalog = true;
            return catalog.PrimaryUserName;
        }

        _ = endpoint;
        return null;
    }

    private static string EnsureProbeCorrelationIdHeader(HttpRequestMessage request)
    {
        if (request.Headers.TryGetValues("X-Correlation-Id", out IEnumerable<string>? existing))
        {
            string? first = existing.FirstOrDefault(static v => !string.IsNullOrWhiteSpace(v));
            if (!string.IsNullOrWhiteSpace(first))
            {
                return first.Trim();
            }
        }

        string correlationId = $"msec202-{Guid.NewGuid():N}";
        request.Headers.TryAddWithoutValidation("X-Correlation-Id", correlationId);
        return correlationId;
    }

    private static bool HasAnyCorrelatedMeshPeerCall(
        IServiceProvider hostServices,
        string correlationId,
        ILogger<PrivilegeEscalationAndImpersonationPack>? logger)
    {
        try
        {
            SecurityMeshHost? meshHost = hostServices.GetService<SecurityMeshHost>();
            return meshHost is not null && meshHost.GetCallsByCorrelationId(correlationId).Count > 0;
        }
        catch (Exception ex)
        {
            logger?.Debug(
                "[PrivilegeEscalationAndImpersonationPack] Unable to inspect SecurityMeshHost peer call count for '{CorrelationId}': {Message}",
                correlationId,
                ex.Message);
            return false;
        }
    }

    private static IReadOnlyList<MeshHttpCallRecord> ReadCorrelatedPeerCalls(
        IServiceProvider hostServices,
        string correlationId,
        ILogger<PrivilegeEscalationAndImpersonationPack>? logger)
    {
        try
        {
            SecurityMeshHost? meshHost = hostServices.GetService<SecurityMeshHost>();
            if (meshHost is null)
            {
                return [];
            }

            IReadOnlyList<MeshHttpCallRecord> calls = meshHost.GetCallsByCorrelationId(correlationId);
            if (calls.Count == 0)
            {
                return [];
            }

            return
            [
                .. calls.Where(static c => !c.IsVirtualized && !StatefulCrudAttackRunner.IsAuthPlumbingPeerCall(c.RequestUri))
            ];
        }
        catch (Exception ex)
        {
            logger?.Debug(
                "[PrivilegeEscalationAndImpersonationPack] Unable to inspect SecurityMeshHost correlated peer calls for '{CorrelationId}': {Message}",
                correlationId,
                ex.Message);
            return [];
        }
    }

    private static (int PeerSqlWrites, List<string> WriteTables, List<string> MutationIds) SummarizePeerSqlTelemetry(
        IReadOnlyList<MeshHttpCallRecord> peerCalls)
    {
        int totalWrites = 0;
        HashSet<string> tables = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> mutationIds = new(StringComparer.OrdinalIgnoreCase);

        foreach (MeshHttpCallRecord call in peerCalls)
        {
            int stmtWrites = call.PeerSqlUpdateCount + call.PeerSqlDeleteCount + call.PeerSqlInsertCount;
            totalWrites += stmtWrites > 0 ? stmtWrites : call.PeerSqlWriteCount;

            if (call.PeerSqlWriteTables is not null)
            {
                foreach (string table in call.PeerSqlWriteTables)
                {
                    if (!string.IsNullOrWhiteSpace(table))
                    {
                        tables.Add(table.Trim());
                    }
                }
            }

            if (call.PeerSqlMutationReferencedIds is not null)
            {
                foreach (string id in call.PeerSqlMutationReferencedIds)
                {
                    if (!string.IsNullOrWhiteSpace(id))
                    {
                        mutationIds.Add(id.Trim());
                    }
                }
            }
        }

        return (
            totalWrites,
            [.. tables.OrderBy(static t => t, StringComparer.OrdinalIgnoreCase)],
            [.. mutationIds.OrderBy(static id => id, StringComparer.OrdinalIgnoreCase)]);
    }

    private static (string? TargetEntityId, string? ResourceFamilyHint) ResolvePrimaryTargetForSnapshot(
        MApiSecurityEndpointNode endpoint,
        string relativeUri,
        ResolvedTargetIds targetIds,
        string? requestBody,
        ILogger<PrivilegeEscalationAndImpersonationPack>? logger)
    {
        string routeTemplate = endpoint.Transport.RouteTemplate ?? string.Empty;
        List<string> resourceSegments = ExtractRouteResourceSegments(routeTemplate);
        string? familyHint = resourceSegments.Count > 0
            ? resourceSegments[^1]
            : endpoint.ValidationAndStorage.MappedEntityTypeName;

        string? entityId = ExtractRouteParamValueFromResolvedUri(routeTemplate, relativeUri);

        if (string.IsNullOrWhiteSpace(entityId) && !string.IsNullOrWhiteSpace(requestBody))
        {
            _ = TryExtractIdFromOverrideJson(
                requestBody,
                ["id", "entityId", "roleId", "featureId", "moduleId", "permissionId", "userId", "targetUserId"],
                logger,
                out entityId);
        }

        if (string.IsNullOrWhiteSpace(entityId))
        {
            EntityContextKind ctx = DetermineEndpointEntityContext(endpoint);
            entityId = ctx switch
            {
                EntityContextKind.Role => targetIds.RoleId,
                EntityContextKind.Permission => targetIds.PermissionId,
                _ => targetIds.UserId ?? targetIds.RoleId ?? targetIds.PermissionId
            };
        }

        return (entityId, familyHint);
    }

    private static string? ExtractRouteParamValueFromResolvedUri(string routeTemplate, string resolvedUri)
    {
        if (string.IsNullOrWhiteSpace(routeTemplate) || string.IsNullOrWhiteSpace(resolvedUri))
        {
            return null;
        }

        string pathOnly = resolvedUri.Split('?', '#')[0];
        string[] templateSegs = routeTemplate.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        string[] actualSegs = pathOnly.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (templateSegs.Length != actualSegs.Length)
        {
            return null;
        }

        string? lastParamVal = null;
        for (int i = 0; i < templateSegs.Length; i++)
        {
            if (templateSegs[i].StartsWith('{') && templateSegs[i].EndsWith('}'))
            {
                string val = Uri.UnescapeDataString(actualSegs[i]).Trim();
                if (!string.IsNullOrWhiteSpace(val))
                {
                    lastParamVal = val;
                }
            }
        }

        return lastParamVal;
    }

    private static string FormatOutcomeTelemetryDetails(SingleProbeOutcome outcome) =>
        $"; PeerSqlWrites={outcome.PeerSqlWrites}; PeerSqlWriteTables=[{string.Join(", ", outcome.PeerSqlWriteTables)}]; PeerSqlMutationIds=[{string.Join(", ", outcome.PeerSqlMutationIds)}]; RowChanged={outcome.RowDelta.RowChanged}; ObservationSource={outcome.RowDelta.ObservationSource}";

    private static void AccumulatePeerAndDeltaEvidence(
        SingleProbeOutcome outcome,
        ref int aggregatedPeerSqlWrites,
        HashSet<string> aggregatedPeerWriteTables,
        HashSet<string> aggregatedPeerMutationIds,
        ref bool anyRowChanged)
    {
        aggregatedPeerSqlWrites += outcome.PeerSqlWrites;
        foreach (string t in outcome.PeerSqlWriteTables)
        {
            aggregatedPeerWriteTables.Add(t);
        }

        foreach (string id in outcome.PeerSqlMutationIds)
        {
            aggregatedPeerMutationIds.Add(id);
        }

        if (outcome.RowDelta.RowChanged || outcome.RowDelta.RowDeleted)
        {
            anyRowChanged = true;
        }
    }

    private async Task<bool> TryRecoverStateBetweenPersonasAsync(
        SecurityScenarioContext context,
        EnterpriseSecurityAuditOptions cfg,
        CancellationToken cancellationToken)
    {
        bool seederInvoked = false;
        try
        {
            IServiceScopeFactory? scopeFactory = context.HostContext.Services.GetService<IServiceScopeFactory>();
            if (scopeFactory is not null)
            {
                using IServiceScope scope = scopeFactory.CreateScope();
                ISecurityDataSeeder? seeder = scope.ServiceProvider.GetService<ISecurityDataSeeder>();
                if (seeder is not null)
                {
                    _ = await seeder.SeedAsync(
                        scope.ServiceProvider,
                        cfg.TenantAId,
                        cfg.UserAId,
                        cancellationToken).ConfigureAwait(false);
                    seederInvoked = true;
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
                "[PrivilegeEscalationAndImpersonationPack] Per-persona recovery seeder attempt failed: {Message}",
                ex.Message);
        }

        return seederInvoked;
    }

    private static bool IsSoftDeletedRowSnapshot(FlowEntityRowSnapshot snapshot)
    {
        foreach (string col in new[] { "IsDeleted", "Deleted", "IsArchived" })
        {
            if (snapshot.ColumnValues.TryGetValue(col, out string? val) && !string.IsNullOrWhiteSpace(val))
            {
                string trimmed = val.Trim();
                if (string.Equals(trimmed, "true", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(trimmed, "1", StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }

        return false;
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
