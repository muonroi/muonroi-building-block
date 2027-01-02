using System.Diagnostics;
using System.Net.Http.Headers;
using System.Runtime.ExceptionServices;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Routing;
using Muonroi.SecurityTesting.Options;

namespace Muonroi.SecurityTesting.Simulation;

/// <summary>
/// Deep runtime simulation module auditing inbound ASP.NET Core gRPC server methods (<c>MapGrpcService&lt;T&gt;</c>)
/// over in-process HTTP/2 using pure-BCL reflection (zero dependency on <c>Grpc.AspNetCore.Server</c> or <c>Google.Protobuf</c>).
/// Detects unauthenticated / forged-token / cross-tenant spoofed gRPC access (<c>MSEC309</c>) and unhandled
/// <c>INTERNAL (13)</c> / HTTP 500 crashes, stack-trace leaks, and malformed-frame defects (<c>MSEC310</c>).
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation.")]
[SuppressMessage("Muonroi.CodeStandards", "MSTD0003", Justification = "Standalone OSS SecurityTesting package uses Microsoft.Extensions.Logging.ILogger directly with zero Muonroi.Logging dependency.")]
public sealed class GrpcServerSecuritySimulationModule : ISecurityDeepSimulationModule
{
    private const string GrpcTaintCanary = "__MUONROI_TAINT_grpc__?__msec_inj=1' OR 1=1; --\0";
    private const string DefaultAspNetGrpcHandlerCrashDetail = "Exception was thrown by handler";
    private static readonly byte[] EmptyGrpcFrame = [0x00, 0x00, 0x00, 0x00, 0x00];
    private static readonly byte[] MalformedGrpcFrame = [0x00, 0x00, 0x00, 0x00, 0x04, 0xFF, 0xFF, 0xFF, 0xFF];

    private static readonly string[] InfrastructureServicePrefixes =
    [
        "grpc.health.",
        "grpc.reflection.",
        "grpc.channelz."
    ];

    private static readonly string[] StackTraceLeakMarkers =
    [
        "System.NullReferenceException",
        "System.InvalidOperationException",
        "System.ArgumentNullException",
        "System.FormatException",
        "System.IndexOutOfRangeException",
        "Npgsql.PostgresException",
        "Microsoft.Data.SqlClient.SqlException",
        "   at ",
        ":line "
    ];

    private static readonly Regex BearerOrBasicTokenRegex = new(
        @"\b(Bearer|Basic)\s+[A-Za-z0-9\-._~+/]+=*",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex JwtTokenRegex = new(
        @"\beyJ[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}\b",
        RegexOptions.Compiled);

    private static readonly Regex SensitiveKeyValueRegex = new(
        @"\b(password|passwd|pwd|secret|client[_-]?secret|api[_-]?key|apikey|access[_-]?token|refresh[_-]?token|id[_-]?token|token|private[_-]?key|signing[_-]?key|auth[_-]?key|sas[_-]?token|authorization)\s*([=:])\s*(""[^""]*""|'[^']*'|[^\s;,\]\}\)]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly MuonroiSecurityTestOptions _options;
    private readonly ILogger<GrpcServerSecuritySimulationModule> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="GrpcServerSecuritySimulationModule"/> class.
    /// </summary>
    public GrpcServerSecuritySimulationModule(
        MuonroiSecurityTestOptions? options = null,
        ILogger<GrpcServerSecuritySimulationModule>? logger = null)
    {
        _options = options ?? new MuonroiSecurityTestOptions();
        _logger = logger ?? NullLogger<GrpcServerSecuritySimulationModule>.Instance;
    }

    /// <inheritdoc />
    public string Name => "GrpcServerSecuritySimulationModule";

    /// <inheritdoc />
    public async Task<SecurityDeepSimulationModuleResult> ExecuteAsync(
        SecurityScenarioContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (!_options.EnableGrpcServerSimulation)
        {
            return new SecurityDeepSimulationModuleResult();
        }

        List<DiscoveredGrpcMethod> methods = DiscoverGrpcMethods(context.HostContext.Services);
        if (methods.Count == 0)
        {
            return new SecurityDeepSimulationModuleResult();
        }

        _logger.LogInformation(
            "[GrpcServerSecuritySimulationModule] Discovered {Count} inbound gRPC server method(s) to audit.",
            methods.Count);

        (bool hasInternalPortPosture, string? postureSource) = DetectInternalGrpcPortPosture(
            context.HostContext.Services,
            context.HostContext);
        string exposureAssumption = hasInternalPortPosture
            ? "InternalPortConfigured_IfInternalGrpcPortExposed"
            : "InProcessUnverified_IfInternalGrpcPortExposed";

        (string HeaderName, string HeaderValue)? tenantRoutingHeader = await TryDiscoverNonAuthTenantRoutingHeaderAsync(
                context,
                _options,
                cancellationToken)
            .ConfigureAwait(false);

        List<MSecurityFinding> findings = [];
        List<SecurityAsyncSurfaceRecord> surfaceRecords = [];
        List<UnauthenticatedGrpcMethodHit> unauthenticatedHits = [];
        int probesExecuted = 0;

        using HttpClient anonymousClient = context.HostContext.CreateClient();
        StripAuthAndTenantHeaders(anonymousClient, tenantRoutingHeader?.HeaderName);

        using ScopedEfSqlAuditListener sqlListener = ScopedEfSqlAuditListener.ForHost(context.HostContext.Services);
        WriteSinkRunTracker writeSinkTracker = WriteSinkRunTracker.FromServices(context.HostContext.Services, _options);
        List<(MSecurityFinding Finding, string CallerKey, List<ObservedSqlCommand> SqlCommands)> tenantSpoofFindings = [];

        foreach (DiscoveredGrpcMethod method in methods)
        {
            cancellationToken.ThrowIfCancellationRequested();

            string endpointId = $"GRPC {method.FullName}";
            byte[] validFrame = BuildSerializedProtobufFrame(method.RequestType, ProtobufMutationKind.ValidSample, ilStringSeed: null, ilNumericSeed: null);

            int methodProbesRun = 0;
            int methodSqlReads = 0;
            int methodSqlWrites = 0;
            bool tenantHeaderRoutable = false;
            string? tenantHeaderUsed = null;
            List<SecurityAsyncPhaseOutcome> phaseOutcomes = [];
            string? methodExceptionSummary = null;

            // 1. MSEC309 / Phase 1: AnonymousDefault Probe (executed for every method so PhaseOutcomes is always populated)
            probesExecuted++;
            methodProbesRun++;
            GrpcProbeOutcome bareAnonOutcome;
            List<ObservedSqlCommand> bareAnonSql;
            using (sqlListener.BeginCapture(out bareAnonSql, allowFallbackAcrossThreads: true))
            {
                bareAnonOutcome = await SendGrpcProbeAsync(
                        anonymousClient,
                        method.FullName,
                        validFrame,
                        applyHeaders: null,
                        context.HostContext,
                        method.ServiceType.Assembly,
                        method.ServiceType.FullName,
                        cancellationToken)
                    .ConfigureAwait(false);
            }

            int anonPhaseReads = 0;
            int anonPhaseWrites = 0;
            _ = writeSinkTracker.RecordCommandsAndObserve(
                endpointId,
                callerKey: "Anonymous",
                succeeded: bareAnonOutcome.ReachedHandler && bareAnonOutcome.GrpcStatus == 0,
                refusedBeforeHandler: !bareAnonOutcome.ReachedHandler
                    || bareAnonOutcome.GrpcStatus is 7 or 16 or 12
                    || bareAnonOutcome.HttpStatusCode is 401 or 403 or 404,
                commands: bareAnonSql);
            CountSqlCommands(bareAnonSql, writeSinkTracker, "Anonymous", ref anonPhaseReads, ref anonPhaseWrites, out _);
            methodSqlReads += anonPhaseReads;
            methodSqlWrites += anonPhaseWrites;
            GrpcProbeOutcome effectiveAnonOutcome = bareAnonOutcome;

            // If bare anonymous call did NOT reach handler cleanly (e.g., HTTP 403/400 from multi-tenant middleware
            // or INTERNAL 13 caused by missing tenant routing header) and a non-auth tenant routing header is known,
            // re-probe with ONLY that tenant header (NO auth!).
            if (!method.IsPublicOrAllowAnonymous
                && (!bareAnonOutcome.ReachedHandler || bareAnonOutcome.IsInternalOrServerError)
                && tenantRoutingHeader is { } tenantHeader)
            {
                probesExecuted++;
                methodProbesRun++;
                GrpcProbeOutcome tenantHeaderAnonOutcome;
                List<ObservedSqlCommand> tenantAnonSql;
                using (sqlListener.BeginCapture(out tenantAnonSql, allowFallbackAcrossThreads: true))
                {
                    tenantHeaderAnonOutcome = await SendGrpcProbeAsync(
                            anonymousClient,
                            method.FullName,
                            validFrame,
                            req =>
                            {
                                req.Headers.TryAddWithoutValidation(tenantHeader.HeaderName, tenantHeader.HeaderValue);
                            },
                            context.HostContext,
                            method.ServiceType.Assembly,
                            method.ServiceType.FullName,
                            cancellationToken)
                        .ConfigureAwait(false);
                }

                int tenantAnonReads = 0;
                int tenantAnonWrites = 0;
                _ = writeSinkTracker.RecordCommandsAndObserve(
                    endpointId,
                    callerKey: "Anonymous",
                    succeeded: tenantHeaderAnonOutcome.ReachedHandler && tenantHeaderAnonOutcome.GrpcStatus == 0,
                    refusedBeforeHandler: !tenantHeaderAnonOutcome.ReachedHandler
                        || tenantHeaderAnonOutcome.GrpcStatus is 7 or 16 or 12
                        || tenantHeaderAnonOutcome.HttpStatusCode is 401 or 403 or 404,
                    commands: tenantAnonSql);
                CountSqlCommands(tenantAnonSql, writeSinkTracker, "Anonymous", ref tenantAnonReads, ref tenantAnonWrites, out _);
                anonPhaseReads += tenantAnonReads;
                anonPhaseWrites += tenantAnonWrites;
                methodSqlReads += tenantAnonReads;
                methodSqlWrites += tenantAnonWrites;
                tenantHeaderUsed = $"{tenantHeader.HeaderName}={tenantHeader.HeaderValue}";

                if (tenantHeaderAnonOutcome.ReachedHandler)
                {
                    tenantHeaderRoutable = true;
                    effectiveAnonOutcome = tenantHeaderAnonOutcome;
                }
                else if (bareAnonOutcome.GrpcStatus is null
                    && tenantHeaderAnonOutcome.GrpcStatus.HasValue
                    && tenantHeaderAnonOutcome.GrpcStatus.Value is not (16 or 7 or 12))
                {
                    tenantHeaderRoutable = true;
                    effectiveAnonOutcome = tenantHeaderAnonOutcome;
                }
                else if (bareAnonOutcome.GrpcStatus is null && tenantHeaderAnonOutcome.GrpcStatus is not null)
                {
                    effectiveAnonOutcome = tenantHeaderAnonOutcome;
                }
            }

            phaseOutcomes.Add(new SecurityAsyncPhaseOutcome(
                Phase: "AnonymousDefault",
                Outcome: ClassifyGrpcPhaseOutcome(effectiveAnonOutcome),
                SqlReads: anonPhaseReads,
                SqlWrites: anonPhaseWrites,
                Details: FormatPhaseDetails(effectiveAnonOutcome)));

            // Wave 22 (H2) + Wave 28 (N5): Any non-public anonymous call whose gRPC status is NOT UNAUTHENTICATED (16),
            // NOT PERMISSION_DENIED (7), and NOT UNIMPLEMENTED (12) — INCLUDING unhandled INTERNAL (13) or UNKNOWN (2)
            // handler crashes when HasAuthorizeMetadata == false — reached handler logic without authentication.
            bool reachedWithoutAuth = !method.IsPublicOrAllowAnonymous
                && effectiveAnonOutcome.GrpcStatus.HasValue
                && effectiveAnonOutcome.GrpcStatus.Value is not (16 or 7 or 12)
                && (!effectiveAnonOutcome.IsUnhandledCrashStatus || !method.HasAuthorizeMetadata);

            if (!method.IsPublicOrAllowAnonymous)
            {
                if (reachedWithoutAuth)
                {
                    unauthenticatedHits.Add(new UnauthenticatedGrpcMethodHit(
                        Method: method,
                        Outcome: effectiveAnonOutcome,
                        TenantHeaderRoutable: tenantHeaderRoutable,
                        TenantHeaderUsed: tenantHeaderUsed));
                }

                // 2. MSEC309 — Forged JWT Token Probe
                probesExecuted++;
                methodProbesRun++;
                GrpcProbeOutcome forgedOutcome;
                List<ObservedSqlCommand> forgedSql;
                using (sqlListener.BeginCapture(out forgedSql, allowFallbackAcrossThreads: true))
                {
                    forgedOutcome = await SendGrpcProbeAsync(
                            anonymousClient,
                            method.FullName,
                            validFrame,
                            req =>
                            {
                                if (tenantHeaderRoutable && tenantRoutingHeader is { } th)
                                {
                                    req.Headers.TryAddWithoutValidation(th.HeaderName, th.HeaderValue);
                                }

                                req.Headers.TryAddWithoutValidation("Authorization", "Bearer invalid.forged.token");
                            },
                            context.HostContext,
                            method.ServiceType.Assembly,
                            method.ServiceType.FullName,
                            cancellationToken)
                        .ConfigureAwait(false);
                }

                _ = writeSinkTracker.RecordCommandsAndObserve(
                    endpointId,
                    callerKey: "ForgedJwt",
                    succeeded: forgedOutcome.ReachedHandler && forgedOutcome.GrpcStatus == 0,
                    refusedBeforeHandler: !forgedOutcome.ReachedHandler
                        || forgedOutcome.GrpcStatus is 7 or 16 or 12
                        || forgedOutcome.HttpStatusCode is 401 or 403 or 404,
                    commands: forgedSql);
                CountSqlCommands(forgedSql, writeSinkTracker, "ForgedJwt", ref methodSqlReads, ref methodSqlWrites, out _);

                if (forgedOutcome.ReachedHandler && !reachedWithoutAuth)
                {
                    findings.Add(new MSecurityFinding
                    {
                        RuleId = MSecurityRuleIds.MSEC309,
                        Severity = hasInternalPortPosture ? MSecuritySeverity.Medium : MSecuritySeverity.Critical,
                        OwaspApiCategory = "API2:2023",
                        OwaspTop10Category = "A07:2025",
                        CweId = "CWE-287",
                        EndpointId = endpointId,
                        LocationType = method.ServiceType.FullName,
                        LocationMember = method.MethodName,
                        IsRuntimeFinding = true,
                        Message = $"Inbound gRPC method '{method.FullName}' allowed a forged Bearer JWT token to reach handler logic ({FormatGrpcStatusName(forgedOutcome.GrpcStatus)}({forgedOutcome.GrpcStatus})) instead of returning UNAUTHENTICATED (16).",
                        Evidence = $"Persona=ForgedJwt; GrpcPath={method.FullName}; HttpStatus={forgedOutcome.HttpStatusCode}; GrpcStatus={forgedOutcome.GrpcStatus}; GrpcStatusName={FormatGrpcStatusName(forgedOutcome.GrpcStatus)}; ReachedHandlerCount=1/1; StatusBreakdown=[{FormatGrpcStatusName(forgedOutcome.GrpcStatus)}=1]; InternalPortPosture={hasInternalPortPosture}; ExposureAssumption={exposureAssumption}; PayloadJson={{}}"
                    });
                }
            }

            // Obtain authenticated persona envelope (if available) for AuthenticatedContext phase, tenant spoof & deep Protobuf fuzzing
            SecurityAuthEnvelope? ownerEnvelope = await TryAuthenticateOwnerAsync(context, method, cancellationToken)
                .ConfigureAwait(false);

            // Phase 2: AuthenticatedContext Probe (with AuthorizedOwner envelope headers when available)
            GrpcProbeOutcome? authContextOutcome = null;
            if (ownerEnvelope is { IsSupported: true } activeAuthContextEnvelope)
            {
                probesExecuted++;
                methodProbesRun++;
                List<ObservedSqlCommand> authCtxSql;
                using (sqlListener.BeginCapture(out authCtxSql, allowFallbackAcrossThreads: true))
                {
                    authContextOutcome = await SendGrpcProbeAsync(
                            anonymousClient,
                            method.FullName,
                            validFrame,
                            req => ApplyAuthenticatedContextMetadata(req, activeAuthContextEnvelope),
                            context.HostContext,
                            method.ServiceType.Assembly,
                            method.ServiceType.FullName,
                            cancellationToken)
                        .ConfigureAwait(false);
                }

                int authCtxReads = 0;
                int authCtxWrites = 0;
                _ = writeSinkTracker.RecordCommandsAndObserve(
                    endpointId,
                    callerKey: "AuthorizedOwner",
                    succeeded: authContextOutcome.ReachedHandler && authContextOutcome.GrpcStatus == 0,
                    refusedBeforeHandler: !authContextOutcome.ReachedHandler
                        || authContextOutcome.GrpcStatus is 7 or 16 or 12
                        || authContextOutcome.HttpStatusCode is 401 or 403,
                    commands: authCtxSql);
                CountSqlCommands(authCtxSql, writeSinkTracker, "AuthorizedOwner", ref authCtxReads, ref authCtxWrites, out _);
                methodSqlReads += authCtxReads;
                methodSqlWrites += authCtxWrites;

                phaseOutcomes.Add(new SecurityAsyncPhaseOutcome(
                    Phase: "AuthenticatedContext",
                    Outcome: ClassifyGrpcPhaseOutcome(authContextOutcome),
                    SqlReads: authCtxReads,
                    SqlWrites: authCtxWrites,
                    Details: FormatPhaseDetails(authContextOutcome)));

                if (authContextOutcome.IsInternalOrServerError)
                {
                    methodExceptionSummary ??= FormatGrpcExceptionSummary("AuthenticatedContext", authContextOutcome);
                }
            }
            else
            {
                phaseOutcomes.Add(new SecurityAsyncPhaseOutcome(
                    Phase: "AuthenticatedContext",
                    Outcome: "NotEvaluated",
                    SqlReads: 0,
                    SqlWrites: 0,
                    Details: "AuthAdapter AuthorizedOwner envelope not available"));
            }

            // 3. MSEC309 — Cross-Tenant Metadata Spoofing Probe (TenantA JWT + spoofed tenant header: tenant-b)
            if (!method.IsPublicOrAllowAnonymous
                && ownerEnvelope is { IsSupported: true } activeOwnerEnvelope
                && context.Profile == SecurityAuditProfile.MuonroiEnterprise)
            {
                probesExecuted++;
                methodProbesRun++;
                string spoofHeaderName = string.IsNullOrWhiteSpace(activeOwnerEnvelope.TenantHeaderName)
                    ? "x-tenant-id"
                    : activeOwnerEnvelope.TenantHeaderName;

                List<ObservedSqlCommand> spoofSql;
                GrpcProbeOutcome spoofOutcome;
                using (sqlListener.BeginCapture(out spoofSql, allowFallbackAcrossThreads: true))
                {
                    spoofOutcome = await SendGrpcProbeAsync(
                            anonymousClient,
                            method.FullName,
                            validFrame,
                            req =>
                            {
                                ApplyAuthenticatedContextMetadata(req, activeOwnerEnvelope);
                                _ = req.Headers.Remove("X-Tenant-Id");
                                _ = req.Headers.Remove("x-tenant-id");
                                _ = req.Headers.Remove(spoofHeaderName);
                                req.Headers.TryAddWithoutValidation(spoofHeaderName, context.TenantBId);
                            },
                            context.HostContext,
                            method.ServiceType.Assembly,
                            method.ServiceType.FullName,
                            cancellationToken)
                        .ConfigureAwait(false);
                }

                bool spoofSucceeded = spoofOutcome.ReachedHandler && spoofOutcome.GrpcStatus == 0;
                bool spoofRefused = !spoofOutcome.ReachedHandler
                    || spoofOutcome.GrpcStatus is 7 or 16 or 12;
                _ = writeSinkTracker.RecordCommandsAndObserve(
                    endpointId,
                    callerKey: "TenantSpoof",
                    succeeded: spoofSucceeded,
                    refusedBeforeHandler: spoofRefused,
                    commands: spoofSql);
                CountSqlCommands(spoofSql, writeSinkTracker, "TenantSpoof", ref methodSqlReads, ref methodSqlWrites, out List<WriteSinkPassiveReason> spoofPassiveReasons);

                int substantiveSpoofWrites = spoofSql.Count(s =>
                    ScopedEfSqlAuditListener.IsWriteOperation(s.Operation)
                    && writeSinkTracker.ClassifyWrite("TenantSpoof", s) == WriteSinkPassiveReason.None);
                if (spoofOutcome.ReachedHandler && substantiveSpoofWrites > 0)
                {
                    string passiveSegment = spoofPassiveReasons.Count > 0
                        ? $"; PassiveReason={WriteSinkRunTracker.FormatPassiveReasons(spoofPassiveReasons)}"
                        : string.Empty;
                    MSecurityFinding spoofFinding = new()
                    {
                        RuleId = MSecurityRuleIds.MSEC309,
                        Severity = MSecuritySeverity.Critical,
                        OwaspApiCategory = "API1:2023",
                        OwaspTop10Category = "A01:2025",
                        CweId = "CWE-639",
                        EndpointId = endpointId,
                        LocationType = method.ServiceType.FullName,
                        LocationMember = method.MethodName,
                        IsRuntimeFinding = true,
                        Message = $"Inbound gRPC method '{method.FullName}' accepted a mismatched cross-tenant metadata header ({spoofHeaderName}={context.TenantBId} with TenantA credentials) and mutated database state.",
                        Evidence = $"Persona=TenantSpoof; GrpcPath={method.FullName}; SpoofHeader={spoofHeaderName}; SpoofedTenant={context.TenantBId}; GrpcStatus={spoofOutcome.GrpcStatus}; DbWrites={substantiveSpoofWrites}{passiveSegment}; PayloadJson={{}}"
                    };
                    findings.Add(spoofFinding);
                    tenantSpoofFindings.Add((spoofFinding, "TenantSpoof", spoofSql));
                }
            }

            // 4. MSEC310 — Protobuf Input Fuzzing & Malformed Wire Frame Hardening
            List<(string Label, byte[] Frame)> fuzzFrames = BuildFuzzFrames(method);
            bool reportedCrashForMethod = false;
            bool reportedStackLeakForMethod = false;

            foreach ((string label, byte[] frame) in fuzzFrames)
            {
                cancellationToken.ThrowIfCancellationRequested();

                // Always execute core phases (EmptyDefaultProtobuf, TaintAndBoundaryProtobuf) for PhaseOutcomes completeness;
                // once a critical stack-trace leak is already reported, skip remaining secondary fuzz frames.
                bool isCorePhase = string.Equals(label, "EmptyDefaultProtobuf", StringComparison.Ordinal)
                    || string.Equals(label, "TaintAndBoundaryProtobuf", StringComparison.Ordinal);
                if (reportedStackLeakForMethod && !isCorePhase)
                {
                    continue;
                }

                probesExecuted++;
                methodProbesRun++;

                List<ObservedSqlCommand> fuzzSql;
                GrpcProbeOutcome fuzzOutcome;
                using (sqlListener.BeginCapture(out fuzzSql, allowFallbackAcrossThreads: true))
                {
                    fuzzOutcome = await SendGrpcProbeAsync(
                            anonymousClient,
                            method.FullName,
                            frame,
                            req =>
                            {
                                if (ownerEnvelope is { IsSupported: true } fuzzOwner)
                                {
                                    ApplyAuthenticatedContextMetadata(req, fuzzOwner);
                                }
                                else if (tenantRoutingHeader is { } th)
                                {
                                    req.Headers.TryAddWithoutValidation(th.HeaderName, th.HeaderValue);
                                }
                            },
                            context.HostContext,
                            method.ServiceType.Assembly,
                            method.ServiceType.FullName,
                            cancellationToken)
                        .ConfigureAwait(false);
                }

                int fuzzPhaseReads = 0;
                int fuzzPhaseWrites = 0;
                _ = writeSinkTracker.RecordCommandsAndObserve(
                    endpointId,
                    callerKey: "Fuzz",
                    succeeded: fuzzOutcome.ReachedHandler && fuzzOutcome.GrpcStatus == 0,
                    refusedBeforeHandler: !fuzzOutcome.ReachedHandler
                        || fuzzOutcome.GrpcStatus is 7 or 16 or 12
                        || fuzzOutcome.HttpStatusCode is 401 or 403,
                    commands: fuzzSql);
                CountSqlCommands(fuzzSql, writeSinkTracker, "Fuzz", ref fuzzPhaseReads, ref fuzzPhaseWrites, out _);
                methodSqlReads += fuzzPhaseReads;
                methodSqlWrites += fuzzPhaseWrites;

                phaseOutcomes.Add(new SecurityAsyncPhaseOutcome(
                    Phase: label,
                    Outcome: ClassifyGrpcPhaseOutcome(fuzzOutcome),
                    SqlReads: fuzzPhaseReads,
                    SqlWrites: fuzzPhaseWrites,
                    Details: FormatPhaseDetails(fuzzOutcome)));

                bool leakedStack = ContainsStackTraceLeak(fuzzOutcome.GrpcMessage) || ContainsStackTraceLeak(fuzzOutcome.BodySnippet);
                bool isUnhandledInternal = fuzzOutcome.IsInternalOrServerError;

                if (isUnhandledInternal)
                {
                    methodExceptionSummary ??= FormatGrpcExceptionSummary(label, fuzzOutcome);
                }

                if (leakedStack && !reportedStackLeakForMethod)
                {
                    bool fuzzRanWithoutAuth = ownerEnvelope is not { IsSupported: true };
                    string stackCrashCategory = ClassifyCrashCategory(fuzzOutcome, ranWithoutAuthContext: fuzzRanWithoutAuth);
                    MSecurityFinding stackLeakFinding = new()
                    {
                        RuleId = MSecurityRuleIds.MSEC310,
                        Severity = MSecuritySeverity.High,
                        OwaspApiCategory = "API8:2023",
                        OwaspTop10Category = "A10:2025",
                        CweId = "CWE-209",
                        EndpointId = endpointId,
                        LocationType = method.ServiceType.FullName,
                        LocationMember = method.MethodName,
                        IsRuntimeFinding = true,
                        Message = $"Inbound gRPC method '{method.FullName}' leaked internal exception or stack-trace details in response during '{label}' probe.",
                        Evidence = BuildMsec310Evidence(
                            cause: "StackTraceLeak",
                            probeLabel: label,
                            grpcPath: method.FullName,
                            outcome: fuzzOutcome,
                            triggerReachability: "DirectClientInput",
                            leakedStackTrace: true,
                            exposureAssumption: exposureAssumption,
                            grpcMessageMaxLen: 240,
                            crashCategory: stackCrashCategory)
                    };

                    if (reportedCrashForMethod)
                    {
                        int existingIdx = findings.FindLastIndex(f =>
                            string.Equals(f.RuleId, MSecurityRuleIds.MSEC310, StringComparison.Ordinal)
                            && string.Equals(f.EndpointId, endpointId, StringComparison.Ordinal));
                        if (existingIdx >= 0)
                        {
                            findings[existingIdx] = stackLeakFinding;
                        }
                        else
                        {
                            findings.Add(stackLeakFinding);
                        }
                    }
                    else
                    {
                        findings.Add(stackLeakFinding);
                    }

                    reportedCrashForMethod = true;
                    reportedStackLeakForMethod = true;
                    continue;
                }

                if (isUnhandledInternal && !reportedCrashForMethod)
                {
                    // Skip malformed-frame INTERNAL (13) when gRPC framework itself returns INTERNAL/INVALID_ARGUMENT without stack leak
                    if (string.Equals(label, "MalformedWireFrame", StringComparison.Ordinal) && fuzzOutcome.HttpStatusCode < 500)
                    {
                        continue;
                    }

                    bool fuzzRanWithoutAuth = ownerEnvelope is not { IsSupported: true };
                    string fuzzCrashCategory = ClassifyCrashCategory(fuzzOutcome, ranWithoutAuthContext: fuzzRanWithoutAuth);
                    string fuzzStatusLabel = FormatGrpcCrashStatusLabel(fuzzOutcome.GrpcStatus);

                    if (fuzzOutcome.TriggeredDownstreamHttpInSandbox)
                    {
                        findings.Add(new MSecurityFinding
                        {
                            RuleId = MSecurityRuleIds.MSEC310,
                            Severity = MSecuritySeverity.Info,
                            OwaspApiCategory = "API10:2023",
                            OwaspTop10Category = "A10:2025",
                            CweId = "CWE-755",
                            EndpointId = endpointId,
                            LocationType = method.ServiceType.FullName,
                            LocationMember = method.MethodName,
                            IsRuntimeFinding = true,
                            Message = $"Inbound gRPC method '{method.FullName}' propagated a sandbox-blocked downstream HTTP failure as gRPC {fuzzStatusLabel} / HTTP {fuzzOutcome.HttpStatusCode} instead of UNAVAILABLE (14).",
                            Evidence = BuildMsec310Evidence(
                                cause: "DownstreamHttpBlockedInSandbox",
                                probeLabel: label,
                                grpcPath: method.FullName,
                                outcome: fuzzOutcome,
                                triggerReachability: "DirectClientInput",
                                leakedStackTrace: false,
                                exposureAssumption: exposureAssumption,
                                grpcMessageMaxLen: 180,
                                crashCategory: fuzzCrashCategory)
                        });
                    }
                    else
                    {
                        bool isMissingAnonContext = string.Equals(
                            fuzzCrashCategory,
                            "MissingAnonymousCallerContext",
                            StringComparison.Ordinal);
                        findings.Add(new MSecurityFinding
                        {
                            RuleId = MSecurityRuleIds.MSEC310,
                            Severity = isMissingAnonContext ? MSecuritySeverity.Low : MSecuritySeverity.Medium,
                            OwaspApiCategory = "API8:2023",
                            OwaspTop10Category = "A10:2025",
                            CweId = "CWE-755",
                            EndpointId = endpointId,
                            LocationType = method.ServiceType.FullName,
                            LocationMember = method.MethodName,
                            IsRuntimeFinding = true,
                            Message = isMissingAnonContext
                                ? $"Inbound gRPC method '{method.FullName}' crashed with unhandled gRPC {fuzzStatusLabel} / HTTP {fuzzOutcome.HttpStatusCode} on '{label}' probe due to missing anonymous caller context."
                                : $"Inbound gRPC method '{method.FullName}' crashed with unhandled gRPC {fuzzStatusLabel} / HTTP {fuzzOutcome.HttpStatusCode} on '{label}' Protobuf fuzz probe.",
                            Evidence = BuildMsec310Evidence(
                                cause: isMissingAnonContext ? "EmptyAmbientContextUnhandledError" : "ApplicationUnhandledError",
                                probeLabel: label,
                                grpcPath: method.FullName,
                                outcome: fuzzOutcome,
                                triggerReachability: isMissingAnonContext ? "EmptyAmbientContextOnly" : "DirectClientInput",
                                leakedStackTrace: false,
                                exposureAssumption: exposureAssumption,
                                grpcMessageMaxLen: 180,
                                crashCategory: fuzzCrashCategory)
                        });
                    }

                    reportedCrashForMethod = true;
                }
            }

            // 5. MSEC310 Context-Dependency & Posture Calibration (Wave 22 H4 + Wave 28 N5):
            // Align severity with MSEC309's in-process exposure assumption:
            //   - High: LeakedStackTrace=True
            //   - Medium: DirectClientInput unhandled INTERNAL (13) / UNKNOWN (2) handler crash without stack trace leak
            //   - Low: MissingAnonymousCallerContext / EmptyAmbientContextOnly crash
            //   - Info: DownstreamHttpBlockedInSandbox
            if (!reportedCrashForMethod)
            {
                if (authContextOutcome is { IsInternalOrServerError: true })
                {
                    bool authLeakedStack = ContainsStackTraceLeak(authContextOutcome.GrpcMessage)
                        || ContainsStackTraceLeak(authContextOutcome.BodySnippet);
                    methodExceptionSummary ??= FormatGrpcExceptionSummary("AuthenticatedContext", authContextOutcome);

                    MSecuritySeverity severity = authLeakedStack
                        ? MSecuritySeverity.High
                        : (authContextOutcome.TriggeredDownstreamHttpInSandbox ? MSecuritySeverity.Info : MSecuritySeverity.Medium);
                    string cause = authLeakedStack
                        ? "StackTraceLeak"
                        : (authContextOutcome.TriggeredDownstreamHttpInSandbox
                            ? "DownstreamHttpBlockedInSandbox"
                            : "ApplicationUnhandledError");
                    string authStatusLabel = FormatGrpcCrashStatusLabel(authContextOutcome.GrpcStatus);

                    findings.Add(new MSecurityFinding
                    {
                        RuleId = MSecurityRuleIds.MSEC310,
                        Severity = severity,
                        OwaspApiCategory = "API8:2023",
                        OwaspTop10Category = "A10:2025",
                        CweId = authLeakedStack ? "CWE-209" : "CWE-755",
                        EndpointId = endpointId,
                        LocationType = method.ServiceType.FullName,
                        LocationMember = method.MethodName,
                        IsRuntimeFinding = true,
                        Message = $"Inbound gRPC method '{method.FullName}' crashed with unhandled gRPC {authStatusLabel} / HTTP {authContextOutcome.HttpStatusCode} even with valid authenticated context metadata.",
                        Evidence = BuildMsec310Evidence(
                            cause: cause,
                            probeLabel: "AuthenticatedContext",
                            grpcPath: method.FullName,
                            outcome: authContextOutcome,
                            triggerReachability: "DirectClientInput",
                            leakedStackTrace: authLeakedStack,
                            exposureAssumption: exposureAssumption,
                            grpcMessageMaxLen: authLeakedStack ? 240 : 180,
                            crashCategory: "InputOrHandlerException")
                    });
                    reportedCrashForMethod = true;
                }
                else if (effectiveAnonOutcome.IsInternalOrServerError)
                {
                    bool anonLeakedStack = ContainsStackTraceLeak(effectiveAnonOutcome.GrpcMessage)
                        || ContainsStackTraceLeak(effectiveAnonOutcome.BodySnippet);
                    bool didNotCrashWithAuthContext = authContextOutcome is not null && !authContextOutcome.IsInternalOrServerError;
                    string anonCrashCategory = ClassifyCrashCategory(
                        effectiveAnonOutcome,
                        ranWithoutAuthContext: true,
                        didNotCrashWithAuthContext: didNotCrashWithAuthContext,
                        tenantHeaderRoutable: tenantHeaderRoutable);
                    bool emptyAmbientContextOnly = string.Equals(
                        anonCrashCategory,
                        "MissingAnonymousCallerContext",
                        StringComparison.Ordinal);
                    string anonStatusLabel = FormatGrpcCrashStatusLabel(effectiveAnonOutcome.GrpcStatus);
                    methodExceptionSummary ??= FormatGrpcExceptionSummary("AnonymousDefault", effectiveAnonOutcome);

                    MSecuritySeverity severity;
                    if (anonLeakedStack)
                    {
                        severity = MSecuritySeverity.High;
                    }
                    else if (effectiveAnonOutcome.TriggeredDownstreamHttpInSandbox)
                    {
                        severity = MSecuritySeverity.Info;
                    }
                    else
                    {
                        severity = emptyAmbientContextOnly ? MSecuritySeverity.Low : MSecuritySeverity.Medium;
                    }

                    string reachability = emptyAmbientContextOnly
                        ? "EmptyAmbientContextOnly"
                        : "DirectClientInput";
                    string cause = anonLeakedStack
                        ? "StackTraceLeak"
                        : (effectiveAnonOutcome.TriggeredDownstreamHttpInSandbox
                            ? "DownstreamHttpBlockedInSandbox"
                            : (emptyAmbientContextOnly ? "EmptyAmbientContextUnhandledError" : "ApplicationUnhandledError"));

                    findings.Add(new MSecurityFinding
                    {
                        RuleId = MSecurityRuleIds.MSEC310,
                        Severity = severity,
                        OwaspApiCategory = "API8:2023",
                        OwaspTop10Category = "A10:2025",
                        CweId = anonLeakedStack ? "CWE-209" : "CWE-755",
                        EndpointId = endpointId,
                        LocationType = method.ServiceType.FullName,
                        LocationMember = method.MethodName,
                        IsRuntimeFinding = true,
                        Message = emptyAmbientContextOnly
                            ? $"Inbound gRPC method '{method.FullName}' crashed with unhandled gRPC {anonStatusLabel} when ambient caller context metadata was missing."
                            : $"Inbound gRPC method '{method.FullName}' crashed with unhandled gRPC {anonStatusLabel} / HTTP {effectiveAnonOutcome.HttpStatusCode} on anonymous default probe.",
                        Evidence = BuildMsec310Evidence(
                            cause: cause,
                            probeLabel: "AnonymousDefault",
                            grpcPath: method.FullName,
                            outcome: effectiveAnonOutcome,
                            triggerReachability: reachability,
                            leakedStackTrace: anonLeakedStack,
                            exposureAssumption: exposureAssumption,
                            grpcMessageMaxLen: anonLeakedStack ? 240 : 180,
                            crashCategory: anonCrashCategory)
                    });
                    reportedCrashForMethod = true;
                }
            }

            // Record execution ledger entry for EVERY discovered gRPC method (T5 + Wave 21 PhaseOutcomes & ExceptionSummary)
            GrpcProbeOutcome recordedOutcome = effectiveAnonOutcome;
            string surfaceStatus;
            if (reportedCrashForMethod)
            {
                surfaceStatus = "Crashed";
            }
            else if (method.IsPublicOrAllowAnonymous)
            {
                surfaceStatus = recordedOutcome.ReachedHandler
                    ? "ReachedHandler"
                    : (recordedOutcome.IsAuthRejected ? "AuthRejected" : "NotEvaluated");
            }
            else if (effectiveAnonOutcome.ReachedHandler)
            {
                surfaceStatus = "ReachedHandler";
            }
            else if (effectiveAnonOutcome.IsAuthRejected)
            {
                surfaceStatus = "AuthRejected";
            }
            else
            {
                surfaceStatus = "NotEvaluated";
            }

            surfaceRecords.Add(new SecurityAsyncSurfaceRecord
            {
                SurfaceKind = "GrpcMethod",
                ServiceName = method.ServiceName,
                MemberName = method.MethodName,
                Target = endpointId,
                Status = surfaceStatus,
                ProbesRun = methodProbesRun,
                ObservedSqlReads = methodSqlReads,
                ObservedSqlWrites = methodSqlWrites,
                ExceptionSummary = methodExceptionSummary,
                PhaseOutcomes = phaseOutcomes.AsReadOnly(),
                Notes =
                    $"RpcType={method.RpcType}; GrpcStatus={recordedOutcome.GrpcStatus?.ToString(CultureInfo.InvariantCulture) ?? "none"}; " +
                    $"HttpStatus={recordedOutcome.HttpStatusCode.ToString(CultureInfo.InvariantCulture)}; " +
                    $"HasAuthorizeMetadata={method.HasAuthorizeMetadata}; IsPublic={method.IsPublicOrAllowAnonymous}; " +
                    $"InternalPortPosture={hasInternalPortPosture}; TenantHeaderUsed={tenantHeaderUsed ?? "none"}; TenantHeaderRoutable={tenantHeaderRoutable}"
            });
        }

        // Emit consolidated service-level MSEC309 unauthenticated-access findings (Wave 22 H2)
        EmitUnauthenticatedGrpcFindings(
            findings,
            methods,
            unauthenticatedHits,
            hasInternalPortPosture,
            postureSource,
            exposureAssumption);

        // Gate item 5: reconcile early-method TenantSpoof MSEC309 findings if a middleware INSERT shape
        // crossed the >= 3 distinct endpoints + pre-handler refusal threshold later in the gRPC sweep.
        foreach ((MSecurityFinding finding, string callerKey, List<ObservedSqlCommand> spoofSql) in tenantSpoofFindings)
        {
            bool stillHasSubstantiveWrite = spoofSql.Any(s =>
                ScopedEfSqlAuditListener.IsWriteOperation(s.Operation)
                && writeSinkTracker.ClassifyWrite(callerKey, s) == WriteSinkPassiveReason.None);
            if (!stillHasSubstantiveWrite)
            {
                findings.Remove(finding);
            }
        }

        // S7: Group repetitive MSEC310 findings by (CrashCategory, RootExceptionType, Severity)
        GroupRepetitiveMsec310Findings(findings);

        return new SecurityDeepSimulationModuleResult
        {
            Findings = findings,
            ProbesExecuted = probesExecuted,
            SurfaceRecords = surfaceRecords
        };
    }

    private static void GroupRepetitiveMsec310Findings(List<MSecurityFinding> findings)
    {
        List<MSecurityFinding> msec310 = findings
            .Where(static f => string.Equals(f.RuleId, MSecurityRuleIds.MSEC310, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (msec310.Count <= 1)
        {
            return;
        }

        List<IGrouping<(string CrashCategory, string RootExceptionType, MSecuritySeverity Severity), MSecurityFinding>> groups = msec310
            .GroupBy(static f => (
                CrashCategory: ExtractEvidenceField(f.Evidence, "CrashCategory=") ?? "InputOrHandlerException",
                RootExceptionType: ExtractEvidenceField(f.Evidence, "RootExceptionType=") ?? "Unknown",
                Severity: f.Severity))
            .Where(static g => g.Count() > 1)
            .ToList();

        if (groups.Count == 0)
        {
            return;
        }

        HashSet<MSecurityFinding> toRemove = new(ReferenceEqualityComparer.Instance);
        List<(int InsertIndex, MSecurityFinding Grouped)> replacements = [];

        foreach (IGrouping<(string CrashCategory, string RootExceptionType, MSecuritySeverity Severity), MSecurityFinding> group in groups)
        {
            List<MSecurityFinding> items = [.. group];
            int firstIndex = findings.IndexOf(items[0]);
            foreach (MSecurityFinding item in items)
            {
                toRemove.Add(item);
            }

            MSecurityFinding rep = items[0];
            List<string> affectedMethods = items
                .Select(static f =>
                {
                    if (!string.IsNullOrWhiteSpace(f.LocationMember))
                    {
                        return f.LocationMember;
                    }

                    string ep = f.EndpointId ?? string.Empty;
                    int slash = ep.LastIndexOf('/');
                    return slash >= 0 && slash + 1 < ep.Length ? ep[(slash + 1)..] : ep;
                })
                .Where(static m => !string.IsNullOrWhiteSpace(m))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(static m => m, StringComparer.OrdinalIgnoreCase)
                .ToList();

            List<string> affectedEndpoints = items
                .Select(static f => f.EndpointId)
                .Where(static e => !string.IsNullOrWhiteSpace(e))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(static e => e, StringComparer.OrdinalIgnoreCase)
                .ToList();

            List<string> distinctServices = affectedEndpoints
                .Select(static e =>
                {
                    string path = e.StartsWith("GRPC ", StringComparison.OrdinalIgnoreCase) ? e[5..].Trim() : e.Trim();
                    string[] segs = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
                    return segs.Length >= 2 ? segs[0] : string.Empty;
                })
                .Where(static s => !string.IsNullOrWhiteSpace(s))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            string shortEx = group.Key.RootExceptionType;
            int dotIdx = shortEx.LastIndexOf('.');
            if (dotIdx >= 0 && dotIdx + 1 < shortEx.Length)
            {
                shortEx = shortEx[(dotIdx + 1)..];
            }

            string groupedEndpointId = distinctServices.Count == 1
                ? $"GRPC /{distinctServices[0]}/* [{shortEx}]"
                : $"GRPC /* [{shortEx}]";

            string cause = ExtractEvidenceField(rep.Evidence, "Cause=") ?? "ApplicationUnhandledError";
            string grpcStatus = ExtractEvidenceField(rep.Evidence, "GrpcStatus=") ?? "13";
            string reachability = ExtractEvidenceField(rep.Evidence, "TriggerReachability=") ?? "DirectClientInput";
            string leakedStack = ExtractEvidenceField(rep.Evidence, "LeakedStackTrace=") ?? "False";
            string exposure = ExtractEvidenceField(rep.Evidence, "ExposureAssumption=") ?? "InProcessUnverified_IfInternalGrpcPortExposed";
            string? repHandlerFrame = items
                .Select(static f => ExtractEvidenceField(f.Evidence, "HandlerFrame=") ?? ExtractEvidenceField(f.Evidence, "TopAppFrame="))
                .FirstOrDefault(static frame => !string.IsNullOrWhiteSpace(frame) && !string.Equals(frame, "none", StringComparison.OrdinalIgnoreCase));
            string? repTopAppFrame = items
                .Select(static f => ExtractEvidenceField(f.Evidence, "TopAppFrame="))
                .FirstOrDefault(static frame => !string.IsNullOrWhiteSpace(frame) && !string.Equals(frame, "none", StringComparison.OrdinalIgnoreCase));
            string? repTraceId = items
                .Select(static f => ExtractEvidenceField(f.Evidence, "TraceId="))
                .FirstOrDefault(static t => !string.IsNullOrWhiteSpace(t));
            string? repRootMessage = ExtractEvidenceField(rep.Evidence, "RootExceptionMessage=");

            List<string> evidenceParts =
            [
                $"Cause={cause}",
                $"CrashCategory={group.Key.CrashCategory}",
                $"RootExceptionType={group.Key.RootExceptionType}",
                $"AffectedMethodCount={items.Count.ToString(CultureInfo.InvariantCulture)}",
                $"AffectedMethods=[{string.Join(", ", affectedMethods)}]",
                $"AffectedEndpoints=[{string.Join(", ", affectedEndpoints)}]",
                $"GrpcStatus={grpcStatus}",
                $"TriggerReachability={reachability}",
                $"LeakedStackTrace={leakedStack}"
            ];

            if (!string.IsNullOrWhiteSpace(repRootMessage))
            {
                evidenceParts.Add($"RootExceptionMessage={repRootMessage}");
            }

            if (!string.IsNullOrWhiteSpace(repTopAppFrame))
            {
                evidenceParts.Add($"TopAppFrame={repTopAppFrame}");
            }

            if (!string.IsNullOrWhiteSpace(repHandlerFrame))
            {
                evidenceParts.Add($"HandlerFrame={repHandlerFrame}");
            }

            if (!string.IsNullOrWhiteSpace(repTraceId))
            {
                evidenceParts.Add($"TraceId={repTraceId}");
            }

            evidenceParts.Add($"ExposureAssumption={exposure}");

            MSecurityFinding groupedFinding = new()
            {
                RuleId = MSecurityRuleIds.MSEC310,
                Severity = group.Key.Severity,
                OwaspApiCategory = rep.OwaspApiCategory,
                OwaspTop10Category = rep.OwaspTop10Category,
                CweId = rep.CweId,
                EndpointId = groupedEndpointId,
                LocationType = rep.LocationType,
                LocationMember = "*",
                IsRuntimeFinding = true,
                Message =
                    $"Inbound gRPC methods ({items.Count} affected: {string.Join(", ", affectedMethods.Take(5))}{(affectedMethods.Count > 5 ? ", ..." : string.Empty)}) crashed with {group.Key.CrashCategory} / {group.Key.RootExceptionType} (representative: {rep.EndpointId}).",
                Evidence = string.Join("; ", evidenceParts)
            };

            replacements.Add((firstIndex, groupedFinding));
        }

        findings.RemoveAll(f => toRemove.Contains(f));
        foreach ((int _, MSecurityFinding grouped) in replacements.OrderBy(static r => r.InsertIndex))
        {
            findings.Add(grouped);
        }
    }

    private static string? ExtractEvidenceField(string? evidence, string prefix)
    {
        if (string.IsNullOrWhiteSpace(evidence))
        {
            return null;
        }

        int idx = evidence.IndexOf(prefix, StringComparison.OrdinalIgnoreCase);
        if (idx < 0)
        {
            return null;
        }

        int start = idx + prefix.Length;
        int end = evidence.IndexOf(';', start);
        string val = (end >= 0 ? evidence[start..end] : evidence[start..]).Trim();
        return string.IsNullOrWhiteSpace(val) ? null : val;
    }

    private static void EmitUnauthenticatedGrpcFindings(
        List<MSecurityFinding> findings,
        List<DiscoveredGrpcMethod> allMethods,
        List<UnauthenticatedGrpcMethodHit> unauthenticatedHits,
        bool hasInternalPortPosture,
        string? postureSource,
        string exposureAssumption)
    {
        if (unauthenticatedHits.Count == 0)
        {
            return;
        }

        // Consolidate unauthenticated gRPC methods into ONE Medium finding per gRPC service
        // (both for explicit internal-port configs and unverified in-process TestServer hosts),
        // explicitly separating AnonymousOkRpcs, AnonymousInternalCrashRpcs, and AnonymousOtherHandlerStatusRpcs.
        foreach (IGrouping<string, UnauthenticatedGrpcMethodHit> serviceGroup in unauthenticatedHits
            .GroupBy(static h => h.Method.ServiceName, StringComparer.OrdinalIgnoreCase))
        {
            List<UnauthenticatedGrpcMethodHit> hits = [.. serviceGroup];
            DiscoveredGrpcMethod firstMethod = hits[0].Method;
            string serviceName = firstMethod.ServiceName;
            int totalNonPublicInService = allMethods.Count(m =>
                string.Equals(m.ServiceName, serviceName, StringComparison.OrdinalIgnoreCase)
                && !m.IsPublicOrAllowAnonymous);

            List<string> anonOkRpcs = hits
                .Where(static h => h.Outcome.GrpcStatus == 0)
                .Select(static h => h.Method.MethodName)
                .ToList();
            List<string> anonInternalCrashRpcs = hits
                .Where(static h => h.Outcome.IsUnhandledCrashStatus)
                .Select(static h => h.Method.MethodName)
                .ToList();
            List<string> anonOtherHandlerStatusRpcs = hits
                .Where(static h => h.Outcome.GrpcStatus != 0 && !h.Outcome.IsUnhandledCrashStatus)
                .Select(static h => h.Method.MethodName)
                .ToList();

            bool anyTenantHeaderRoutable = hits.Any(static h => h.TenantHeaderRoutable);
            string? tenantHeaderUsed = hits
                .Select(static h => h.TenantHeaderUsed)
                .FirstOrDefault(static h => !string.IsNullOrWhiteSpace(h));

            string affectedMethodsCsv = string.Join(", ", hits.Select(static h => h.Method.MethodName));
            string anonOkRpcsCsv = string.Join(", ", anonOkRpcs);
            string anonInternalCrashRpcsCsv = string.Join(", ", anonInternalCrashRpcs);
            string anonOtherHandlerStatusRpcsCsv = string.Join(", ", anonOtherHandlerStatusRpcs);
            string statusBreakdownCsv = string.Join(
                ", ",
                hits.GroupBy(static h => h.Outcome.GrpcStatus)
                    .OrderBy(static g => g.Key ?? int.MaxValue)
                    .Select(static g => $"{FormatGrpcStatusName(g.Key)}={g.Count()}"));
            string methodOutcomesCsv = string.Join(
                ", ",
                hits.Select(static h => $"{h.Method.MethodName}({FormatGrpcStatusName(h.Outcome.GrpcStatus)}={h.Outcome.GrpcStatus},http={h.Outcome.HttpStatusCode})"));

            string message = hasInternalPortPosture
                ? $"Internal-port gRPC service '/{serviceName}' allowed unauthenticated calls to reach handler logic on {hits.Count}/{totalNonPublicInService} method(s) ({statusBreakdownCsv}) without [Authorize]/[AllowAnonymous] " +
                  $"(defense-in-depth; relies on network-layer isolation of the internal gRPC port" +
                  (anyTenantHeaderRoutable ? $" and allows caller-selected tenant routing via '{tenantHeaderUsed}'" : string.Empty) +
                  ")."
                : $"Inbound gRPC service '/{serviceName}' allowed unauthenticated calls to reach handler logic on {hits.Count}/{totalNonPublicInService} method(s) ({statusBreakdownCsv}; OK={anonOkRpcs.Count}, InternalCrash={anonInternalCrashRpcs.Count}, OtherHandlerStatus={anonOtherHandlerStatusRpcs.Count}) without [Authorize]/[AllowAnonymous] " +
                  $"(in-process exposure unverified; treat as Critical if this gRPC port is publicly exposed" +
                  (anyTenantHeaderRoutable ? $"; allows caller-selected tenant routing via '{tenantHeaderUsed}'" : string.Empty) +
                  ").";

            string posturePrefix = hasInternalPortPosture
                ? $"InternalPortPosture=True; PostureSource={postureSource ?? "Detected"}; "
                : "InternalPortPosture=False; ";

            findings.Add(new MSecurityFinding
            {
                RuleId = MSecurityRuleIds.MSEC309,
                Severity = MSecuritySeverity.Medium,
                OwaspApiCategory = "API1:2023",
                OwaspTop10Category = "A01:2025",
                CweId = "CWE-306",
                EndpointId = $"GRPC /{serviceName}/*",
                LocationType = firstMethod.ServiceType.FullName,
                LocationMember = "*",
                IsRuntimeFinding = true,
                Message = message,
                Evidence =
                    $"Persona=Anonymous; {posturePrefix}" +
                    $"ExploitationCondition=IfInternalGrpcPortExposed; ExposureAssumption={exposureAssumption}; " +
                    $"ReachedWithoutAuthCount={hits.Count}/{totalNonPublicInService}; " +
                    $"ReachedHandlerCount={hits.Count}/{totalNonPublicInService}; " +
                    $"AnonymousOkCount={anonOkRpcs.Count}; " +
                    $"AnonymousInternalCrashCount={anonInternalCrashRpcs.Count}; " +
                    $"AnonymousOtherHandlerStatusCount={anonOtherHandlerStatusRpcs.Count}; " +
                    $"AnonymousOkRpcs=[{anonOkRpcsCsv}]; " +
                    $"AnonymousInternalCrashRpcs=[{anonInternalCrashRpcsCsv}]; " +
                    $"AnonymousOtherHandlerStatusRpcs=[{anonOtherHandlerStatusRpcsCsv}]; " +
                    $"StatusBreakdown=[{statusBreakdownCsv}]; AffectedCount={hits.Count}/{totalNonPublicInService}; " +
                    $"AffectedMethods=[{affectedMethodsCsv}]; MethodOutcomes=[{methodOutcomesCsv}]; " +
                    $"TenantHeaderRoutable={anyTenantHeaderRoutable}; TenantHeaderUsed={tenantHeaderUsed ?? "none"}"
            });
        }
    }

    private static string BuildMsec310Evidence(
        string? cause,
        string probeLabel,
        string grpcPath,
        GrpcProbeOutcome outcome,
        string triggerReachability,
        bool leakedStackTrace,
        string exposureAssumption,
        int grpcMessageMaxLen,
        string? crashCategory = null)
    {
        StringBuilder sb = new();
        if (!string.IsNullOrWhiteSpace(cause))
        {
            sb.Append("Cause=").Append(cause).Append("; ");
        }

        sb.Append("Probe=").Append(probeLabel)
            .Append("; GrpcPath=").Append(grpcPath)
            .Append("; HttpStatus=").Append(outcome.HttpStatusCode.ToString(CultureInfo.InvariantCulture))
            .Append("; GrpcStatus=").Append(outcome.GrpcStatus?.ToString(CultureInfo.InvariantCulture) ?? "none")
            .Append("; TriggerReachability=").Append(triggerReachability);

        if (!string.IsNullOrWhiteSpace(crashCategory))
        {
            sb.Append("; CrashCategory=").Append(crashCategory);
        }

        sb.Append("; LeakedStackTrace=").Append(leakedStackTrace)
            .Append("; GrpcMessage=").Append(Truncate(ScrubSensitiveText(outcome.GrpcMessage), grpcMessageMaxLen));

        if (!string.IsNullOrWhiteSpace(outcome.RootExceptionType))
        {
            sb.Append("; RootExceptionType=").Append(outcome.RootExceptionType);
            sb.Append("; RootExceptionMessage=").Append(Truncate(SanitizeAndScrubExceptionMessage(outcome.RootExceptionMessage), 240));
            sb.Append("; TopAppFrame=").Append(string.IsNullOrWhiteSpace(outcome.TopAppFrame) ? "none" : outcome.TopAppFrame);
            string? effectiveHandlerFrame = !string.IsNullOrWhiteSpace(outcome.HandlerFrame)
                ? outcome.HandlerFrame
                : outcome.TopAppFrame;
            if (!string.IsNullOrWhiteSpace(effectiveHandlerFrame))
            {
                sb.Append("; HandlerFrame=").Append(effectiveHandlerFrame);
            }
        }

        if (!string.IsNullOrWhiteSpace(outcome.TraceId))
        {
            sb.Append("; TraceId=").Append(outcome.TraceId);
        }

        sb.Append("; ExposureAssumption=").Append(exposureAssumption);
        return sb.ToString();
    }

    private static string FormatGrpcCrashStatusLabel(int? grpcStatus)
    {
        string name = FormatGrpcStatusName(grpcStatus).ToUpperInvariant();
        return grpcStatus.HasValue
            ? $"{name} ({grpcStatus.Value.ToString(CultureInfo.InvariantCulture)})"
            : "NONE";
    }

    internal static bool IsUnknownUnhandledHandlerCrash(
        int? grpcStatus,
        string? grpcMessage,
        bool hasCapturedNonRpcException)
    {
        if (grpcStatus != 2)
        {
            return false;
        }

        if (hasCapturedNonRpcException)
        {
            return true;
        }

        return !string.IsNullOrWhiteSpace(grpcMessage)
            && grpcMessage.Contains(DefaultAspNetGrpcHandlerCrashDetail, StringComparison.OrdinalIgnoreCase);
    }

    internal static string ClassifyCrashCategory(
        GrpcProbeOutcome outcome,
        bool ranWithoutAuthContext,
        bool didNotCrashWithAuthContext = false,
        bool tenantHeaderRoutable = false)
    {
        if (didNotCrashWithAuthContext || tenantHeaderRoutable)
        {
            return "MissingAnonymousCallerContext";
        }

        if (ranWithoutAuthContext && IsMissingAnonymousCallerContextException(outcome))
        {
            return "MissingAnonymousCallerContext";
        }

        return "InputOrHandlerException";
    }

    private static bool IsMissingAnonymousCallerContextException(GrpcProbeOutcome outcome)
    {
        string exType = outcome.RootExceptionType ?? string.Empty;
        if (string.IsNullOrWhiteSpace(exType) || string.Equals(exType, "Unknown", StringComparison.Ordinal))
        {
            return false;
        }

        if (exType.EndsWith("UnauthorizedAccessException", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        bool isContextLookupExceptionType =
            exType.EndsWith("NullReferenceException", StringComparison.OrdinalIgnoreCase)
            || exType.EndsWith("InvalidOperationException", StringComparison.OrdinalIgnoreCase)
            || exType.EndsWith("KeyNotFoundException", StringComparison.OrdinalIgnoreCase)
            || exType.EndsWith("ArgumentNullException", StringComparison.OrdinalIgnoreCase);

        if (!isContextLookupExceptionType)
        {
            return false;
        }

        string framesAndMessage = string.Concat(
            outcome.TopAppFrame ?? string.Empty,
            " ",
            outcome.HandlerFrame ?? string.Empty,
            " ",
            outcome.RootExceptionMessage ?? string.Empty);

        string[] contextAccessorTokens =
        [
            "WorkContext",
            "UserContext",
            "CurrentUser",
            "CallerContext",
            "TenantContext",
            "AmbientContext",
            "AuthContext",
            "SecurityContext",
            "HttpContextAccessor",
            "HttpContext.User",
            "GetHttpContext",
            "ClaimsPrincipal",
            "ClaimTypes",
            "FindFirst",
            "ServerCallContext"
        ];

        foreach (string token in contextAccessorTokens)
        {
            if (framesAndMessage.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        string msg = outcome.RootExceptionMessage ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(msg))
        {
            bool mentionsIdentityOrTenant =
                msg.Contains("UserId", StringComparison.OrdinalIgnoreCase)
                || msg.Contains("UserIdentifier", StringComparison.OrdinalIgnoreCase)
                || msg.Contains("TenantId", StringComparison.OrdinalIgnoreCase)
                || msg.Contains("TenantIdentifier", StringComparison.OrdinalIgnoreCase)
                || msg.Contains("claim", StringComparison.OrdinalIgnoreCase)
                || msg.Contains("principal", StringComparison.OrdinalIgnoreCase)
                || msg.Contains("authorization", StringComparison.OrdinalIgnoreCase)
                || msg.Contains("current user", StringComparison.OrdinalIgnoreCase)
                || msg.Contains("work context", StringComparison.OrdinalIgnoreCase)
                || msg.Contains("caller", StringComparison.OrdinalIgnoreCase);

            bool mentionsMissingOrNull =
                msg.Contains("missing", StringComparison.OrdinalIgnoreCase)
                || msg.Contains("null", StringComparison.OrdinalIgnoreCase)
                || msg.Contains("not found", StringComparison.OrdinalIgnoreCase)
                || msg.Contains("not set", StringComparison.OrdinalIgnoreCase)
                || msg.Contains("required", StringComparison.OrdinalIgnoreCase)
                || msg.Contains("unauthenticated", StringComparison.OrdinalIgnoreCase)
                || msg.Contains("not authenticated", StringComparison.OrdinalIgnoreCase)
                || msg.Contains("header", StringComparison.OrdinalIgnoreCase)
                || msg.Contains("metadata", StringComparison.OrdinalIgnoreCase);

            if (mentionsIdentityOrTenant && mentionsMissingOrNull)
            {
                return true;
            }
        }

        return false;
    }

    private static void ApplyAuthenticatedContextMetadata(
        HttpRequestMessage request,
        SecurityAuthEnvelope ownerEnvelope)
    {
        ownerEnvelope.ApplyTo(request);

        if (!string.IsNullOrWhiteSpace(ownerEnvelope.SubjectUserId)
            && !request.Headers.Contains("UserIdentifier"))
        {
            request.Headers.TryAddWithoutValidation("UserIdentifier", ownerEnvelope.SubjectUserId);
        }
    }

    private static string ClassifyGrpcPhaseOutcome(GrpcProbeOutcome outcome)
    {
        if (outcome.IsAcceptedOk)
        {
            return "Completed";
        }

        if (outcome.IsAuthRejected)
        {
            return "AuthRejected";
        }

        if (outcome.IsInternalOrServerError)
        {
            return "Exception";
        }

        return outcome.GrpcStatus switch
        {
            3 or 5 or 9 or 10 or 11 => "Rejected",
            12 => "Unimplemented",
            14 => "Unavailable",
            _ => FormatGrpcStatusName(outcome.GrpcStatus)
        };
    }

    private static string FormatPhaseDetails(GrpcProbeOutcome outcome)
    {
        string statusName = FormatGrpcStatusName(outcome.GrpcStatus);
        StringBuilder sb = new();
        sb.Append("HttpStatus=").Append(outcome.HttpStatusCode)
            .Append("; GrpcStatus=").Append(statusName)
            .Append('(').Append(outcome.GrpcStatus?.ToString(CultureInfo.InvariantCulture) ?? "none").Append(')');

        if (!string.IsNullOrWhiteSpace(outcome.GrpcMessage))
        {
            sb.Append("; GrpcMessage=").Append(Truncate(ScrubSensitiveText(outcome.GrpcMessage), 160));
        }

        if (!string.IsNullOrWhiteSpace(outcome.RootExceptionType))
        {
            sb.Append("; RootExceptionType=").Append(outcome.RootExceptionType);
            if (!string.IsNullOrWhiteSpace(outcome.RootExceptionMessage))
            {
                sb.Append("; RootExceptionMessage=").Append(Truncate(SanitizeAndScrubExceptionMessage(outcome.RootExceptionMessage), 160));
            }

            if (!string.IsNullOrWhiteSpace(outcome.TopAppFrame))
            {
                sb.Append("; TopAppFrame=").Append(outcome.TopAppFrame);
            }

            if (!string.IsNullOrWhiteSpace(outcome.HandlerFrame))
            {
                sb.Append("; HandlerFrame=").Append(outcome.HandlerFrame);
            }
        }
        else if (!string.IsNullOrWhiteSpace(outcome.ServerException))
        {
            sb.Append("; ").Append(Truncate(ScrubSensitiveText(outcome.ServerException), 200));
        }

        return sb.ToString();
    }

    private static string FormatGrpcExceptionSummary(string phaseName, GrpcProbeOutcome outcome)
    {
        string statusName = FormatGrpcStatusName(outcome.GrpcStatus);
        string statusPart = $"gRPC {statusName}({outcome.GrpcStatus?.ToString(CultureInfo.InvariantCulture) ?? "none"}) / HTTP {outcome.HttpStatusCode}";

        if (!string.IsNullOrWhiteSpace(outcome.RootExceptionType)
            && !string.Equals(outcome.RootExceptionType, "Unknown", StringComparison.Ordinal))
        {
            string scrubbedMsg = Truncate(SanitizeAndScrubExceptionMessage(outcome.RootExceptionMessage), 240);
            string msgPart = !string.IsNullOrWhiteSpace(scrubbedMsg) ? $": {scrubbedMsg}" : string.Empty;
            string framePart = !string.IsNullOrWhiteSpace(outcome.TopAppFrame) ? $" at {outcome.TopAppFrame}" : string.Empty;
            return $"{phaseName}: {statusPart}; {outcome.RootExceptionType}{msgPart}{framePart}";
        }

        if (!string.IsNullOrWhiteSpace(outcome.ServerException))
        {
            return $"{phaseName}: {statusPart}; {Truncate(ScrubSensitiveText(outcome.ServerException), 220)}";
        }

        if (!string.IsNullOrWhiteSpace(outcome.GrpcMessage))
        {
            return $"{phaseName}: {statusPart}: {Truncate(ScrubSensitiveText(outcome.GrpcMessage), 220)}";
        }

        return $"{phaseName}: {statusPart}";
    }

    internal static string FormatGrpcStatusName(int? grpcStatus)
    {
        return grpcStatus switch
        {
            0 => "OK",
            1 => "Cancelled",
            2 => "Unknown",
            3 => "InvalidArgument",
            4 => "DeadlineExceeded",
            5 => "NotFound",
            6 => "AlreadyExists",
            7 => "PermissionDenied",
            8 => "ResourceExhausted",
            9 => "FailedPrecondition",
            10 => "Aborted",
            11 => "OutOfRange",
            12 => "Unimplemented",
            13 => "Internal",
            14 => "Unavailable",
            15 => "DataLoss",
            16 => "Unauthenticated",
            null => "None",
            int other => $"Status{other}"
        };
    }

    internal static (bool HasInternalPortPosture, string? PostureSource) DetectInternalGrpcPortPosture(
        IServiceProvider services,
        ISecurityTestHostContext? hostContext = null)
    {
        IConfiguration? configuration = services.GetService<IConfiguration>();
        if (configuration is not null)
        {
            IConfigurationSection kestrelEndpoints = configuration.GetSection("Kestrel:Endpoints");
            List<(string Name, string Url, int? Port)> httpEndpoints = [];
            List<(string Name, string Url, int? Port)> grpcEndpoints = [];

            foreach (IConfigurationSection endpointSection in kestrelEndpoints.GetChildren())
            {
                string? url = endpointSection["Url"];
                if (string.IsNullOrWhiteSpace(url))
                {
                    continue;
                }

                string name = endpointSection.Key;
                string? protocols = endpointSection["Protocols"];
                int? port = TryParseEndpointPort(url);
                bool isGrpcSection = name.Contains("Grpc", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(protocols?.Trim(), "Http2", StringComparison.OrdinalIgnoreCase);

                if (isGrpcSection)
                {
                    grpcEndpoints.Add((name, url.Trim(), port));
                }
                else
                {
                    httpEndpoints.Add((name, url.Trim(), port));
                }
            }

            foreach ((string name, string url, int? port) in grpcEndpoints)
            {
                bool sharesHttpPort = httpEndpoints.Any(h =>
                    (port.HasValue && h.Port.HasValue && port.Value == h.Port.Value)
                    || string.Equals(h.Url, url, StringComparison.OrdinalIgnoreCase));

                if (!sharesHttpPort)
                {
                    return (true, $"Kestrel:Endpoints:{name}:Url={url}");
                }
            }

            foreach (KeyValuePair<string, string?> kv in configuration.AsEnumerable())
            {
                if (string.IsNullOrWhiteSpace(kv.Key) || string.IsNullOrWhiteSpace(kv.Value))
                {
                    continue;
                }

                if ((kv.Key.Equals("Grpc:InternalPort", StringComparison.OrdinalIgnoreCase)
                     || kv.Key.EndsWith(":Grpc:InternalPort", StringComparison.OrdinalIgnoreCase)
                     || kv.Key.EndsWith(":InternalGrpcPort", StringComparison.OrdinalIgnoreCase))
                    && int.TryParse(kv.Value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int internalPort)
                    && internalPort is >= 1 and <= 65535)
                {
                    return (true, $"{kv.Key}={internalPort}");
                }
            }
        }

        if (hostContext is not null
            && hostContext.Properties.TryGetValue(DiContainerIntegrityAuditor.ServiceDescriptorsPropertyKey, out object? rawDescriptors)
            && rawDescriptors is IEnumerable<ServiceDescriptor> descriptors)
        {
            foreach (ServiceDescriptor descriptor in descriptors)
            {
                string? typeName = descriptor.ImplementationType?.FullName
                    ?? descriptor.ImplementationInstance?.GetType().FullName
                    ?? descriptor.ServiceType.FullName;

                if (!string.IsNullOrWhiteSpace(typeName) && IsInternalGrpcPortMarkerType(typeName))
                {
                    return (true, $"Service={typeName}");
                }
            }
        }

        return (false, null);
    }

    private static bool IsInternalGrpcPortMarkerType(string typeName)
    {
        return typeName.Contains("GrpcInternalPort", StringComparison.OrdinalIgnoreCase)
            || typeName.Contains("InternalGrpc", StringComparison.OrdinalIgnoreCase)
            || (typeName.Contains("InternalPort", StringComparison.OrdinalIgnoreCase)
                && typeName.Contains("Grpc", StringComparison.OrdinalIgnoreCase));
    }

    private static int? TryParseEndpointPort(string url)
    {
        string trimmed = url.Trim().TrimEnd('/');
        int colonIdx = trimmed.LastIndexOf(':');
        if (colonIdx < 0 || colonIdx + 1 >= trimmed.Length)
        {
            return null;
        }

        string portSegment = trimmed[(colonIdx + 1)..];
        int slashIdx = portSegment.IndexOf('/');
        if (slashIdx >= 0)
        {
            portSegment = portSegment[..slashIdx];
        }

        return int.TryParse(portSegment, NumberStyles.Integer, CultureInfo.InvariantCulture, out int port)
            && port is >= 1 and <= 65535
                ? port
                : null;
    }

    private static async Task<(string HeaderName, string HeaderValue)?> TryDiscoverNonAuthTenantRoutingHeaderAsync(
        SecurityScenarioContext context,
        MuonroiSecurityTestOptions options,
        CancellationToken cancellationToken)
    {
        if (context.AuthAdapter is not null
            && context.AuthAdapter.SupportsPersona(SecurityPersonaDescriptor.AuthorizedOwner))
        {
            MApiSecurityEndpointNode placeholderNode = new()
            {
                EndpointId = "GRPC /__tenant_header_probe__",
                Transport = new MApiTransportMetadata
                {
                    HttpMethod = "POST",
                    RouteTemplate = "/__tenant_header_probe__"
                }
            };

            try
            {
                SecurityAuthEnvelope envelope = await context.AuthAdapter
                    .AuthenticateAsync(
                        new SecurityPersonaAuthRequest
                        {
                            Persona = SecurityPersonaDescriptor.AuthorizedOwner,
                            Endpoint = placeholderNode,
                            HostServices = context.HostContext.Services,
                            TenantId = context.TenantAId,
                            HeaderTenantId = context.TenantAId,
                            UserId = context.UserAId,
                            HttpClient = context.Client
                        },
                        cancellationToken)
                    .ConfigureAwait(false);

                if (envelope.IsSupported
                    && !string.IsNullOrWhiteSpace(envelope.TenantHeaderName)
                    && !string.IsNullOrWhiteSpace(envelope.TenantHeaderValue)
                    && !IsAuthCredentialHeader(envelope.TenantHeaderName))
                {
                    return (envelope.TenantHeaderName.Trim(), envelope.TenantHeaderValue.Trim());
                }
            }
            catch (Exception ex)
            {
                NullLogger.Instance.LogDebug(
                    ex,
                    "[GrpcServerSecuritySimulationModule] Tenant routing header discovery via AuthAdapter skipped: {Message}",
                    ex.Message);
            }
        }

        foreach (KeyValuePair<string, string> kv in options.DefaultHeaders)
        {
            if (string.IsNullOrWhiteSpace(kv.Key)
                || string.IsNullOrWhiteSpace(kv.Value)
                || IsAuthCredentialHeader(kv.Key))
            {
                continue;
            }

            if (IsTenantRoutingHeaderName(kv.Key))
            {
                return (kv.Key.Trim(), kv.Value.Trim());
            }
        }

        return null;
    }

    internal static bool IsAuthCredentialHeader(string headerName)
    {
        if (string.IsNullOrWhiteSpace(headerName))
        {
            return true;
        }

        return string.Equals(headerName, "Authorization", StringComparison.OrdinalIgnoreCase)
            || string.Equals(headerName, "Proxy-Authorization", StringComparison.OrdinalIgnoreCase)
            || string.Equals(headerName, "Cookie", StringComparison.OrdinalIgnoreCase)
            || string.Equals(headerName, "X-Api-Key", StringComparison.OrdinalIgnoreCase)
            || string.Equals(headerName, "Api-Key", StringComparison.OrdinalIgnoreCase)
            || headerName.Contains("auth", StringComparison.OrdinalIgnoreCase)
            || headerName.Contains("token", StringComparison.OrdinalIgnoreCase)
            || headerName.Contains("cookie", StringComparison.OrdinalIgnoreCase)
            || headerName.Contains("secret", StringComparison.OrdinalIgnoreCase)
            || headerName.Contains("api-key", StringComparison.OrdinalIgnoreCase)
            || headerName.Contains("apikey", StringComparison.OrdinalIgnoreCase)
            || headerName.Contains("user-id", StringComparison.OrdinalIgnoreCase)
            || headerName.Contains("userid", StringComparison.OrdinalIgnoreCase)
            || headerName.Contains("role", StringComparison.OrdinalIgnoreCase)
            || headerName.StartsWith("X-Dev-", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsTenantRoutingHeaderName(string headerName)
    {
        return headerName.Contains("tenant", StringComparison.OrdinalIgnoreCase)
            || headerName.Contains("site-code", StringComparison.OrdinalIgnoreCase)
            || headerName.Contains("sitecode", StringComparison.OrdinalIgnoreCase)
            || headerName.Contains("org-id", StringComparison.OrdinalIgnoreCase);
    }

    private static void StripAuthAndTenantHeaders(HttpClient client, string? tenantRoutingHeaderName)
    {
        client.DefaultRequestHeaders.Authorization = null;
        _ = client.DefaultRequestHeaders.Remove("Cookie");

        List<string> toRemove = [];
        foreach (KeyValuePair<string, IEnumerable<string>> header in client.DefaultRequestHeaders)
        {
            if (IsAuthCredentialHeader(header.Key)
                || IsTenantRoutingHeaderName(header.Key)
                || (!string.IsNullOrWhiteSpace(tenantRoutingHeaderName)
                    && string.Equals(header.Key, tenantRoutingHeaderName, StringComparison.OrdinalIgnoreCase)))
            {
                toRemove.Add(header.Key);
            }
        }

        foreach (string key in toRemove)
        {
            _ = client.DefaultRequestHeaders.Remove(key);
        }
    }

    private static void CountSqlCommands(
        List<ObservedSqlCommand> commands,
        WriteSinkRunTracker writeSinkTracker,
        string callerKey,
        ref int reads,
        ref int writes,
        out List<WriteSinkPassiveReason> passiveReasons)
    {
        passiveReasons = [];
        foreach (ObservedSqlCommand cmd in commands)
        {
            if (string.Equals(cmd.Operation, "SELECT", StringComparison.OrdinalIgnoreCase))
            {
                reads++;
            }
            else if (ScopedEfSqlAuditListener.IsWriteOperation(cmd.Operation))
            {
                WriteSinkPassiveReason reason = writeSinkTracker.ClassifyWrite(callerKey, cmd);
                if (reason == WriteSinkPassiveReason.None)
                {
                    writes++;
                }
                else
                {
                    passiveReasons.Add(reason);
                }
            }
        }
    }

    private static List<DiscoveredGrpcMethod> DiscoverGrpcMethods(IServiceProvider services)
    {
        List<DiscoveredGrpcMethod> discovered = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);

        IEnumerable<EndpointDataSource> sources = services.GetServices<EndpointDataSource>();
        foreach (EndpointDataSource source in sources)
        {
            foreach (Microsoft.AspNetCore.Http.Endpoint endpoint in source.Endpoints)
            {
                if (endpoint is not RouteEndpoint routeEndpoint)
                {
                    continue;
                }

                object? grpcMetadata = null;
                foreach (object meta in routeEndpoint.Metadata)
                {
                    if (string.Equals(meta.GetType().Name, "GrpcMethodMetadata", StringComparison.Ordinal))
                    {
                        grpcMetadata = meta;
                        break;
                    }
                }

                if (grpcMetadata is null)
                {
                    continue;
                }

                Type? serviceType = grpcMetadata.GetType().GetProperty("ServiceType")?.GetValue(grpcMetadata) as Type;
                object? methodObj = grpcMetadata.GetType().GetProperty("Method")?.GetValue(grpcMetadata);
                if (serviceType is null || methodObj is null)
                {
                    continue;
                }

                Type methodType = methodObj.GetType();
                string? fullName = methodType.GetProperty("FullName")?.GetValue(methodObj) as string;
                string? methodName = methodType.GetProperty("Name")?.GetValue(methodObj) as string;
                string? serviceName = methodType.GetProperty("ServiceName")?.GetValue(methodObj) as string;
                object? rpcTypeObj = methodType.GetProperty("Type")?.GetValue(methodObj);
                string rpcTypeName = rpcTypeObj?.ToString() ?? "Unary";

                if (string.IsNullOrWhiteSpace(fullName) || string.IsNullOrWhiteSpace(methodName))
                {
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(serviceName) && IsInfrastructureGrpcService(serviceName))
                {
                    continue;
                }

                if (!seen.Add(fullName))
                {
                    continue;
                }

                Type? requestType = null;
                if (methodType.IsGenericType)
                {
                    Type[] genericArgs = methodType.GetGenericArguments();
                    if (genericArgs.Length >= 1)
                    {
                        requestType = genericArgs[0];
                    }
                }

                MethodInfo? handlerMethod = serviceType.GetMethod(
                    methodName,
                    BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);

                bool hasAllowAnonymous = routeEndpoint.Metadata.GetMetadata<IAllowAnonymous>() is not null
                    || routeEndpoint.Metadata.GetMetadata<MPublicEndpointAttribute>() is not null
                    || serviceType.GetCustomAttribute<MPublicEndpointAttribute>() is not null
                    || handlerMethod?.GetCustomAttribute<MPublicEndpointAttribute>() is not null;

                bool hasAuthorize = routeEndpoint.Metadata.GetOrderedMetadata<IAuthorizeData>().Count > 0;

                discovered.Add(new DiscoveredGrpcMethod(
                    FullName: fullName.StartsWith('/') ? fullName : "/" + fullName,
                    ServiceName: serviceName ?? serviceType.Name,
                    MethodName: methodName,
                    RpcType: rpcTypeName,
                    ServiceType: serviceType,
                    HandlerMethod: handlerMethod,
                    RequestType: requestType,
                    IsPublicOrAllowAnonymous: hasAllowAnonymous,
                    HasAuthorizeMetadata: hasAuthorize));
            }
        }

        return discovered;
    }

    private static bool IsInfrastructureGrpcService(string serviceName)
    {
        foreach (string prefix in InfrastructureServicePrefixes)
        {
            if (serviceName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static async Task<SecurityAuthEnvelope?> TryAuthenticateOwnerAsync(
        SecurityScenarioContext context,
        DiscoveredGrpcMethod method,
        CancellationToken cancellationToken)
    {
        if (context.AuthAdapter is null || !context.AuthAdapter.SupportsPersona(SecurityPersonaDescriptor.AuthorizedOwner))
        {
            return null;
        }

        MApiSecurityEndpointNode syntheticNode = new()
        {
            EndpointId = $"GRPC {method.FullName}",
            Transport = new MApiTransportMetadata
            {
                HttpMethod = "POST",
                RouteTemplate = method.FullName
            }
        };

        try
        {
            return await context.AuthAdapter
                .AuthenticateAsync(
                    new SecurityPersonaAuthRequest
                    {
                        Persona = SecurityPersonaDescriptor.AuthorizedOwner,
                        Endpoint = syntheticNode,
                        HostServices = context.HostContext.Services,
                        TenantId = context.TenantAId,
                        HeaderTenantId = context.TenantAId,
                        UserId = context.UserAId,
                        HttpClient = context.Client
                    },
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            NullLogger.Instance.LogDebug(
                ex,
                "[GrpcServerSecuritySimulationModule] Owner authentication skipped for '{Method}': {Message}",
                method.FullName,
                ex.Message);
            return null;
        }
    }

    private static List<(string Label, byte[] Frame)> BuildFuzzFrames(DiscoveredGrpcMethod method)
    {
        List<(string Label, byte[] Frame)> frames =
        [
            ("EmptyDefaultProtobuf", EmptyGrpcFrame),
            ("TaintAndBoundaryProtobuf", BuildSerializedProtobufFrame(method.RequestType, ProtobufMutationKind.HostileTaintAndNegative, ilStringSeed: null, ilNumericSeed: null)),
            ("OversizedBoundaryProtobuf", BuildSerializedProtobufFrame(method.RequestType, ProtobufMutationKind.OversizedAndMaxNumeric, ilStringSeed: null, ilNumericSeed: null))
        ];

        // Extract IL branch constants from the gRPC service handler method
        if (method.HandlerMethod is not null)
        {
            try
            {
                EndpointBranchSeedCorpus seeds = new IlBranchSeedExtractor()
                    .ExtractFromMethod(method.HandlerMethod, method.FullName);
                string? firstString = seeds.StringSeeds.FirstOrDefault(static s => !string.IsNullOrWhiteSpace(s));
                long? firstNumeric = seeds.NumericSeeds.Count > 0 ? seeds.NumericSeeds[0] : null;
                if (firstString is not null || firstNumeric.HasValue)
                {
                    frames.Add((
                        "IlBranchSeededProtobuf",
                        BuildSerializedProtobufFrame(method.RequestType, ProtobufMutationKind.IlBranchSeeded, firstString, firstNumeric)));
                }
            }
            catch (Exception ex)
            {
                NullLogger.Instance.LogDebug(
                    ex,
                    "[GrpcServerSecuritySimulationModule] IL seed extraction skipped for '{Method}': {Message}",
                    method.FullName,
                    ex.Message);
            }
        }

        frames.Add(("MalformedWireFrame", MalformedGrpcFrame));
        return frames;
    }

    private static byte[] BuildSerializedProtobufFrame(
        Type? requestType,
        ProtobufMutationKind kind,
        string? ilStringSeed,
        long? ilNumericSeed)
    {
        if (requestType is null)
        {
            return EmptyGrpcFrame;
        }

        try
        {
            object? instance = Activator.CreateInstance(requestType);
            if (instance is null)
            {
                return EmptyGrpcFrame;
            }

            PopulateProtobufProperties(instance, kind, ilStringSeed, ilNumericSeed, depth: 0);
            byte[]? rawBytes = TrySerializeProtobufMessage(instance);
            return rawBytes is null ? EmptyGrpcFrame : WrapGrpcLengthPrefixedFrame(rawBytes);
        }
        catch (Exception ex)
        {
            NullLogger.Instance.LogDebug(
                ex,
                "[GrpcServerSecuritySimulationModule] Could not synthesize Protobuf message '{Type}': {Message}",
                requestType.FullName,
                ex.Message);
            return EmptyGrpcFrame;
        }
    }

    private static void PopulateProtobufProperties(
        object instance,
        ProtobufMutationKind kind,
        string? ilStringSeed,
        long? ilNumericSeed,
        int depth)
    {
        if (depth > 2)
        {
            return;
        }

        foreach (PropertyInfo prop in instance.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (!prop.CanWrite || prop.GetIndexParameters().Length > 0)
            {
                continue;
            }

            if (string.Equals(prop.Name, "Descriptor", StringComparison.Ordinal)
                || string.Equals(prop.Name, "Parser", StringComparison.Ordinal))
            {
                continue;
            }

            Type propType = prop.PropertyType;
            try
            {
                if (propType == typeof(string))
                {
                    string val = kind switch
                    {
                        ProtobufMutationKind.ValidSample => prop.Name.Contains("Id", StringComparison.OrdinalIgnoreCase)
                            ? Guid.NewGuid().ToString("D")
                            : "probe-sample",
                        ProtobufMutationKind.HostileTaintAndNegative => GrpcTaintCanary,
                        ProtobufMutationKind.OversizedAndMaxNumeric => new string('A', 4096),
                        ProtobufMutationKind.IlBranchSeeded => ilStringSeed ?? "probe-sample",
                        _ => string.Empty
                    };
                    prop.SetValue(instance, val);
                }
                else if (propType == typeof(int))
                {
                    int val = kind switch
                    {
                        ProtobufMutationKind.ValidSample => 1,
                        ProtobufMutationKind.HostileTaintAndNegative => -2,
                        ProtobufMutationKind.OversizedAndMaxNumeric => int.MaxValue,
                        ProtobufMutationKind.IlBranchSeeded => (int)Math.Clamp(ilNumericSeed ?? -1, int.MinValue, int.MaxValue),
                        _ => 0
                    };
                    prop.SetValue(instance, val);
                }
                else if (propType == typeof(long))
                {
                    long val = kind switch
                    {
                        ProtobufMutationKind.ValidSample => 1L,
                        ProtobufMutationKind.HostileTaintAndNegative => -2L,
                        ProtobufMutationKind.OversizedAndMaxNumeric => long.MaxValue,
                        ProtobufMutationKind.IlBranchSeeded => ilNumericSeed ?? -1L,
                        _ => 0L
                    };
                    prop.SetValue(instance, val);
                }
                else if (propType == typeof(uint))
                {
                    prop.SetValue(instance, kind == ProtobufMutationKind.OversizedAndMaxNumeric ? uint.MaxValue : 1U);
                }
                else if (propType == typeof(ulong))
                {
                    prop.SetValue(instance, kind == ProtobufMutationKind.OversizedAndMaxNumeric ? ulong.MaxValue : 1UL);
                }
                else if (propType == typeof(bool))
                {
                    prop.SetValue(instance, true);
                }
                else if (propType == typeof(double))
                {
                    prop.SetValue(instance, kind == ProtobufMutationKind.HostileTaintAndNegative ? -1.5 : 1.0);
                }
                else if (propType == typeof(float))
                {
                    prop.SetValue(instance, kind == ProtobufMutationKind.HostileTaintAndNegative ? -1.5f : 1.0f);
                }
                else if (propType.IsEnum)
                {
                    Array values = Enum.GetValues(propType);
                    if (values.Length > 0)
                    {
                        prop.SetValue(instance, values.GetValue(values.Length > 1 ? 1 : 0));
                    }
                }
                else if (string.Equals(propType.FullName, "Google.Protobuf.ByteString", StringComparison.Ordinal))
                {
                    MethodInfo? copyUtf8 = propType.GetMethod("CopyFromUtf8", BindingFlags.Public | BindingFlags.Static, [typeof(string)]);
                    if (copyUtf8 is not null)
                    {
                        string text = kind == ProtobufMutationKind.HostileTaintAndNegative ? GrpcTaintCanary : "probe";
                        object? byteStr = copyUtf8.Invoke(null, [text]);
                        if (byteStr is not null)
                        {
                            prop.SetValue(instance, byteStr);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                NullLogger.Instance.LogDebug(
                    ex,
                    "[GrpcServerSecuritySimulationModule] Skipped property '{Prop}' on '{Type}': {Message}",
                    prop.Name,
                    instance.GetType().Name,
                    ex.Message);
            }
        }
    }

    private static byte[]? TrySerializeProtobufMessage(object message)
    {
        Type messageType = message.GetType();
        Type? iMessageInterface = messageType.GetInterface("Google.Protobuf.IMessage");
        if (iMessageInterface is null)
        {
            return null;
        }

        Type? extensionsType = iMessageInterface.Assembly.GetType("Google.Protobuf.MessageExtensions");
        MethodInfo? toByteArray = extensionsType?.GetMethod(
            "ToByteArray",
            BindingFlags.Public | BindingFlags.Static,
            [iMessageInterface]);

        if (toByteArray is not null)
        {
            return toByteArray.Invoke(null, [message]) as byte[];
        }

        return null;
    }

    private static byte[] WrapGrpcLengthPrefixedFrame(byte[] payload)
    {
        byte[] frame = new byte[5 + payload.Length];
        frame[0] = 0x00;
        int len = payload.Length;
        frame[1] = (byte)((len >> 24) & 0xFF);
        frame[2] = (byte)((len >> 16) & 0xFF);
        frame[3] = (byte)((len >> 8) & 0xFF);
        frame[4] = (byte)(len & 0xFF);
        Buffer.BlockCopy(payload, 0, frame, 5, payload.Length);
        return frame;
    }

    private static async Task<GrpcProbeOutcome> SendGrpcProbeAsync(
        HttpClient client,
        string grpcPath,
        byte[] frame,
        Action<HttpRequestMessage>? applyHeaders,
        ISecurityTestHostContext hostContext,
        Assembly? targetServiceAssembly,
        string? targetServiceTypeFullName,
        CancellationToken cancellationToken)
    {
        int outboundBefore = ScopedEfSqlAuditListener.GetOutboundHttpSnapshotCount(hostContext);
        string probeId = MiddlewareLifecycleProbe.CreateProbeId();

        using HttpRequestMessage request = new(HttpMethod.Post, grpcPath)
        {
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            Content = new ByteArrayContent(frame)
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/grpc");
        request.Headers.TryAddWithoutValidation("TE", "trailers");
        request.Headers.TryAddWithoutValidation(MiddlewareLifecycleProbe.ProbeIdHeaderName, probeId);
        applyHeaders?.Invoke(request);

        using GrpcRootExceptionCaptureStore.CaptureScope interceptorScope = GrpcRootExceptionCaptureStore.BeginScope(probeId, grpcPath);
        using GrpcProbeFirstChanceScope firstChanceScope = new(probeId, targetServiceAssembly, targetServiceTypeFullName);

        try
        {
            using HttpResponseMessage response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
            string body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            int outboundAfter = ScopedEfSqlAuditListener.GetOutboundHttpSnapshotCount(hostContext);

            int httpStatus = (int)response.StatusCode;
            int? grpcStatus = TryReadGrpcStatus(response);
            string grpcMessage = TryReadGrpcMessage(response);

            bool isAcceptedOk = response.StatusCode == HttpStatusCode.OK
                && grpcStatus == 0;

            bool isAuthRejected = grpcStatus is 16 or 7
                || (grpcStatus is null && httpStatus is 401 or 403);

            bool isCandidateCrash = grpcStatus is 13 or 2 || httpStatus >= 500;
            string? rawServerException = isCandidateCrash
                ? MiddlewareLifecycleProbe.TryFindProbeException(hostContext, probeId)
                : null;

            CapturedRootException? realCapturedRoot = null;
            if (isCandidateCrash)
            {
                Exception? interceptorException = interceptorScope.TryGetCapturedException();
                realCapturedRoot = (interceptorException is not null
                        ? CaptureFromException(interceptorException, targetServiceAssembly, targetServiceTypeFullName)
                        : null)
                    ?? firstChanceScope.TryGetBestRootException()
                    ?? TryParseServerExceptionFallback(rawServerException);
            }

            bool isUnknownUnhandledCrash = IsUnknownUnhandledHandlerCrash(
                grpcStatus,
                grpcMessage,
                hasCapturedNonRpcException: realCapturedRoot is not null);
            bool isInternalOrServerError = grpcStatus == 13 || isUnknownUnhandledCrash || httpStatus >= 500;
            bool reachedHandler = grpcStatus.HasValue
                && grpcStatus.Value is not (16 or 7 or 12 or 13)
                && !isUnknownUnhandledCrash;

            string? serverException = isInternalOrServerError ? rawServerException : null;
            CapturedRootException? capturedRoot = isInternalOrServerError
                ? (realCapturedRoot ?? UnknownCapturedRootException)
                : null;

            return new GrpcProbeOutcome(
                HttpStatusCode: httpStatus,
                GrpcStatus: grpcStatus,
                GrpcMessage: grpcMessage,
                BodySnippet: Truncate(body, 240),
                IsAcceptedOk: isAcceptedOk,
                IsAuthRejected: isAuthRejected,
                ReachedHandler: reachedHandler,
                TriggeredDownstreamHttpInSandbox: outboundAfter > outboundBefore,
                ServerException: serverException,
                RootExceptionType: capturedRoot?.RootExceptionType,
                RootExceptionMessage: capturedRoot?.RootExceptionMessage,
                TopAppFrame: capturedRoot?.TopAppFrame,
                HandlerFrame: capturedRoot?.HandlerFrame,
                IsUnknownUnhandledCrash: isUnknownUnhandledCrash,
                TraceId: probeId);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            NullLogger.Instance.LogDebug(
                ex,
                "[GrpcServerSecuritySimulationModule] Transport exception probing gRPC path '{Path}': {Message}",
                grpcPath,
                ex.Message);
            int outboundAfter = ScopedEfSqlAuditListener.GetOutboundHttpSnapshotCount(hostContext);
            string? serverException = MiddlewareLifecycleProbe.TryFindProbeException(hostContext, probeId);
            Exception? interceptorException = interceptorScope.TryGetCapturedException();
            CapturedRootException capturedRoot = (interceptorException is not null
                    ? CaptureFromException(interceptorException, targetServiceAssembly, targetServiceTypeFullName)
                    : null)
                ?? firstChanceScope.TryGetBestRootException()
                ?? CaptureFromException(ex, targetServiceAssembly, targetServiceTypeFullName)
                ?? TryParseServerExceptionFallback(serverException)
                ?? UnknownCapturedRootException;

            return new GrpcProbeOutcome(
                HttpStatusCode: 500,
                GrpcStatus: 13,
                GrpcMessage: $"{ex.GetType().FullName}: {ex.Message}",
                BodySnippet: string.Empty,
                IsAcceptedOk: false,
                IsAuthRejected: false,
                ReachedHandler: false,
                TriggeredDownstreamHttpInSandbox: outboundAfter > outboundBefore,
                ServerException: serverException,
                RootExceptionType: capturedRoot.RootExceptionType,
                RootExceptionMessage: capturedRoot.RootExceptionMessage,
                TopAppFrame: capturedRoot.TopAppFrame,
                HandlerFrame: capturedRoot.HandlerFrame);
        }
    }

    private static int? TryReadGrpcStatus(HttpResponseMessage response)
    {
        if (response.TrailingHeaders.TryGetValues("grpc-status", out IEnumerable<string>? trailing)
            && int.TryParse(trailing.FirstOrDefault(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int tStatus))
        {
            return tStatus;
        }

        if (response.Headers.TryGetValues("grpc-status", out IEnumerable<string>? header)
            && int.TryParse(header.FirstOrDefault(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int hStatus))
        {
            return hStatus;
        }

        return null;
    }

    private static string TryReadGrpcMessage(HttpResponseMessage response)
    {
        string? raw = null;
        if (response.TrailingHeaders.TryGetValues("grpc-message", out IEnumerable<string>? trailing))
        {
            raw = trailing.FirstOrDefault();
        }
        else if (response.Headers.TryGetValues("grpc-message", out IEnumerable<string>? header))
        {
            raw = header.FirstOrDefault();
        }

        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        try
        {
            return Uri.UnescapeDataString(raw);
        }
        catch (UriFormatException ex)
        {
            NullLogger.Instance.LogDebug(
                ex,
                "[GrpcServerSecuritySimulationModule] Could not URI-unescape grpc-message header: {Message}",
                ex.Message);
            return raw;
        }
    }

    private static bool ContainsStackTraceLeak(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        foreach (string marker in StackTraceLeakMarkers)
        {
            if (text.Contains(marker, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    internal static string ScrubSensitiveText(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        string singleLine = value.Replace('\r', ' ').Replace('\n', ' ').Trim();
        string scrubbed = JwtTokenRegex.Replace(singleLine, "[REDACTED_JWT]");
        scrubbed = BearerOrBasicTokenRegex.Replace(scrubbed, "$1 [REDACTED]");
        scrubbed = SensitiveKeyValueRegex.Replace(scrubbed, "$1$2[REDACTED]");
        return scrubbed;
    }

    private static string SanitizeAndScrubExceptionMessage(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        return ScrubSensitiveText(value).Replace(';', ',');
    }

    private static string Truncate(string? value, int maxLen)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        if (value.Length <= maxLen)
        {
            return value;
        }

        return maxLen > 3 ? value[..(maxLen - 3)] + "..." : value[..maxLen];
    }

    private static readonly CapturedRootException UnknownCapturedRootException = new(
        RootExceptionType: "Unknown",
        RootExceptionMessage: string.Empty,
        TopAppFrame: null);

    private static bool IsGrpcWrapperException(Exception ex) =>
        GrpcRootExceptionCaptureStore.IsGrpcWrapperException(ex);

    private static Exception? UnwrapDeepestNonWrapperException(Exception ex) =>
        GrpcRootExceptionCaptureStore.UnwrapDeepestNonWrapperException(ex);

    internal static CapturedRootException? CaptureFromException(
        Exception ex,
        Assembly? targetServiceAssembly = null,
        string? targetServiceTypeFullName = null)
    {
        Exception? root = UnwrapDeepestNonWrapperException(ex);
        if (root is null)
        {
            return null;
        }

        (string? topAppFrame, string? handlerFrame) = TryExtractFramesFromStackTrace(
            new StackTrace(root, fNeedFileInfo: true),
            targetServiceAssembly,
            targetServiceTypeFullName);

        if (!ReferenceEquals(root, ex) && (topAppFrame is null || handlerFrame is null))
        {
            (string? outerTop, string? outerHandler) = TryExtractFramesFromStackTrace(
                new StackTrace(ex, fNeedFileInfo: true),
                targetServiceAssembly,
                targetServiceTypeFullName);
            topAppFrame ??= outerTop;
            handlerFrame ??= outerHandler;
        }

        return new CapturedRootException(
            RootExceptionType: root.GetType().FullName ?? root.GetType().Name,
            RootExceptionMessage: Truncate(SanitizeAndScrubExceptionMessage(root.Message), 240),
            TopAppFrame: topAppFrame,
            HandlerFrame: handlerFrame);
    }

    private static CapturedRootException? TryParseServerExceptionFallback(string? serverException)
    {
        if (string.IsNullOrWhiteSpace(serverException))
        {
            return null;
        }

        string payload = serverException.Trim();

        // MiddlewareLifecycleProbe.TryFindProbeException formats entries as
        // "TraceId=<id>" or "TraceId=<id>; ServerException=<Type>: <Message>".
        const string ServerExceptionPrefix = "ServerException=";
        int serverExIdx = payload.IndexOf(ServerExceptionPrefix, StringComparison.OrdinalIgnoreCase);
        if (serverExIdx >= 0)
        {
            payload = payload[(serverExIdx + ServerExceptionPrefix.Length)..].Trim();
            int nextSepIdx = payload.IndexOf("; ", StringComparison.Ordinal);
            if (nextSepIdx >= 0)
            {
                payload = payload[..nextSepIdx].Trim();
            }
        }
        else if (payload.StartsWith("TraceId=", StringComparison.OrdinalIgnoreCase))
        {
            // Only a TraceId was recorded with no captured server exception.
            return null;
        }

        if (string.IsNullOrWhiteSpace(payload))
        {
            return null;
        }

        string exType;
        string exMsg;
        int colonIdx = payload.IndexOf(": ", StringComparison.Ordinal);
        if (colonIdx > 0)
        {
            exType = payload[..colonIdx].Trim();
            exMsg = payload[(colonIdx + 2)..].Trim();
        }
        else
        {
            exType = payload.Trim();
            exMsg = string.Empty;
        }

        if (string.IsNullOrWhiteSpace(exType)
            || exType.Contains('=', StringComparison.Ordinal)
            || string.Equals(exType, "Grpc.Core.RpcException", StringComparison.Ordinal)
            || exType.EndsWith(".RpcException", StringComparison.Ordinal)
            || string.Equals(exType, "RpcException", StringComparison.Ordinal))
        {
            return null;
        }

        return new CapturedRootException(
            RootExceptionType: exType,
            RootExceptionMessage: Truncate(SanitizeAndScrubExceptionMessage(exMsg), 240),
            TopAppFrame: null);
    }

    private static (string? TopAppFrame, string? HandlerFrame) TryExtractFramesFromStackTrace(
        StackTrace? stackTrace,
        Assembly? targetServiceAssembly = null,
        string? targetServiceTypeFullName = null)
    {
        if (stackTrace is null)
        {
            return (null, null);
        }

        StackFrame[]? frames = stackTrace.GetFrames();
        if (frames is null || frames.Length == 0)
        {
            return (null, null);
        }

        string? topAppFrame = null;
        string? firstTargetServiceTypeFrame = null;
        string? firstTargetAssemblyFrame = null;
        bool hasTargetServiceFilter = targetServiceAssembly is not null || !string.IsNullOrWhiteSpace(targetServiceTypeFullName);

        foreach (StackFrame frame in frames)
        {
            if (!TryNormalizeStackFrame(frame, out string typeFullName, out string displayMethodName, out Type? effectiveType))
            {
                continue;
            }

            if (IsExcludedStackFrameNamespace(typeFullName, displayMethodName))
            {
                continue;
            }

            string formattedFrame = FormatNormalizedStackFrame(typeFullName, displayMethodName, frame);
            topAppFrame ??= formattedFrame;

            if (hasTargetServiceFilter)
            {
                if (firstTargetServiceTypeFrame is null
                    && !string.IsNullOrWhiteSpace(targetServiceTypeFullName)
                    && string.Equals(typeFullName, targetServiceTypeFullName, StringComparison.Ordinal))
                {
                    firstTargetServiceTypeFrame = formattedFrame;
                }

                if (firstTargetAssemblyFrame is null
                    && targetServiceAssembly is not null
                    && effectiveType is not null
                    && effectiveType.Assembly == targetServiceAssembly)
                {
                    firstTargetAssemblyFrame = formattedFrame;
                }
            }

            if (topAppFrame is not null
                && (!hasTargetServiceFilter
                    || firstTargetServiceTypeFrame is not null
                    || (string.IsNullOrWhiteSpace(targetServiceTypeFullName) && firstTargetAssemblyFrame is not null)))
            {
                break;
            }
        }

        string? handlerFrame = firstTargetServiceTypeFrame ?? firstTargetAssemblyFrame;
        return (topAppFrame, handlerFrame);
    }

    private static string FormatNormalizedStackFrame(string typeFullName, string displayMethodName, StackFrame frame)
    {
        string formattedType = typeFullName.Replace('+', '.');
        string? filePath = frame.GetFileName();
        int lineNumber = frame.GetFileLineNumber();
        if (!string.IsNullOrWhiteSpace(filePath) && lineNumber > 0)
        {
            string fileName = Path.GetFileName(filePath);
            if (!string.IsNullOrWhiteSpace(fileName))
            {
                return $"{formattedType}.{displayMethodName} ({fileName}:{lineNumber})";
            }
        }

        return $"{formattedType}.{displayMethodName}";
    }

    private static bool TryNormalizeStackFrame(
        StackFrame frame,
        out string typeFullName,
        out string displayMethodName,
        out Type? effectiveDeclaringType)
    {
        typeFullName = string.Empty;
        displayMethodName = string.Empty;
        effectiveDeclaringType = null;

        MethodBase? method = frame.GetMethod();
        if (method is null)
        {
            return false;
        }

        Type? declaringType = method.DeclaringType;
        if (declaringType is null)
        {
            return false;
        }

        displayMethodName = method.Name;
        Type effectiveType = declaringType;

        if (effectiveType.Name.StartsWith('<') && effectiveType.DeclaringType is { } outerType)
        {
            int endAngle = effectiveType.Name.IndexOf('>');
            if (endAngle > 1)
            {
                displayMethodName = effectiveType.Name[1..endAngle];
            }

            effectiveType = outerType;
        }
        else if (displayMethodName.StartsWith('<'))
        {
            int endAngle = displayMethodName.IndexOf('>');
            if (endAngle > 1)
            {
                displayMethodName = displayMethodName[1..endAngle];
            }
        }

        while (effectiveType.Name.StartsWith("<>", StringComparison.Ordinal) && effectiveType.DeclaringType is { } parentType)
        {
            effectiveType = parentType;
        }

        effectiveDeclaringType = effectiveType;
        typeFullName = effectiveType.FullName ?? effectiveType.Name;
        return !string.IsNullOrWhiteSpace(typeFullName);
    }

    private static bool IsExcludedStackFrameNamespace(string typeFullName, string? methodName = null)
    {
        if (string.IsNullOrWhiteSpace(typeFullName))
        {
            return true;
        }

        // Always exclude logging, telemetry, masking, serializer, and gRPC interceptor infrastructure frames
        // even inside test fixtures so TopAppFrame lands directly on the application service/handler method.
        if (IsLoggingOrMaskingInfrastructureFrame(typeFullName, methodName)
            || IsInterceptorInfrastructureType(typeFullName)
            || IsSerializerLibraryNamespace(typeFullName))
        {
            return true;
        }

        // Preserve test fixture frames inside Muonroi.SecurityTesting.Tests.* while excluding library internals.
        if (typeFullName.StartsWith("Muonroi.SecurityTesting.Tests.", StringComparison.Ordinal)
            || typeFullName.StartsWith("Muonroi.SecurityTesting.Enterprise.Tests.", StringComparison.Ordinal))
        {
            return false;
        }

        return typeFullName.StartsWith("System.", StringComparison.Ordinal)
            || typeFullName.StartsWith("Microsoft.", StringComparison.Ordinal)
            || typeFullName.StartsWith("Grpc.", StringComparison.Ordinal)
            || typeFullName.StartsWith("Calzolari.", StringComparison.Ordinal)
            || typeFullName.StartsWith("Muonroi.SecurityTesting.", StringComparison.Ordinal)
            || typeFullName.StartsWith("Xunit.", StringComparison.Ordinal)
            || typeFullName.StartsWith("Internal.", StringComparison.Ordinal);
    }

    private static bool IsLoggingOrMaskingInfrastructureFrame(string typeFullName, string? methodName)
    {
        string simpleTypeName = ExtractSimpleTypeName(typeFullName);

        if (typeFullName.Contains(".Logging.", StringComparison.OrdinalIgnoreCase)
            || typeFullName.EndsWith(".Logging", StringComparison.OrdinalIgnoreCase)
            || typeFullName.Contains(".Telemetry.", StringComparison.OrdinalIgnoreCase)
            || typeFullName.Contains(".Observability.", StringComparison.OrdinalIgnoreCase)
            || typeFullName.StartsWith("Serilog.", StringComparison.Ordinal)
            || typeFullName.StartsWith("NLog.", StringComparison.Ordinal)
            || typeFullName.StartsWith("log4net.", StringComparison.OrdinalIgnoreCase)
            || typeFullName.StartsWith("OpenTelemetry.", StringComparison.Ordinal)
            || typeFullName.StartsWith("Sentry.", StringComparison.Ordinal)
            || typeFullName.StartsWith("Datadog.", StringComparison.Ordinal)
            || simpleTypeName.EndsWith("LogWriter", StringComparison.OrdinalIgnoreCase)
            || simpleTypeName.EndsWith("LogArgumentResolver", StringComparison.OrdinalIgnoreCase)
            || simpleTypeName.EndsWith("LogMasker", StringComparison.OrdinalIgnoreCase)
            || simpleTypeName.EndsWith("LogFormatter", StringComparison.OrdinalIgnoreCase)
            || simpleTypeName.EndsWith("LogEnricher", StringComparison.OrdinalIgnoreCase)
            || simpleTypeName.EndsWith("DataMasker", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(methodName)
            && (methodName.Contains("MaskJwt", StringComparison.OrdinalIgnoreCase)
                || methodName.Contains("MaskSecret", StringComparison.OrdinalIgnoreCase)
                || methodName.Contains("MaskSensitive", StringComparison.OrdinalIgnoreCase)
                || methodName.Contains("LogException", StringComparison.OrdinalIgnoreCase)
                || methodName.Contains("WriteLog", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return false;
    }

    private static bool IsInterceptorInfrastructureType(string typeFullName)
    {
        string simpleTypeName = ExtractSimpleTypeName(typeFullName);
        return simpleTypeName.EndsWith("Interceptor", StringComparison.Ordinal)
            || simpleTypeName.StartsWith("GrpcRootExceptionCaptureInterceptor", StringComparison.Ordinal);
    }

    private static bool IsSerializerLibraryNamespace(string typeFullName)
    {
        return typeFullName.StartsWith("Newtonsoft.Json.", StringComparison.Ordinal)
            || typeFullName.StartsWith("System.Text.Json.", StringComparison.Ordinal);
    }

    private static bool IsJsonSerializationException(Exception ex)
    {
        Type exType = ex.GetType();
        string fullName = exType.FullName ?? exType.Name;
        return ex is JsonException
            || string.Equals(fullName, "Newtonsoft.Json.JsonReaderException", StringComparison.Ordinal)
            || string.Equals(fullName, "Newtonsoft.Json.JsonSerializationException", StringComparison.Ordinal)
            || string.Equals(fullName, "Newtonsoft.Json.JsonException", StringComparison.Ordinal)
            || exType.Name.EndsWith("JsonReaderException", StringComparison.Ordinal)
            || exType.Name.EndsWith("JsonException", StringComparison.Ordinal);
    }

    private static bool IsLoggingOrMaskingNoiseException(Exception root, StackTrace? throwSiteTrace)
    {
        if (throwSiteTrace is null)
        {
            return false;
        }

        StackFrame[]? frames = throwSiteTrace.GetFrames();
        if (frames is null || frames.Length == 0)
        {
            return false;
        }

        bool isJsonEx = IsJsonSerializationException(root);
        bool sawAppFrame = false;
        int inspected = 0;

        foreach (StackFrame frame in frames)
        {
            if (inspected++ >= 32)
            {
                break;
            }

            if (!TryNormalizeStackFrame(frame, out string typeFullName, out string displayMethodName, out _))
            {
                continue;
            }

            // Skip observer / first-chance plumbing frames
            if (typeFullName.StartsWith("Muonroi.SecurityTesting.", StringComparison.Ordinal)
                && !typeFullName.StartsWith("Muonroi.SecurityTesting.Tests.", StringComparison.Ordinal)
                && !typeFullName.StartsWith("Muonroi.SecurityTesting.Enterprise.Tests.", StringComparison.Ordinal))
            {
                continue;
            }

            if (IsLoggingOrMaskingInfrastructureFrame(typeFullName, displayMethodName))
            {
                return true;
            }

            if (!IsExcludedStackFrameNamespace(typeFullName, displayMethodName))
            {
                // Reached a genuine application handler frame directly from the throw site without
                // encountering any logging/telemetry/masking frame in between -> genuine app exception.
                sawAppFrame = true;
                return false;
            }
        }

        // If a JSON serializer exception had zero application frames (pure framework/serializer noise), reject it.
        return isJsonEx && !sawAppFrame;
    }

    private static string ExtractSimpleTypeName(string typeFullName)
    {
        int plusIdx = typeFullName.LastIndexOf('+');
        int dotIdx = typeFullName.LastIndexOf('.');
        int sepIdx = Math.Max(plusIdx, dotIdx);
        return sepIdx >= 0 && sepIdx + 1 < typeFullName.Length
            ? typeFullName[(sepIdx + 1)..]
            : typeFullName;
    }

    internal sealed record CapturedRootException(
        string RootExceptionType,
        string RootExceptionMessage,
        string? TopAppFrame,
        string? HandlerFrame = null);

    internal sealed class GrpcProbeFirstChanceScope : IDisposable
    {
        private const int MaxCapturedCandidates = 32;
        private static readonly AsyncLocal<string?> ActiveProbeToken = new();
        private static int s_activeScopeCount;

        [ThreadStatic]
        private static bool s_inFirstChanceHandler;

        private readonly string _probeToken;
        private readonly string? _previousToken;
        private readonly Assembly? _targetServiceAssembly;
        private readonly string? _targetServiceTypeFullName;
        private readonly EventHandler<FirstChanceExceptionEventArgs> _handler;
        private readonly object _sync = new();
        private readonly List<CandidateEntry> _candidates = [];
        private int _disposed;

        public GrpcProbeFirstChanceScope(
            string probeToken,
            Assembly? targetServiceAssembly = null,
            string? targetServiceTypeFullName = null)
        {
            _probeToken = probeToken;
            _targetServiceAssembly = targetServiceAssembly;
            _targetServiceTypeFullName = targetServiceTypeFullName;
            _previousToken = ActiveProbeToken.Value;
            ActiveProbeToken.Value = probeToken;
            Interlocked.Increment(ref s_activeScopeCount);

            _handler = OnFirstChanceException;
            AppDomain.CurrentDomain.FirstChanceException += _handler;
        }

        public CapturedRootException? TryGetBestRootException()
        {
            lock (_sync)
            {
                if (_candidates.Count == 0)
                {
                    return null;
                }

                // Prefer exceptions captured on the exact AsyncLocal probe token; fall back to single-scope window matches.
                bool hasLocal = _candidates.Any(static c => c.FromLocalToken);
                IEnumerable<CandidateEntry> pool = hasLocal
                    ? _candidates.Where(static c => c.FromLocalToken)
                    : _candidates;

                // Prefer the FIRST handler/application exception with a TopAppFrame over later cleanup/finally exceptions.
                CandidateEntry? firstWithFrame = null;
                CandidateEntry? firstOverall = null;
                foreach (CandidateEntry entry in pool)
                {
                    firstOverall ??= entry;
                    if (firstWithFrame is null && !string.IsNullOrWhiteSpace(entry.TopAppFrame))
                    {
                        firstWithFrame = entry;
                        break;
                    }
                }

                CandidateEntry? chosen = firstWithFrame ?? firstOverall;
                return chosen is null
                    ? null
                    : new CapturedRootException(
                        chosen.RootExceptionType,
                        chosen.RootExceptionMessage,
                        chosen.TopAppFrame,
                        chosen.HandlerFrame);
            }
        }

        private void OnFirstChanceException(object? sender, FirstChanceExceptionEventArgs e)
        {
            if (s_inFirstChanceHandler || Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            s_inFirstChanceHandler = true;
            try
            {
                string? currentToken = ActiveProbeToken.Value;
                bool fromLocalToken = string.Equals(currentToken, _probeToken, StringComparison.Ordinal);
                bool matchesFallbackWindow = currentToken is null && Volatile.Read(ref s_activeScopeCount) == 1;
                if (!fromLocalToken && !matchesFallbackWindow)
                {
                    return;
                }

                Exception ex = e.Exception;
                if (ex is OperationCanceledException)
                {
                    return;
                }

                if (IsGrpcWrapperException(ex) && ex.InnerException is null)
                {
                    return;
                }

                Exception? root = UnwrapDeepestNonWrapperException(ex);
                if (root is null)
                {
                    return;
                }

                StackTrace rootStackTrace = new(root, fNeedFileInfo: true);
                StackTrace liveThrowSiteTrace = new(skipFrames: 1, fNeedFileInfo: true);

                // When falling back outside the exact AsyncLocal probe token (e.g., TestServer without
                // PreserveExecutionContext), require a gRPC server frame on the live call stack so
                // unrelated background threads or parallel HTTP tests can never bleed into this probe.
                if (!fromLocalToken && !ContainsGrpcServerFrame(liveThrowSiteTrace))
                {
                    return;
                }

                // Filter out internally-swallowed logging/telemetry/masking/serializer noise exceptions.
                // Prefer the complete live throw-site stack trace (a mid-unwind Exception.StackTrace inside
                // a serializer catch/rethrow block does not yet contain the application caller frames).
                StackTrace noiseCheckTrace = liveThrowSiteTrace.FrameCount > 0 ? liveThrowSiteTrace : rootStackTrace;
                if (IsLoggingOrMaskingNoiseException(root, noiseCheckTrace))
                {
                    return;
                }

                (string? topAppFrame, string? handlerFrame) = TryExtractFramesFromStackTrace(
                    rootStackTrace,
                    _targetServiceAssembly,
                    _targetServiceTypeFullName);

                if (topAppFrame is null || handlerFrame is null)
                {
                    (string? liveTopAppFrame, string? liveHandlerFrame) = TryExtractFramesFromStackTrace(
                        liveThrowSiteTrace,
                        _targetServiceAssembly,
                        _targetServiceTypeFullName);
                    topAppFrame ??= liveTopAppFrame;
                    handlerFrame ??= liveHandlerFrame;
                }

                string rootType = root.GetType().FullName ?? root.GetType().Name;
                string rootMessage = Truncate(SanitizeAndScrubExceptionMessage(root.Message), 240);

                lock (_sync)
                {
                    int existingIdx = -1;
                    for (int i = 0; i < _candidates.Count; i++)
                    {
                        if (ReferenceEquals(_candidates[i].RootException, root))
                        {
                            existingIdx = i;
                            break;
                        }
                    }

                    if (existingIdx >= 0)
                    {
                        CandidateEntry existing = _candidates[existingIdx];
                        string? mergedFrame = !string.IsNullOrWhiteSpace(existing.TopAppFrame)
                            ? existing.TopAppFrame
                            : topAppFrame;
                        string? mergedHandlerFrame = !string.IsNullOrWhiteSpace(existing.HandlerFrame)
                            ? existing.HandlerFrame
                            : handlerFrame;
                        // Preserve original chronological position so earlier handler exceptions stay first.
                        _candidates[existingIdx] = existing with
                        {
                            TopAppFrame = mergedFrame,
                            HandlerFrame = mergedHandlerFrame,
                            FromLocalToken = existing.FromLocalToken || fromLocalToken
                        };
                    }
                    else
                    {
                        if (_candidates.Count >= MaxCapturedCandidates)
                        {
                            _candidates.RemoveAt(0);
                        }

                        _candidates.Add(new CandidateEntry(
                            root,
                            rootType,
                            rootMessage,
                            topAppFrame,
                            handlerFrame,
                            fromLocalToken));
                    }
                }
            }
            catch (Exception ex)
            {
                NullLogger.Instance.LogDebug(
                    ex,
                    "[GrpcServerSecuritySimulationModule] FirstChanceException observer error ignored: {Message}",
                    ex.Message);
            }
            finally
            {
                s_inFirstChanceHandler = false;
            }
        }

        private static bool ContainsGrpcServerFrame(StackTrace trace)
        {
            StackFrame[]? frames = trace.GetFrames();
            if (frames is null || frames.Length == 0)
            {
                return false;
            }

            foreach (StackFrame frame in frames)
            {
                string? typeFullName = frame.GetMethod()?.DeclaringType?.FullName;
                if (string.IsNullOrWhiteSpace(typeFullName))
                {
                    continue;
                }

                if (typeFullName.StartsWith("Grpc.AspNetCore.", StringComparison.Ordinal)
                    || typeFullName.StartsWith("Grpc.Shared.Server.", StringComparison.Ordinal)
                    || typeFullName.StartsWith("Grpc.Core.", StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            AppDomain.CurrentDomain.FirstChanceException -= _handler;
            Interlocked.Decrement(ref s_activeScopeCount);
            ActiveProbeToken.Value = _previousToken;
        }

        private sealed record CandidateEntry(
            Exception RootException,
            string RootExceptionType,
            string RootExceptionMessage,
            string? TopAppFrame,
            string? HandlerFrame,
            bool FromLocalToken);
    }

    private enum ProtobufMutationKind
    {
        ValidSample,
        HostileTaintAndNegative,
        OversizedAndMaxNumeric,
        IlBranchSeeded
    }

    private sealed record DiscoveredGrpcMethod(
        string FullName,
        string ServiceName,
        string MethodName,
        string RpcType,
        Type ServiceType,
        MethodInfo? HandlerMethod,
        Type? RequestType,
        bool IsPublicOrAllowAnonymous,
        bool HasAuthorizeMetadata);

    internal sealed record GrpcProbeOutcome(
        int HttpStatusCode,
        int? GrpcStatus,
        string GrpcMessage,
        string BodySnippet,
        bool IsAcceptedOk,
        bool IsAuthRejected,
        bool ReachedHandler,
        bool TriggeredDownstreamHttpInSandbox,
        string? ServerException = null,
        string? RootExceptionType = null,
        string? RootExceptionMessage = null,
        string? TopAppFrame = null,
        string? HandlerFrame = null,
        bool IsUnknownUnhandledCrash = false,
        string? TraceId = null)
    {
        public bool IsUnhandledCrashStatus => GrpcStatus == 13 || IsUnknownUnhandledCrash;

        public bool IsInternalOrServerError => GrpcStatus == 13 || IsUnknownUnhandledCrash || HttpStatusCode >= 500;
    }

    private sealed record UnauthenticatedGrpcMethodHit(
        DiscoveredGrpcMethod Method,
        GrpcProbeOutcome Outcome,
        bool TenantHeaderRoutable,
        string? TenantHeaderUsed);
}
