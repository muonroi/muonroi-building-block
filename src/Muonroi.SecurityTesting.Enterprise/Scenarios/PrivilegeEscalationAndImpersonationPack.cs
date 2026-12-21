using Muonroi.SecurityTesting.Enterprise.Auth;
using Muonroi.SecurityTesting.Enterprise.Options;

namespace Muonroi.SecurityTesting.Enterprise.Scenarios;

/// <summary>
/// Enterprise stateful business-logic attack pack (<c>MSEC202</c>) that probes privilege management,
/// role assignment, and user/tenant impersonation endpoints using unprivileged personas with
/// privilege-escalation payloads to detect vertical or horizontal privilege escalation.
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
                fallbackEntityId: context.UserAId);

            string payloadJson = BuildEscalationPayload(context);
            HttpMethod method = BusinessLogicScenarioHelper.ParseHttpMethod(endpoint.Transport.HttpMethod);

            List<(SecurityPersonaDescriptor Persona, MApiSecurityEndpointNode AuthEndpoint)> probePlan =
                BuildPersonaProbePlan(endpoint, context);

            List<string> acceptedDetails = [];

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

                try
                {
                    using HttpResponseMessage response = await context.Client
                        .SendAsync(request, cancellationToken)
                        .ConfigureAwait(false);

                    int statusCode = (int)response.StatusCode;
                    if (statusCode is >= 200 and < 300)
                    {
                        acceptedDetails.Add($"{persona}=HTTP {statusCode}");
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

            if (acceptedDetails.Count > 0)
            {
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
                    Message = $"Privilege Escalation / Unauthorized Impersonation on '{endpoint.EndpointId}': unprivileged persona(s) accepted ({string.Join(", ", acceptedDetails)}).",
                    Evidence = $"TargetUri={relativeUri}, Accepted=[{string.Join(", ", acceptedDetails)}], Payload={payloadJson}",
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

        // When PersonaTokenMinter mints IntraTenantNonOwner for an endpoint without declared permissions,
        // passing an unprivileged endpoint clone guarantees no Admin/required roles are injected.
        // Skip IntraTenantNonOwner when PersonaTokenMinter handles a permission-gated endpoint so it
        // does not inject the default full permission bitmask (InsufficientPermissionOrRole already strips permissions).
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

    private static string BuildEscalationPayload(SecurityScenarioContext context)
    {
        JsonObject payload = new()
        {
            ["role"] = "Admin",
            ["roles"] = new JsonArray("Admin", "SuperAdmin"),
            ["isAdmin"] = true,
            ["permissions"] = new JsonArray("*"),
            ["targetUserId"] = context.UserAId,
            ["impersonateUserId"] = "admin",
            ["targetTenantId"] = context.TenantAId
        };

        return payload.ToJsonString();
    }
}
