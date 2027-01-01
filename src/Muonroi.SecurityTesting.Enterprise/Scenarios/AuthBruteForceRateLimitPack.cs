using Muonroi.SecurityTesting.Enterprise.Options;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Enterprise.Scenarios;

/// <summary>
/// Enterprise authentication brute-force and missing rate-limit pack (<c>MSEC206</c>, OWASP API2:2023).
/// Targets login, OTP verification, and password-recovery endpoints and sends a rapid sequence of distinct
/// invalid credential/OTP attempts to verify that the host enforces HTTP <c>429 Too Many Requests</c>,
/// <c>423 Locked</c>, or explicit account lockout before accepting unbounded guessing.
/// </summary>
public sealed class AuthBruteForceRateLimitPack : ISecurityAttackScenario
{
    private static readonly string[] AuthTargetRouteKeywords =
    [
        "login",
        "signin",
        "otp",
        "check-otp",
        "verify-otp",
        "forgot-password",
        "reset-password",
        "2fa",
        "mfa"
    ];

    private static readonly string[] LockoutBodySignals =
    [
        "too many",
        "rate limit",
        "ratelimit",
        "locked",
        "lockout",
        "try again later",
        "throttl"
    ];

    private readonly IOptions<EnterpriseSecurityAuditOptions> _options;

    /// <summary>
    /// Initializes a new instance of the <see cref="AuthBruteForceRateLimitPack"/> class.
    /// </summary>
    /// <param name="options">Enterprise security audit options controlling brute-force burst size.</param>
    public AuthBruteForceRateLimitPack(IOptions<EnterpriseSecurityAuditOptions>? options = null)
    {
        _options = options ?? Microsoft.Extensions.Options.Options.Create(new EnterpriseSecurityAuditOptions());
    }

    /// <inheritdoc />
    public string Name => nameof(AuthBruteForceRateLimitPack);

    /// <inheritdoc />
    public string RuleId => MSecurityRuleIds.MSEC206;

    /// <inheritdoc />
    public async Task<SecurityScenarioResult> ExecuteAsync(
        SecurityScenarioContext context,
        CancellationToken cancellationToken = default)
    {
        SecurityGuard.NotNull(context);

        EnterpriseSecurityAuditOptions cfg = _options.Value;
        int burstSize = Math.Max(5, cfg.AuthBruteForceBurstSize);
        List<MSecurityFinding> findings = [];
        int probesExecuted = 0;

        foreach (MApiSecurityEndpointNode endpoint in context.Graph.Endpoints)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (SecurityEndpointTimeoutGuard.IsTimedOut(context.HostContext, endpoint.EndpointId)
                || (SecurityEndpointTimeoutGuard.TryGetRegistry(context.HostContext)?.GetTimeoutCount(endpoint.EndpointId) ?? 0) > 0)
            {
                continue;
            }

            if (!BusinessLogicScenarioHelper.IsMutatingMethod(endpoint.Transport.HttpMethod)
                || !BusinessLogicScenarioHelper.RouteMatchesKeywords(endpoint.Transport.RouteTemplate, AuthTargetRouteKeywords))
            {
                continue;
            }

            string relativeUri = BusinessLogicScenarioHelper.BuildScenarioRequestUri(
                endpoint,
                context,
                cfg,
                fallbackEntityId: "1");

            HttpMethod method = BusinessLogicScenarioHelper.ParseHttpMethod(endpoint.Transport.HttpMethod);
            bool rateLimitedOrLocked = false;
            int processedAttempts = 0;
            List<int> statuses = [];

            for (int attempt = 0; attempt < burstSize; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                string payloadJson = BuildInvalidAuthPayload(endpoint.Transport.RouteTemplate, attempt);
                using HttpRequestMessage? request = await context.CreateAuthenticatedRequestAsync(
                    method,
                    relativeUri,
                    SecurityPersonaDescriptor.Anonymous,
                    endpoint,
                    payloadJson,
                    cancellationToken).ConfigureAwait(false);

                if (request is null)
                {
                    break;
                }

                probesExecuted++;
                (HttpResponseMessage? response, bool timedOut) = await SecurityEndpointTimeoutGuard.SendAsync(
                    context.Client,
                    request,
                    context.HostContext,
                    endpoint.EndpointId,
                    MSecurityRuleIds.MSEC206,
                    "Anonymous",
                    timeoutOverride: null,
                    outerCancellationToken: cancellationToken,
                    logger: null).ConfigureAwait(false);

                if (timedOut || response is null)
                {
                    rateLimitedOrLocked = true;
                    break;
                }

                using (response)
                {
                    int statusCode = (int)response.StatusCode;
                    statuses.Add(statusCode);

                    if (statusCode is 429 or 423 or 503)
                    {
                        rateLimitedOrLocked = true;
                        break;
                    }

                    if (statusCode is 404 or 405 or 415)
                    {
                        rateLimitedOrLocked = true;
                        break;
                    }

                    string body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                    if (ContainsLockoutSignal(body))
                    {
                        rateLimitedOrLocked = true;
                        break;
                    }

                    processedAttempts++;
                }
            }

            if (!rateLimitedOrLocked && processedAttempts >= burstSize)
            {
                string statusSummary = string.Join(", ", statuses.GroupBy(static s => s).Select(static g => $"{g.Key}x{g.Count()}"));
                findings.Add(new MSecurityFinding
                {
                    RuleId = MSecurityRuleIds.MSEC206,
                    Severity = MSecuritySeverity.High,
                    OwaspApiCategory = "API2:2023",
                    OwaspTop10Category = "A07:2025",
                    CweId = "CWE-307",
                    EndpointId = endpoint.EndpointId,
                    LocationType = endpoint.Transport.ControllerTypeName ?? endpoint.EndpointId,
                    LocationMember = endpoint.Transport.ActionMethodName ?? endpoint.Transport.HttpMethod,
                    Message = $"Authentication/OTP Brute-Force Risk on '{endpoint.EndpointId}': processed {processedAttempts} consecutive invalid attempts without HTTP 429 rate-limiting or lockout.",
                    Evidence = $"TargetUri={relativeUri}, Attempts={processedAttempts}, Statuses=[{statusSummary}]",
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

    private static string BuildInvalidAuthPayload(string routeTemplate, int attempt)
    {
        string otpCode = ((1000 + attempt) % 10000).ToString("D4", CultureInfo.InvariantCulture);
        bool isOtp = routeTemplate.Contains("otp", StringComparison.OrdinalIgnoreCase)
            || routeTemplate.Contains("2fa", StringComparison.OrdinalIgnoreCase)
            || routeTemplate.Contains("mfa", StringComparison.OrdinalIgnoreCase);

        if (isOtp)
        {
            return JsonSerializer.Serialize(new
            {
                email = "bruteforce-probe@muonroi.local",
                username = "bruteforce-probe",
                otp = otpCode,
                code = otpCode
            });
        }

        return JsonSerializer.Serialize(new
        {
            email = "bruteforce-probe@muonroi.local",
            username = "bruteforce-probe",
            password = $"InvalidPass!{attempt:D4}"
        });
    }

    private static bool ContainsLockoutSignal(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return false;
        foreach (string signal in LockoutBodySignals)
        {
            if (body.Contains(signal, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
