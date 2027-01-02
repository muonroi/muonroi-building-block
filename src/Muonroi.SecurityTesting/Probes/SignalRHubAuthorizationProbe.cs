using System.Security;
using System.Security.Claims;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.SignalR;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Probes;

/// <summary>
/// Built-in OSS IAST sink probe (<c>MSEC112</c>) that reflects over ASP.NET Core <see cref="EndpointDataSource"/>
/// to discover mapped SignalR hubs (<c>Microsoft.AspNetCore.SignalR.HubMetadata</c>), verifies authorization
/// metadata via a live anonymous <c>POST &lt;hubRoute&gt;/negotiate?negotiateVersion=1</c> probe, and probes
/// concrete <see cref="Hub"/> subscription methods in-process with cross-tenant arguments to detect unauthorized
/// cross-tenant group joins (<c>CWE-639</c>).
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation and SecurityAuditFailedException.")]
[SuppressMessage("Muonroi.CodeStandards", "MSTD0003", Justification = "Standalone OSS SecurityTesting package uses Microsoft.Extensions.Logging.ILogger directly with zero Muonroi.Logging dependency.")]
public sealed class SignalRHubAuthorizationProbe : ISecurityIastProbe
{
    /// <summary>
    /// Host context property key storing collected <see cref="SecurityAsyncSurfaceRecord"/> entries for
    /// SignalR hub negotiate and hub method cross-tenant probes.
    /// </summary>
    public const string SignalRSurfaceRecordsPropertyKey = "Muonroi.SecurityTesting.SignalRSurfaceRecords";

    private const string SignalRHubMetadataFullName = "Microsoft.AspNetCore.SignalR.HubMetadata";
    private const string SignalRHubBaseFullName = "Microsoft.AspNetCore.SignalR.Hub";
    private const string SignalRGenericHubBaseFullName = "Microsoft.AspNetCore.SignalR.Hub`1";

    private static readonly string[] SubscriptionMethodTokens =
    [
        "Join",
        "Subscribe",
        "Watch",
        "Follow",
        "Listen",
        "Connect",
        "AddToGroup",
        "Enter",
        "Register"
    ];

    private static readonly string[] SubscriptionParameterTokens =
    [
        "tenant",
        "site",
        "group",
        "room",
        "org",
        "channel",
        "workspace",
        "company"
    ];

    private static readonly HashSet<string> ExcludedHubMethodNames = new(StringComparer.Ordinal)
    {
        "OnConnectedAsync",
        "OnDisconnectedAsync",
        "Dispose"
    };

    private readonly ILogger<SignalRHubAuthorizationProbe>? _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="SignalRHubAuthorizationProbe"/> class.
    /// </summary>
    /// <param name="logger">Optional structured logger.</param>
    public SignalRHubAuthorizationProbe(ILogger<SignalRHubAuthorizationProbe>? logger = null)
    {
        _logger = logger;
    }

    /// <inheritdoc />
    public string Name => nameof(SignalRHubAuthorizationProbe);

    /// <inheritdoc />
    public string RuleId => MSecurityRuleIds.MSEC112;

    /// <inheritdoc />
    public async Task<SecurityIastProbeResult> ProbeAsync(
        SecurityScenarioContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        ILogger logger = _logger
            ?? context.HostContext.Services.GetService<ILogger<SignalRHubAuthorizationProbe>>()
            ?? (ILogger)NullLogger<SignalRHubAuthorizationProbe>.Instance;

        MuonroiSecurityTestOptions? options = context.HostContext.Services.GetService<MuonroiSecurityTestOptions>();
        List<HubRouteCandidate> hubCandidates = DiscoverMappedHubs(context.HostContext.Services);

        if (hubCandidates.Count == 0)
        {
            return new SecurityIastProbeResult();
        }

        List<MSecurityFinding> findings = [];
        List<SecurityAsyncSurfaceRecord> surfaceRecords = [];
        int probesExecuted = 0;

        IConfiguration? config = context.HostContext.Services.GetService<IConfiguration>();
        List<ServiceDescriptor> serviceDescriptors =
            context.HostContext.Properties.TryGetValue(DiContainerIntegrityAuditor.ServiceDescriptorsPropertyKey, out object? rawDescriptors)
            && rawDescriptors is IEnumerable<ServiceDescriptor> typedDescriptors
                ? typedDescriptors.ToList()
                : [];

        (string tenantAId, string tenantAIdentifier, string tenantBId, string tenantBIdentifier) =
            ResolveTenantCoordinates(config, context.TenantAId, context.TenantBId);

        using HttpClient anonymousClient = context.HostContext.CreateClient();
        anonymousClient.DefaultRequestHeaders.Authorization = null;
        _ = anonymousClient.DefaultRequestHeaders.Remove("Cookie");

        foreach (HubRouteCandidate hub in hubCandidates)
        {
            cancellationToken.ThrowIfCancellationRequested();

            string hubDisplayName = hub.HubType?.Name ?? "SignalRHub";
            string hubTarget = $"HUB {hub.BaseRoute}";

            if (HasPublicEndpointDeclaration(hub))
            {
                surfaceRecords.Add(new SecurityAsyncSurfaceRecord
                {
                    SurfaceKind = "SignalRHub",
                    ServiceName = hubDisplayName,
                    MemberName = "negotiate",
                    Target = hubTarget,
                    Status = "NotEvaluated",
                    ProbesRun = 0,
                    Notes = "DeclaredPublicEndpoint"
                });
                continue;
            }

            // 1. Anonymous /negotiate authorization check
            bool hasStaticAuthGate = HasStaticAuthorizationGate(hub, options);
            string negotiateUrl = BuildNegotiateUrl(hub.BaseRoute);
            string negotiateEndpointId = $"POST {negotiateUrl}";
            if (SecurityEndpointTimeoutGuard.IsTimedOut(context.HostContext, negotiateEndpointId))
            {
                surfaceRecords.Add(new SecurityAsyncSurfaceRecord
                {
                    SurfaceKind = "SignalRHub",
                    ServiceName = hubDisplayName,
                    MemberName = "negotiate",
                    Target = hubTarget,
                    Status = "NotEvaluated",
                    ProbesRun = 0,
                    Notes = SecurityEndpointTimeoutGuard.RequestTimedOutReason
                });
                continue;
            }

            probesExecuted++;

            try
            {
                using HttpRequestMessage request = new(HttpMethod.Post, negotiateUrl);
                (HttpResponseMessage? maybeResponse, bool timedOut) = await SecurityEndpointTimeoutGuard
                    .SendAsync(
                        anonymousClient,
                        request,
                        context.HostContext,
                        negotiateEndpointId,
                        MSecurityRuleIds.MSEC312,
                        "Anonymous",
                        timeoutOverride: null,
                        outerCancellationToken: cancellationToken,
                        logger: logger)
                    .ConfigureAwait(false);

                if (timedOut || maybeResponse is null)
                {
                    surfaceRecords.Add(new SecurityAsyncSurfaceRecord
                    {
                        SurfaceKind = "SignalRHub",
                        ServiceName = hubDisplayName,
                        MemberName = "negotiate",
                        Target = hubTarget,
                        Status = "NotEvaluated",
                        ProbesRun = 1,
                        Notes = SecurityEndpointTimeoutGuard.RequestTimedOutReason
                    });
                    continue;
                }

                using HttpResponseMessage response = maybeResponse;

                if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                {
                    surfaceRecords.Add(new SecurityAsyncSurfaceRecord
                    {
                        SurfaceKind = "SignalRHub",
                        ServiceName = hubDisplayName,
                        MemberName = "negotiate",
                        Target = hubTarget,
                        Status = "AuthRejected",
                        ProbesRun = 1,
                        Notes = $"NegotiateStatus={(int)response.StatusCode}"
                    });
                }
                else if (response.StatusCode == HttpStatusCode.OK)
                {
                    string body = await response.Content
                        .ReadAsStringAsync(cancellationToken)
                        .ConfigureAwait(false);

                    bool hasConnectionNegotiation =
                        body.Contains("connectionToken", StringComparison.OrdinalIgnoreCase)
                        || body.Contains("connectionId", StringComparison.OrdinalIgnoreCase);

                    surfaceRecords.Add(new SecurityAsyncSurfaceRecord
                    {
                        SurfaceKind = "SignalRHub",
                        ServiceName = hubDisplayName,
                        MemberName = "negotiate",
                        Target = hubTarget,
                        Status = "ReachedHandler",
                        ProbesRun = 1,
                        Notes = $"NegotiateStatus=200; HasStaticAuthGate={hasStaticAuthGate}; HasConnectionNegotiation={hasConnectionNegotiation}"
                    });

                    if (!hasStaticAuthGate || hasConnectionNegotiation)
                    {
                        string snippet = body.Length <= 200 ? body : body[..200] + "...";

                        findings.Add(new MSecurityFinding
                        {
                            RuleId = MSecurityRuleIds.MSEC112,
                            Severity = MSecuritySeverity.Critical,
                            OwaspApiCategory = "API2:2023",
                            OwaspTop10Category = "A01:2025",
                            CweId = "CWE-306",
                            EndpointId = hubTarget,
                            LocationType = hub.HubType?.FullName ?? nameof(SignalRHubAuthorizationProbe),
                            LocationMember = hubDisplayName,
                            Message = !hasStaticAuthGate
                                ? $"SignalR hub '{hubDisplayName}' mapped at '{hub.BaseRoute}' has no authorization gate and allowed anonymous /negotiate with HTTP 200 OK. Apply [Authorize] or explicit [MPublicEndpoint(\"reason\")]."
                                : $"SignalR hub '{hubDisplayName}' mapped at '{hub.BaseRoute}' returned HTTP 200 OK with a live connectionToken/connectionId to an anonymous /negotiate caller despite auth metadata.",
                            Evidence = $"NegotiateUrl={negotiateUrl}; Status=HTTP 200 (OK); HasStaticAuthGate={hasStaticAuthGate}; HasConnectionNegotiation={hasConnectionNegotiation}; Body={snippet}",
                            IsRuntimeFinding = true,
                            IsSuppressedByBaseline = false
                        });
                    }
                }
                else
                {
                    surfaceRecords.Add(new SecurityAsyncSurfaceRecord
                    {
                        SurfaceKind = "SignalRHub",
                        ServiceName = hubDisplayName,
                        MemberName = "negotiate",
                        Target = hubTarget,
                        Status = "NotEvaluated",
                        ProbesRun = 1,
                        Notes = $"NegotiateStatus={(int)response.StatusCode}"
                    });
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning(
                    ex,
                    "[SignalRHubAuthorizationProbe] Anonymous negotiate probe failed for hub '{HubRoute}' ({NegotiateUrl}): {Message}",
                    hub.BaseRoute,
                    negotiateUrl,
                    ex.Message);

                surfaceRecords.Add(new SecurityAsyncSurfaceRecord
                {
                    SurfaceKind = "SignalRHub",
                    ServiceName = hubDisplayName,
                    MemberName = "negotiate",
                    Target = hubTarget,
                    Status = "InvalidProbeSetup",
                    ProbesRun = 1,
                    ExceptionSummary = FormatRootException(ex)
                });
            }

            // 2. T18 — In-process Cross-Tenant Hub Method Subscription Probing
            if (hub.HubType is not Type concreteHubType
                || concreteHubType.IsAbstract
                || !InheritsFromSignalRHub(concreteHubType))
            {
                continue;
            }

            List<HubMethodCandidate> methods = DiscoverSubscriptionMethods(concreteHubType);
            foreach (HubMethodCandidate candidate in methods)
            {
                cancellationToken.ThrowIfCancellationRequested();
                probesExecuted++;

                (SecurityAsyncSurfaceRecord record, MSecurityFinding? methodFinding) = await ProbeHubMethodCrossTenantAsync(
                        context,
                        hub,
                        concreteHubType,
                        candidate,
                        config,
                        serviceDescriptors,
                        tenantAId,
                        tenantAIdentifier,
                        tenantBId,
                        tenantBIdentifier,
                        logger,
                        cancellationToken)
                    .ConfigureAwait(false);

                surfaceRecords.Add(record);
                if (methodFinding is not null)
                {
                    findings.Add(methodFinding);
                }
            }
        }

        context.HostContext.Properties[SignalRSurfaceRecordsPropertyKey] = surfaceRecords.AsReadOnly();

        return new SecurityIastProbeResult
        {
            Findings = findings,
            ProbesExecuted = probesExecuted
        };
    }

    private static async Task<(SecurityAsyncSurfaceRecord Record, MSecurityFinding? Finding)> ProbeHubMethodCrossTenantAsync(
        SecurityScenarioContext context,
        HubRouteCandidate hub,
        Type hubType,
        HubMethodCandidate candidate,
        IConfiguration? config,
        IReadOnlyList<ServiceDescriptor> serviceDescriptors,
        string tenantAId,
        string tenantAIdentifier,
        string tenantBId,
        string tenantBIdentifier,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        string target = $"HUB {hub.BaseRoute}/{candidate.HubMethodName}";
        string effectiveTenantAId = tenantAId;
        string effectiveTenantAIdentifier = tenantAIdentifier;
        string effectiveTenantBId = tenantBId;
        string effectiveTenantBIdentifier = tenantBIdentifier;

        using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(3));

        await using AsyncServiceScope scope = context.HostContext.Services.CreateAsyncScope();
        using EventConsumerSecuritySimulationModule.BootstrappedTenantScope bootstrapped =
            await EventConsumerSecuritySimulationModule.TryBootstrapTenantContextInScopeAsync(
                    scope.ServiceProvider,
                    config,
                    preferredTenantIdentifier: tenantAIdentifier,
                    timeoutCts.Token,
                    serviceDescriptors)
                .ConfigureAwait(false);

        if (bootstrapped.IsBootstrapped)
        {
            if (!string.IsNullOrWhiteSpace(bootstrapped.TenantId))
            {
                effectiveTenantAId = bootstrapped.TenantId;
            }

            if (!string.IsNullOrWhiteSpace(bootstrapped.TenantIdentifier))
            {
                effectiveTenantAIdentifier = bootstrapped.TenantIdentifier;
            }

            if (!string.IsNullOrWhiteSpace(bootstrapped.CrossTenantId))
            {
                effectiveTenantBId = bootstrapped.CrossTenantId;
            }

            if (!string.IsNullOrWhiteSpace(bootstrapped.CrossTenantIdentifier))
            {
                effectiveTenantBIdentifier = bootstrapped.CrossTenantIdentifier;
            }
        }

        if (string.Equals(effectiveTenantBId, effectiveTenantAId, StringComparison.OrdinalIgnoreCase))
        {
            effectiveTenantBId = "tenant-b-cross-probe";
        }

        if (string.Equals(effectiveTenantBIdentifier, effectiveTenantAIdentifier, StringComparison.OrdinalIgnoreCase))
        {
            effectiveTenantBIdentifier = "tenant-b-cross-probe";
        }

        object hubInstance;
        try
        {
            hubInstance = ActivatorUtilities.CreateInstance(scope.ServiceProvider, hubType);
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "[SignalRHubAuthorizationProbe] Could not activate SignalR hub '{HubType}' for method '{Method}': {Message}",
                hubType.FullName,
                candidate.HubMethodName,
                ex.Message);

            return (
                new SecurityAsyncSurfaceRecord
                {
                    SurfaceKind = "SignalRHub",
                    ServiceName = hubType.Name,
                    MemberName = candidate.HubMethodName,
                    Target = target,
                    Status = "InvalidProbeSetup",
                    ProbesRun = 1,
                    ExceptionSummary = FormatRootException(ex)
                },
                null);
        }

        try
        {
            string userId = string.IsNullOrWhiteSpace(context.UserAId) ? "user-a" : context.UserAId;
            ClaimsPrincipal tenantACaller = BuildTenantACallerPrincipal(userId, effectiveTenantAId, effectiveTenantAIdentifier);
            ProbeHubCallerContext callerContext = new(
                connectionId: $"sec-probe-{Guid.NewGuid():N}",
                userIdentifier: userId,
                user: tenantACaller,
                connectionAborted: timeoutCts.Token);
            RecordingGroupManager groupManager = new();

            AssignHubRuntimeProperties(hubInstance, hubType, callerContext, groupManager);

            (object?[] args, string crossTenantArgDisplay) = BuildCrossTenantMethodArguments(
                candidate.Method,
                effectiveTenantBId,
                effectiveTenantBIdentifier,
                timeoutCts.Token);

            Exception? thrown = null;
            try
            {
                object? returnValue = candidate.Method.Invoke(hubInstance, args);
                if (returnValue is Task task)
                {
                    await task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
                }
                else if (returnValue is ValueTask valueTask)
                {
                    await valueTask.AsTask().WaitAsync(timeoutCts.Token).ConfigureAwait(false);
                }
            }
            catch (TargetInvocationException tie) when (tie.InnerException is not null)
            {
                thrown = tie.InnerException;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return (
                    new SecurityAsyncSurfaceRecord
                    {
                        SurfaceKind = "SignalRHub",
                        ServiceName = hubType.Name,
                        MemberName = candidate.HubMethodName,
                        Target = target,
                        Status = "Timeout",
                        ProbesRun = 1,
                        Notes = $"CrossTenantArg={crossTenantArgDisplay}"
                    },
                    null);
            }
            catch (Exception ex)
            {
                thrown = ex;
            }

            if (thrown is HubException or UnauthorizedAccessException or SecurityException)
            {
                return (
                    new SecurityAsyncSurfaceRecord
                    {
                        SurfaceKind = "SignalRHub",
                        ServiceName = hubType.Name,
                        MemberName = candidate.HubMethodName,
                        Target = target,
                        Status = "AuthRejected",
                        ProbesRun = 1,
                        ExceptionSummary = FormatRootException(thrown),
                        Notes = $"CrossTenantArg={crossTenantArgDisplay}; GroupsAdded=0"
                    },
                    null);
            }

            bool addedCrossTenantGroup = groupManager.AddedGroups.Any(group =>
                ContainsToken(group, crossTenantArgDisplay)
                || ContainsToken(group, effectiveTenantBId)
                || ContainsToken(group, effectiveTenantBIdentifier)
                || (!ContainsToken(group, effectiveTenantAId) && !ContainsToken(group, effectiveTenantAIdentifier)));

            if (thrown is null && addedCrossTenantGroup)
            {
                string callerTenantDisplay = effectiveTenantAIdentifier;
                MSecurityFinding finding = new()
                {
                    RuleId = MSecurityRuleIds.MSEC112,
                    Severity = MSecuritySeverity.High,
                    OwaspApiCategory = "API1:2023",
                    OwaspTop10Category = "A01:2025",
                    CweId = "CWE-639",
                    EndpointId = target,
                    LocationType = hubType.FullName,
                    LocationMember = candidate.Method.Name,
                    Message = $"Cross-tenant SignalR group subscription accepted without authorization check: hub '{hubType.Name}' method '{candidate.HubMethodName}' added caller (Tenant='{callerTenantDisplay}') to group(s) [{string.Join(", ", groupManager.AddedGroups)}] when invoked with cross-tenant target '{crossTenantArgDisplay}'.",
                    Evidence = $"HubRoute={hub.BaseRoute}; HubMethod={candidate.HubMethodName}; CallerTenant={callerTenantDisplay}; CrossTenantArg={crossTenantArgDisplay}; AddedGroups={string.Join(",", groupManager.AddedGroups)}",
                    IsRuntimeFinding = true,
                    IsSuppressedByBaseline = false
                };

                return (
                    new SecurityAsyncSurfaceRecord
                    {
                        SurfaceKind = "SignalRHub",
                        ServiceName = hubType.Name,
                        MemberName = candidate.HubMethodName,
                        Target = target,
                        Status = "ReachedHandler",
                        ProbesRun = 1,
                        Notes = $"CrossTenantJoinAccepted; CallerTenant={callerTenantDisplay}; CrossTenantArg={crossTenantArgDisplay}; AddedGroups=[{string.Join(",", groupManager.AddedGroups)}]"
                    },
                    finding);
            }

            return (
                new SecurityAsyncSurfaceRecord
                {
                    SurfaceKind = "SignalRHub",
                    ServiceName = hubType.Name,
                    MemberName = candidate.HubMethodName,
                    Target = target,
                    Status = "AuthRejected",
                    ProbesRun = 1,
                    ExceptionSummary = thrown is not null ? FormatRootException(thrown) : null,
                    Notes = groupManager.AddedGroups.Count == 0
                        ? $"CrossTenantArg={crossTenantArgDisplay}; GroupsAdded=0"
                        : $"CrossTenantArg={crossTenantArgDisplay}; OnlyOwnTenantGroupsAdded=[{string.Join(",", groupManager.AddedGroups)}]"
                },
                null);
        }
        finally
        {
            if (hubInstance is IDisposable disposableHub)
            {
                try
                {
                    disposableHub.Dispose();
                }
                catch (Exception disposeEx)
                {
                    logger.LogDebug(
                        disposeEx,
                        "[SignalRHubAuthorizationProbe] Disposing hub instance '{HubType}' failed: {Message}",
                        hubType.FullName,
                        disposeEx.Message);
                }
            }
        }
    }

    private static List<HubMethodCandidate> DiscoverSubscriptionMethods(Type hubType)
    {
        List<HubMethodCandidate> candidates = [];

        foreach (MethodInfo method in hubType.GetMethods(BindingFlags.Public | BindingFlags.Instance))
        {
            if (method.IsSpecialName || method.IsGenericMethod)
            {
                continue;
            }

            if (method.DeclaringType is null
                || method.DeclaringType == typeof(object)
                || IsSignalRHubBaseType(method.DeclaringType))
            {
                continue;
            }

            if (ExcludedHubMethodNames.Contains(method.Name))
            {
                continue;
            }

            if (HasPublicEndpointAttribute(method.GetCustomAttributes(inherit: true)))
            {
                continue;
            }

            ParameterInfo[] parameters = method.GetParameters();
            if (parameters.Length == 0)
            {
                continue;
            }

            bool hasStringOrGuidParam = false;
            bool allParametersSupported = true;
            bool matchesParamToken = false;

            foreach (ParameterInfo parameter in parameters)
            {
                Type effectiveType = Nullable.GetUnderlyingType(parameter.ParameterType) ?? parameter.ParameterType;
                if (effectiveType == typeof(CancellationToken))
                {
                    continue;
                }

                if (effectiveType == typeof(string) || effectiveType == typeof(Guid))
                {
                    hasStringOrGuidParam = true;
                    string paramName = parameter.Name ?? string.Empty;
                    if (SubscriptionParameterTokens.Any(tok => paramName.Contains(tok, StringComparison.OrdinalIgnoreCase)))
                    {
                        matchesParamToken = true;
                    }
                }
                else if (effectiveType != typeof(int) && effectiveType != typeof(long) && effectiveType != typeof(bool))
                {
                    allParametersSupported = false;
                    break;
                }
            }

            if (!hasStringOrGuidParam || !allParametersSupported)
            {
                continue;
            }

            string hubMethodName = ResolveHubMethodName(method);
            bool matchesMethodToken = SubscriptionMethodTokens.Any(tok =>
                hubMethodName.Contains(tok, StringComparison.OrdinalIgnoreCase)
                || method.Name.Contains(tok, StringComparison.OrdinalIgnoreCase));

            if (!matchesMethodToken && !matchesParamToken)
            {
                continue;
            }

            candidates.Add(new HubMethodCandidate(method, hubMethodName));
        }

        return candidates
            .OrderBy(static c => c.HubMethodName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static string ResolveHubMethodName(MethodInfo method)
    {
        HubMethodNameAttribute? attr = method.GetCustomAttribute<HubMethodNameAttribute>(inherit: true);
        if (attr is not null && !string.IsNullOrWhiteSpace(attr.Name))
        {
            return attr.Name;
        }

        return method.Name;
    }

    private static void AssignHubRuntimeProperties(
        object hubInstance,
        Type hubType,
        HubCallerContext callerContext,
        IGroupManager groupManager)
    {
        SetMostDerivedProperty(hubInstance, hubType, "Context", callerContext);
        SetMostDerivedProperty(hubInstance, hubType, "Groups", groupManager);

        PropertyInfo? clientsProp = FindMostDerivedProperty(hubType, "Clients");
        if (clientsProp is not null && clientsProp.CanWrite && clientsProp.PropertyType.IsInterface)
        {
            object clientsProxy = FakeHubClientsProxy.Create(clientsProp.PropertyType);
            clientsProp.SetValue(hubInstance, clientsProxy);
        }
    }

    private static PropertyInfo? FindMostDerivedProperty(Type type, string propertyName)
    {
        for (Type? current = type; current is not null && current != typeof(object); current = current.BaseType)
        {
            PropertyInfo? prop = current.GetProperty(
                propertyName,
                BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
            if (prop is not null)
            {
                return prop;
            }
        }

        return null;
    }

    private static void SetMostDerivedProperty(object instance, Type type, string propertyName, object value)
    {
        PropertyInfo? prop = FindMostDerivedProperty(type, propertyName);
        if (prop is not null && prop.CanWrite && prop.PropertyType.IsAssignableFrom(value.GetType()))
        {
            prop.SetValue(instance, value);
        }
    }

    private static ClaimsPrincipal BuildTenantACallerPrincipal(string userId, string tenantAId, string tenantAIdentifier)
    {
        List<Claim> claims =
        [
            new("sub", userId),
            new(ClaimTypes.NameIdentifier, userId),
            new(ClaimTypes.Name, userId),
            new("tenant_id", tenantAId),
            new("tenant", tenantAId),
            new("site_code", tenantAIdentifier)
        ];

        ClaimsIdentity identity = new(claims, authenticationType: "SecurityProbeAuth");
        return new ClaimsPrincipal(identity);
    }

    private static (object?[] Args, string CrossTenantArgDisplay) BuildCrossTenantMethodArguments(
        MethodInfo method,
        string tenantBId,
        string tenantBIdentifier,
        CancellationToken ct)
    {
        ParameterInfo[] parameters = method.GetParameters();
        object?[] args = new object?[parameters.Length];
        string primaryDisplay = tenantBIdentifier;

        for (int i = 0; i < parameters.Length; i++)
        {
            ParameterInfo parameter = parameters[i];
            Type effectiveType = Nullable.GetUnderlyingType(parameter.ParameterType) ?? parameter.ParameterType;
            string paramName = parameter.Name ?? string.Empty;

            if (effectiveType == typeof(CancellationToken))
            {
                args[i] = ct;
            }
            else if (effectiveType == typeof(string))
            {
                bool prefersGuidTenantId = paramName.EndsWith("id", StringComparison.OrdinalIgnoreCase)
                    && !paramName.Contains("identifier", StringComparison.OrdinalIgnoreCase);

                string value = prefersGuidTenantId ? tenantBId : tenantBIdentifier;
                args[i] = value;
                primaryDisplay = value;
            }
            else if (effectiveType == typeof(Guid))
            {
                Guid guidValue = Guid.TryParse(tenantBId, out Guid parsed)
                    ? parsed
                    : Guid.Parse("22222222-2222-4222-8222-222222222222");
                args[i] = guidValue;
                primaryDisplay = guidValue.ToString("D");
            }
            else if (effectiveType == typeof(int))
            {
                args[i] = 2;
            }
            else if (effectiveType == typeof(long))
            {
                args[i] = 2L;
            }
            else if (effectiveType == typeof(bool))
            {
                args[i] = true;
            }
        }

        return (args, primaryDisplay);
    }

    private static (string TenantAId, string TenantAIdentifier, string TenantBId, string TenantBIdentifier) ResolveTenantCoordinates(
        IConfiguration? config,
        string defaultTenantA,
        string defaultTenantB)
    {
        List<(string? Id, string? Identifier)> configured = [];

        if (config is not null)
        {
            try
            {
                Queue<(IConfigurationSection Section, int Depth)> queue = new();
                foreach (IConfigurationSection root in config.GetChildren())
                {
                    queue.Enqueue((root, 0));
                }

                while (queue.Count > 0)
                {
                    (IConfigurationSection current, int depth) = queue.Dequeue();
                    if (depth > 6)
                    {
                        continue;
                    }

                    if (string.Equals(current.Key, "Tenants", StringComparison.OrdinalIgnoreCase))
                    {
                        foreach (IConfigurationSection child in current.GetChildren())
                        {
                            string? id = FirstNonEmpty(child["Id"], child["TenantId"]);
                            string? identifier = FirstNonEmpty(child["Identifier"], child["SiteCode"], child["Code"], child["TerminalCode"], child["Name"]);
                            if (!string.IsNullOrWhiteSpace(id) || !string.IsNullOrWhiteSpace(identifier))
                            {
                                configured.Add((id, identifier));
                            }
                        }

                        continue;
                    }

                    foreach (IConfigurationSection child in current.GetChildren())
                    {
                        queue.Enqueue((child, depth + 1));
                    }
                }
            }
            catch (Exception ex)
            {
                NullLogger.Instance.LogDebug(
                    ex,
                    "[SignalRHubAuthorizationProbe] Failed scanning IConfiguration for tenant definitions: {Message}",
                    ex.Message);
            }
        }

        string tenantAId = FirstNonEmpty(configured.ElementAtOrDefault(0).Id, configured.ElementAtOrDefault(0).Identifier, defaultTenantA, "tenant-a") ?? "tenant-a";
        string tenantAIdentifier = FirstNonEmpty(configured.ElementAtOrDefault(0).Identifier, configured.ElementAtOrDefault(0).Id, defaultTenantA, "tenant-a") ?? "tenant-a";

        (string? Id, string? Identifier) second = configured.FirstOrDefault(t =>
            !string.Equals(t.Id, tenantAId, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(t.Identifier, tenantAIdentifier, StringComparison.OrdinalIgnoreCase));

        string tenantBId = FirstNonEmpty(second.Id, second.Identifier, defaultTenantB, "tenant-b") ?? "tenant-b";
        string tenantBIdentifier = FirstNonEmpty(second.Identifier, second.Id, defaultTenantB, "tenant-b") ?? "tenant-b";

        if (string.Equals(tenantBId, tenantAId, StringComparison.OrdinalIgnoreCase))
        {
            tenantBId = "tenant-b-cross-probe";
        }

        if (string.Equals(tenantBIdentifier, tenantAIdentifier, StringComparison.OrdinalIgnoreCase))
        {
            tenantBIdentifier = "tenant-b-cross-probe";
        }

        return (tenantAId, tenantAIdentifier, tenantBId, tenantBIdentifier);
    }

    private static bool ContainsToken(string haystack, string token)
    {
        return !string.IsNullOrWhiteSpace(haystack)
            && !string.IsNullOrWhiteSpace(token)
            && haystack.Contains(token, StringComparison.OrdinalIgnoreCase);
    }

    private static string? FirstNonEmpty(params string?[] candidates)
    {
        foreach (string? candidate in candidates)
        {
            if (!string.IsNullOrWhiteSpace(candidate))
            {
                return candidate.Trim();
            }
        }

        return null;
    }

    private static bool InheritsFromSignalRHub(Type type)
    {
        for (Type? current = type.BaseType; current is not null && current != typeof(object); current = current.BaseType)
        {
            if (IsSignalRHubBaseType(current))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsSignalRHubBaseType(Type type)
    {
        string? fullName = type.IsGenericType ? type.GetGenericTypeDefinition().FullName : type.FullName;
        return string.Equals(fullName, SignalRHubBaseFullName, StringComparison.Ordinal)
            || string.Equals(fullName, SignalRGenericHubBaseFullName, StringComparison.Ordinal);
    }

    private static string FormatRootException(Exception ex)
    {
        Exception root = ex;
        while (root.InnerException is not null)
        {
            root = root.InnerException;
        }

        string message = root.Message ?? string.Empty;
        string truncated = message.Length <= 200 ? message : message[..200] + "...";
        return ReferenceEquals(root, ex)
            ? $"{ex.GetType().Name}: {truncated}"
            : $"{ex.GetType().Name} -> {root.GetType().Name}: {truncated}";
    }

    private static List<HubRouteCandidate> DiscoverMappedHubs(IServiceProvider serviceProvider)
    {
        IEnumerable<EndpointDataSource> dataSources = serviceProvider.GetServices<EndpointDataSource>();
        Dictionary<string, HubRouteCandidate> byBaseRoute = new(StringComparer.OrdinalIgnoreCase);

        foreach (EndpointDataSource dataSource in dataSources)
        {
            foreach (Endpoint endpoint in dataSource.Endpoints)
            {
                if (endpoint is not RouteEndpoint routeEndpoint)
                {
                    continue;
                }

                if (!TryExtractHubType(routeEndpoint, out Type? hubType))
                {
                    continue;
                }

                string baseRoute = NormalizeHubBaseRoute(routeEndpoint.RoutePattern.RawText ?? "/");
                if (!byBaseRoute.TryGetValue(baseRoute, out HubRouteCandidate? candidate))
                {
                    candidate = new HubRouteCandidate(baseRoute, hubType);
                    byBaseRoute[baseRoute] = candidate;
                }
                else if (candidate.HubType is null && hubType is not null)
                {
                    candidate.HubType = hubType;
                }

                candidate.Endpoints.Add(routeEndpoint);
            }
        }

        return byBaseRoute.Values
            .OrderBy(static c => c.BaseRoute, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static bool TryExtractHubType(RouteEndpoint routeEndpoint, out Type? hubType)
    {
        hubType = null;
        foreach (object metadata in routeEndpoint.Metadata)
        {
            Type metadataType = metadata.GetType();
            if (string.Equals(metadataType.FullName, SignalRHubMetadataFullName, StringComparison.Ordinal))
            {
                PropertyInfo? hubTypeProp = metadataType.GetProperty(
                    "HubType",
                    BindingFlags.Public | BindingFlags.Instance);
                hubType = hubTypeProp?.GetValue(metadata) as Type;
                return true;
            }
        }

        return false;
    }

    private static string NormalizeHubBaseRoute(string rawRoute)
    {
        string normalized = rawRoute.Trim();
        if (!normalized.StartsWith('/'))
        {
            normalized = "/" + normalized;
        }

        if (normalized.Length > 1)
        {
            normalized = normalized.TrimEnd('/');
        }

        const string negotiateSuffix = "/negotiate";
        if (normalized.EndsWith(negotiateSuffix, StringComparison.OrdinalIgnoreCase))
        {
            normalized = normalized[..^negotiateSuffix.Length];
            if (string.IsNullOrEmpty(normalized))
            {
                normalized = "/";
            }
        }

        return normalized;
    }

    private static string BuildNegotiateUrl(string baseRoute)
    {
        string prefix = string.Equals(baseRoute, "/", StringComparison.Ordinal)
            ? string.Empty
            : baseRoute.TrimEnd('/');
        return $"{prefix}/negotiate?negotiateVersion=1";
    }

    private static bool HasPublicEndpointDeclaration(HubRouteCandidate hub)
    {
        if (hub.HubType is not null && HasPublicEndpointAttribute(hub.HubType.GetCustomAttributes(inherit: true)))
        {
            return true;
        }

        foreach (RouteEndpoint endpoint in hub.Endpoints)
        {
            if (HasPublicEndpointAttribute(endpoint.Metadata))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasPublicEndpointAttribute(IEnumerable<object> items)
    {
        foreach (object item in items)
        {
            if (item is MPublicEndpointAttribute
                || string.Equals(item.GetType().Name, nameof(MPublicEndpointAttribute), StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasStaticAuthorizationGate(
        HubRouteCandidate hub,
        MuonroiSecurityTestOptions? options)
    {
        List<object> allMetadata = [];
        if (hub.HubType is not null)
        {
            allMetadata.AddRange(hub.HubType.GetCustomAttributes(inherit: true));
        }

        foreach (RouteEndpoint endpoint in hub.Endpoints)
        {
            allMetadata.AddRange(endpoint.Metadata);
        }

        bool hasAllowAnonymous = allMetadata.Any(static m => m is IAllowAnonymous);
        if (hasAllowAnonymous)
        {
            return false;
        }

        if (allMetadata.Any(static m => m is IAuthorizeData))
        {
            return true;
        }

        if (options is not null)
        {
            if (options.RecognizedAuthAttributeNames.Count > 0)
            {
                foreach (object item in allMetadata)
                {
                    if (MatchesRecognizedAuthName(item.GetType(), options.RecognizedAuthAttributeNames))
                    {
                        return true;
                    }
                }
            }

            if (options.GlobalAuthMiddlewareEnabled)
            {
                return true;
            }
        }

        return false;
    }

    private static bool MatchesRecognizedAuthName(Type candidateType, ISet<string> recognizedNames)
    {
        for (Type? current = candidateType; current is not null && current != typeof(object); current = current.BaseType)
        {
            if (!string.IsNullOrWhiteSpace(current.FullName) && recognizedNames.Contains(current.FullName))
            {
                return true;
            }

            if (recognizedNames.Contains(current.Name))
            {
                return true;
            }

            if (current.Name.EndsWith("Attribute", StringComparison.Ordinal)
                && current.Name.Length > "Attribute".Length)
            {
                string withoutSuffix = current.Name[..^"Attribute".Length];
                if (recognizedNames.Contains(withoutSuffix))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private sealed class HubRouteCandidate(string baseRoute, Type? hubType)
    {
        public string BaseRoute { get; } = baseRoute;

        public Type? HubType { get; set; } = hubType;

        public List<RouteEndpoint> Endpoints { get; } = [];
    }

    private sealed record HubMethodCandidate(MethodInfo Method, string HubMethodName);

    private sealed class ProbeHubCallerContext(
        string connectionId,
        string? userIdentifier,
        ClaimsPrincipal user,
        CancellationToken connectionAborted) : HubCallerContext
    {
        private readonly Dictionary<object, object?> _items = [];
        private readonly FeatureCollection _features = new();

        public override string ConnectionId { get; } = connectionId;

        public override string? UserIdentifier { get; } = userIdentifier;

        public override ClaimsPrincipal? User { get; } = user;

        public override IDictionary<object, object?> Items => _items;

        public override IFeatureCollection Features => _features;

        public override CancellationToken ConnectionAborted { get; } = connectionAborted;

        public override void Abort()
        {
        }
    }

    private sealed class RecordingGroupManager : IGroupManager
    {
        public List<string> AddedGroups { get; } = [];

        public List<string> RemovedGroups { get; } = [];

        public Task AddToGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default)
        {
            AddedGroups.Add(groupName);
            return Task.CompletedTask;
        }

        public Task RemoveFromGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default)
        {
            RemovedGroups.Add(groupName);
            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// Pure-BCL <see cref="DispatchProxy"/> implementing <see cref="IHubCallerClients"/> and
    /// strongly-typed <c>IHubCallerClients&lt;TClient&gt;</c> safely during in-process SignalR hub method probes.
    /// </summary>
    [SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation.")]
    public class FakeHubClientsProxy : DispatchProxy
    {
        internal static object Create(Type clientsInterface)
        {
            MethodInfo rawCreate = typeof(DispatchProxy).GetMethod(nameof(Create), Type.EmptyTypes)
                ?? throw new InvalidOperationException("DispatchProxy.Create was not found.");
            MethodInfo createMethod = rawCreate.MakeGenericMethod(clientsInterface, typeof(FakeHubClientsProxy));
            return createMethod.Invoke(null, null)
                ?? throw new InvalidOperationException($"DispatchProxy.Create returned null for '{clientsInterface.FullName}'.");
        }

        /// <inheritdoc />
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod is null)
            {
                return null;
            }

            Type returnType = targetMethod.ReturnType;
            if (returnType == typeof(Task))
            {
                return Task.CompletedTask;
            }

            if (returnType.IsInterface)
            {
                return Create(returnType);
            }

            if (returnType.IsValueType)
            {
                return Activator.CreateInstance(returnType);
            }

            return null;
        }
    }
}
