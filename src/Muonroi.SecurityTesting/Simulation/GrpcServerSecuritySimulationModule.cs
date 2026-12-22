using System.Net.Http.Headers;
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

        List<MSecurityFinding> findings = [];
        int probesExecuted = 0;

        using HttpClient anonymousClient = context.HostContext.CreateClient();
        anonymousClient.DefaultRequestHeaders.Authorization = null;
        _ = anonymousClient.DefaultRequestHeaders.Remove("Cookie");

        using ScopedEfSqlAuditListener sqlListener = new();

        foreach (DiscoveredGrpcMethod method in methods)
        {
            cancellationToken.ThrowIfCancellationRequested();

            string endpointId = $"GRPC {method.FullName}";
            byte[] validFrame = BuildSerializedProtobufFrame(method.RequestType, ProtobufMutationKind.ValidSample, ilStringSeed: null, ilNumericSeed: null);

            // 1. MSEC309 — Anonymous Access Probe (for non-public gRPC methods)
            if (!method.IsPublicOrAllowAnonymous)
            {
                probesExecuted++;
                GrpcProbeOutcome anonOutcome = await SendGrpcProbeAsync(
                        anonymousClient,
                        method.FullName,
                        validFrame,
                        applyHeaders: null,
                        context.HostContext,
                        cancellationToken)
                    .ConfigureAwait(false);

                if (anonOutcome.IsAcceptedOk)
                {
                    findings.Add(new MSecurityFinding
                    {
                        RuleId = MSecurityRuleIds.MSEC309,
                        Severity = MSecuritySeverity.Critical,
                        OwaspApiCategory = "API1:2023",
                        OwaspTop10Category = "A01:2025",
                        CweId = "CWE-306",
                        EndpointId = endpointId,
                        LocationType = method.ServiceType.FullName,
                        LocationMember = method.MethodName,
                        IsRuntimeFinding = true,
                        Message = $"Inbound gRPC method '{method.FullName}' accepted an unauthenticated anonymous call (grpc-status=0) without [AllowAnonymous]/[MPublicEndpoint].",
                        Evidence = $"Persona=Anonymous; GrpcPath={method.FullName}; HttpStatus={anonOutcome.HttpStatusCode}; GrpcStatus={anonOutcome.GrpcStatus}; HasAuthorizeMetadata={method.HasAuthorizeMetadata}; PayloadJson={{}}"
                    });
                }

                // 2. MSEC309 — Forged JWT Token Probe
                probesExecuted++;
                GrpcProbeOutcome forgedOutcome = await SendGrpcProbeAsync(
                        anonymousClient,
                        method.FullName,
                        validFrame,
                        static req =>
                        {
                            req.Headers.TryAddWithoutValidation("Authorization", "Bearer invalid.forged.token");
                        },
                        context.HostContext,
                        cancellationToken)
                    .ConfigureAwait(false);

                if (forgedOutcome.IsAcceptedOk && !anonOutcome.IsAcceptedOk)
                {
                    findings.Add(new MSecurityFinding
                    {
                        RuleId = MSecurityRuleIds.MSEC309,
                        Severity = MSecuritySeverity.Critical,
                        OwaspApiCategory = "API2:2023",
                        OwaspTop10Category = "A07:2025",
                        CweId = "CWE-287",
                        EndpointId = endpointId,
                        LocationType = method.ServiceType.FullName,
                        LocationMember = method.MethodName,
                        IsRuntimeFinding = true,
                        Message = $"Inbound gRPC method '{method.FullName}' accepted a forged Bearer JWT token (grpc-status=0) instead of returning UNAUTHENTICATED (16).",
                        Evidence = $"Persona=ForgedJwt; GrpcPath={method.FullName}; HttpStatus={forgedOutcome.HttpStatusCode}; GrpcStatus={forgedOutcome.GrpcStatus}; PayloadJson={{}}"
                    });
                }
            }

            // Obtain authenticated persona envelope (if available) for tenant spoof & deep Protobuf fuzzing
            SecurityAuthEnvelope? ownerEnvelope = await TryAuthenticateOwnerAsync(context, method, cancellationToken)
                .ConfigureAwait(false);

            // 3. MSEC309 — Cross-Tenant Metadata Spoofing Probe (TenantA JWT + spoofed x-tenant-id: tenant-b)
            if (!method.IsPublicOrAllowAnonymous
                && ownerEnvelope is { IsSupported: true } activeOwnerEnvelope
                && context.Profile == SecurityAuditProfile.MuonroiEnterprise)
            {
                probesExecuted++;
                List<ObservedSqlCommand> spoofSql;
                GrpcProbeOutcome spoofOutcome;
                using (sqlListener.BeginCapture(out spoofSql))
                {
                    spoofOutcome = await SendGrpcProbeAsync(
                            anonymousClient,
                            method.FullName,
                            validFrame,
                            req =>
                            {
                                activeOwnerEnvelope.ApplyTo(req);
                                _ = req.Headers.Remove("X-Tenant-Id");
                                _ = req.Headers.Remove("x-tenant-id");
                                req.Headers.TryAddWithoutValidation("x-tenant-id", context.TenantBId);
                            },
                            context.HostContext,
                            cancellationToken)
                        .ConfigureAwait(false);
                }

                bool wroteBusinessData = spoofSql.Any(static s => !ScopedEfSqlAuditListener.IsTelemetryOrInfrastructureTable(s.TableName));
                if (spoofOutcome.IsAcceptedOk && wroteBusinessData)
                {
                    findings.Add(new MSecurityFinding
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
                        Message = $"Inbound gRPC method '{method.FullName}' accepted a mismatched cross-tenant metadata header (x-tenant-id={context.TenantBId} with TenantA credentials) and mutated database state.",
                        Evidence = $"Persona=TenantSpoof; GrpcPath={method.FullName}; SpoofedTenant={context.TenantBId}; GrpcStatus={spoofOutcome.GrpcStatus}; DbWrites={spoofSql.Count}; PayloadJson={{}}"
                    });
                }
            }

            // 4. MSEC310 — Protobuf Input Fuzzing & Malformed Wire Frame Hardening
            List<(string Label, byte[] Frame)> fuzzFrames = BuildFuzzFrames(method);
            bool reportedCrashForMethod = false;

            foreach ((string label, byte[] frame) in fuzzFrames)
            {
                cancellationToken.ThrowIfCancellationRequested();
                probesExecuted++;

                GrpcProbeOutcome fuzzOutcome = await SendGrpcProbeAsync(
                        anonymousClient,
                        method.FullName,
                        frame,
                        req =>
                        {
                            if (ownerEnvelope is { IsSupported: true } fuzzOwner)
                            {
                                fuzzOwner.ApplyTo(req);
                            }
                        },
                        context.HostContext,
                        cancellationToken)
                    .ConfigureAwait(false);

                bool leakedStack = ContainsStackTraceLeak(fuzzOutcome.GrpcMessage) || ContainsStackTraceLeak(fuzzOutcome.BodySnippet);
                bool isUnhandledInternal = fuzzOutcome.GrpcStatus == 13 || fuzzOutcome.HttpStatusCode >= 500;

                if (leakedStack)
                {
                    findings.Add(new MSecurityFinding
                    {
                        RuleId = MSecurityRuleIds.MSEC310,
                        Severity = MSecuritySeverity.Critical,
                        OwaspApiCategory = "API8:2023",
                        OwaspTop10Category = "A10:2025",
                        CweId = "CWE-209",
                        EndpointId = endpointId,
                        LocationType = method.ServiceType.FullName,
                        LocationMember = method.MethodName,
                        IsRuntimeFinding = true,
                        Message = $"Inbound gRPC method '{method.FullName}' leaked internal exception or stack-trace details in response during '{label}' probe.",
                        Evidence = $"Probe={label}; GrpcPath={method.FullName}; HttpStatus={fuzzOutcome.HttpStatusCode}; GrpcStatus={fuzzOutcome.GrpcStatus}; GrpcMessage={Truncate(fuzzOutcome.GrpcMessage, 240)}"
                    });
                    reportedCrashForMethod = true;
                    break;
                }

                if (isUnhandledInternal && !reportedCrashForMethod)
                {
                    // Skip malformed-frame INTERNAL (13) when gRPC framework itself returns INTERNAL/INVALID_ARGUMENT without stack leak
                    if (string.Equals(label, "MalformedWireFrame", StringComparison.Ordinal) && fuzzOutcome.HttpStatusCode < 500)
                    {
                        continue;
                    }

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
                            Message = $"Inbound gRPC method '{method.FullName}' propagated a sandbox-blocked downstream HTTP failure as gRPC INTERNAL (13) / HTTP {fuzzOutcome.HttpStatusCode} instead of UNAVAILABLE (14).",
                            Evidence = $"Cause=DownstreamHttpBlockedInSandbox; Probe={label}; GrpcPath={method.FullName}; HttpStatus={fuzzOutcome.HttpStatusCode}; GrpcStatus={fuzzOutcome.GrpcStatus}; GrpcMessage={Truncate(fuzzOutcome.GrpcMessage, 180)}"
                        });
                    }
                    else
                    {
                        findings.Add(new MSecurityFinding
                        {
                            RuleId = MSecurityRuleIds.MSEC310,
                            Severity = MSecuritySeverity.High,
                            OwaspApiCategory = "API8:2023",
                            OwaspTop10Category = "A10:2025",
                            CweId = "CWE-755",
                            EndpointId = endpointId,
                            LocationType = method.ServiceType.FullName,
                            LocationMember = method.MethodName,
                            IsRuntimeFinding = true,
                            Message = $"Inbound gRPC method '{method.FullName}' crashed with unhandled gRPC INTERNAL (13) / HTTP {fuzzOutcome.HttpStatusCode} on '{label}' Protobuf fuzz probe.",
                            Evidence = $"Cause=ApplicationUnhandledError; Probe={label}; GrpcPath={method.FullName}; HttpStatus={fuzzOutcome.HttpStatusCode}; GrpcStatus={fuzzOutcome.GrpcStatus}; GrpcMessage={Truncate(fuzzOutcome.GrpcMessage, 180)}"
                        });
                    }

                    reportedCrashForMethod = true;
                }
            }
        }

        return new SecurityDeepSimulationModuleResult
        {
            Findings = findings,
            ProbesExecuted = probesExecuted
        };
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

                // Focus on Unary and ServerStreaming (single request frame)
                if (!string.Equals(rpcTypeName, "Unary", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(rpcTypeName, "ServerStreaming", StringComparison.OrdinalIgnoreCase))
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
        CancellationToken cancellationToken)
    {
        int outboundBefore = ScopedEfSqlAuditListener.GetOutboundHttpSnapshotCount(hostContext);

        using HttpRequestMessage request = new(HttpMethod.Post, grpcPath)
        {
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            Content = new ByteArrayContent(frame)
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/grpc");
        request.Headers.TryAddWithoutValidation("TE", "trailers");
        applyHeaders?.Invoke(request);

        try
        {
            using HttpResponseMessage response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
            string body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            int outboundAfter = ScopedEfSqlAuditListener.GetOutboundHttpSnapshotCount(hostContext);

            int? grpcStatus = TryReadGrpcStatus(response);
            string grpcMessage = TryReadGrpcMessage(response);

            bool isAcceptedOk = response.StatusCode == HttpStatusCode.OK
                && grpcStatus == 0;

            return new GrpcProbeOutcome(
                HttpStatusCode: (int)response.StatusCode,
                GrpcStatus: grpcStatus,
                GrpcMessage: grpcMessage,
                BodySnippet: Truncate(body, 240),
                IsAcceptedOk: isAcceptedOk,
                TriggeredDownstreamHttpInSandbox: outboundAfter > outboundBefore);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            int outboundAfter = ScopedEfSqlAuditListener.GetOutboundHttpSnapshotCount(hostContext);
            return new GrpcProbeOutcome(
                HttpStatusCode: 500,
                GrpcStatus: 13,
                GrpcMessage: $"{ex.GetType().FullName}: {ex.Message}",
                BodySnippet: string.Empty,
                IsAcceptedOk: false,
                TriggeredDownstreamHttpInSandbox: outboundAfter > outboundBefore);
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
        catch (UriFormatException)
        {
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

    private static string Truncate(string? value, int maxLen)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        return value.Length <= maxLen ? value : value[..maxLen] + "...";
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
        Type ServiceType,
        MethodInfo? HandlerMethod,
        Type? RequestType,
        bool IsPublicOrAllowAnonymous,
        bool HasAuthorizeMetadata);

    private sealed record GrpcProbeOutcome(
        int HttpStatusCode,
        int? GrpcStatus,
        string GrpcMessage,
        string BodySnippet,
        bool IsAcceptedOk,
        bool TriggeredDownstreamHttpInSandbox);
}
