using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Runtime;

/// <summary>
/// Result of evaluating whether an HTTP response is an authentication/authorization refusal delivered via
/// redirect (3xx) or a followed redirect / inline render of the application's login page (200 HTML).
/// </summary>
public readonly record struct AuthRedirectRefusalResult(
    bool IsRefused,
    string? Reason,
    string? Details);

/// <summary>
/// Detects cookie/OIDC/MVC authentication refusals delivered as 3xx redirects to a login or challenge URL,
/// 200 responses after a followed redirect to a login URL, or 200 HTML responses matching the application's
/// anonymous login page baseline (Aspect 4 / A4-1).
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation.")]
[SuppressMessage("Muonroi.CodeStandards", "MSTD0003", Justification = "Standalone OSS SecurityTesting package uses Microsoft.Extensions.Logging.ILogger directly with zero Muonroi.Logging dependency.")]
public static partial class AuthRedirectRefusalDetector
{
    internal const string LoginBaselinesPropertyKey = "Muonroi.SecurityTesting.AnonymousLoginPageBaselines";

    private static readonly string[] AuthChallengePathSegments =
    [
        "login",
        "log-in",
        "logon",
        "signin",
        "sign-in",
        "sign_in",
        "accessdenied",
        "access-denied",
        "access_denied",
        "authorize",
        "challenge",
        "authenticate",
        "sso"
    ];

    private static readonly string[] AuthChallengeQueryMarkers =
    [
        "returnurl=",
        "return_url=",
        "redirect_uri=",
        "redirecturl=",
        "redirect=",
        "continue=",
        "next="
    ];

    private static readonly string[] DefaultCandidateLoginPaths =
    [
        "/login",
        "/account/login",
        "/identity/account/login",
        "/signin",
        "/auth/login",
        "/users/login"
    ];

    private sealed record LoginPageFingerprint(
        string Route,
        string NormalizedBodySha256,
        string? NormalizedTitle,
        bool HasPasswordInput);

    [GeneratedRegex(@"<title[^>]*>(?<title>.*?)</title>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex HtmlTitleRegex();

    [GeneratedRegex(@"<input\b[^>]*\btype\s*=\s*[""']?password[""']?[^>]*>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex PasswordInputRegex();

    [GeneratedRegex(@"<input\b[^>]*\bname\s*=\s*[""']?(__RequestVerificationToken|csrf|_csrf|xsrf|antiforgery|state|nonce)[""']?[^>]*>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex AntiForgeryInputRegex();

    [GeneratedRegex(@"value\s*=\s*""[^""]*""|value\s*=\s*'[^']*'", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex HtmlValueAttributeRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="statusCode"/> is a 3xx redirect pointing to a
    /// login, sign-in, access-denied, or OAuth/OIDC challenge URL.
    /// </summary>
    public static bool IsAuthChallengeRedirect(
        int statusCode,
        string? locationHeader,
        out string? matchedLocation)
    {
        matchedLocation = null;
        if (statusCode is not (301 or 302 or 303 or 307 or 308))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(locationHeader))
        {
            return false;
        }

        string trimmed = locationHeader.Trim();
        if (LooksLikeAuthChallengeUrl(trimmed))
        {
            matchedLocation = trimmed;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Returns <see langword="true"/> when an HTTP 2xx response came from a followed redirect whose final
    /// <see cref="HttpRequestMessage.RequestUri"/> differs from the originally requested path and points to
    /// a login, sign-in, access-denied, or OAuth/OIDC challenge URL.
    /// </summary>
    public static bool IsFollowedRedirectToLogin(
        int statusCode,
        string? requestedUri,
        Uri? finalRequestUri,
        out string? finalUriText)
    {
        finalUriText = null;
        if (statusCode is not (>= 200 and < 300) || finalRequestUri is null)
        {
            return false;
        }

        string finalPathAndQuery = finalRequestUri.IsAbsoluteUri
            ? finalRequestUri.PathAndQuery
            : finalRequestUri.OriginalString;
        string finalPath = ExtractNormalizedPath(finalPathAndQuery);
        string requestedPath = ExtractNormalizedPath(requestedUri);

        if (string.IsNullOrWhiteSpace(finalPath))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(requestedPath)
            && string.Equals(finalPath, requestedPath, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (LooksLikeAuthChallengeUrl(finalPathAndQuery))
        {
            finalUriText = finalPathAndQuery;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Evaluates an <see cref="HttpResponseMessage"/> for all three A4-1 refusal signals:
    /// 3xx auth challenge redirect, followed redirect to login URL, or 200 HTML matching the app's
    /// anonymous login page baseline.
    /// </summary>
    public static Task<AuthRedirectRefusalResult> EvaluateAsync(
        HttpClient client,
        ISecurityTestHostContext? hostContext,
        MApiSecurityGraph? graph,
        HttpResponseMessage response,
        string? requestedUri,
        string? responseBody,
        ILogger? logger = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(response);

        int statusCode = (int)response.StatusCode;
        string? location = response.Headers.Location?.OriginalString;
        if (string.IsNullOrWhiteSpace(location)
            && response.Headers.TryGetValues("Location", out IEnumerable<string>? values))
        {
            location = values.FirstOrDefault(static v => !string.IsNullOrWhiteSpace(v));
        }

        return EvaluateResponsePartsAsync(
            client,
            hostContext,
            graph,
            statusCode,
            location,
            requestedUri,
            response.RequestMessage?.RequestUri,
            response.Content?.Headers.ContentType?.MediaType,
            responseBody,
            logger,
            cancellationToken);
    }

    /// <summary>
    /// Evaluates already-read HTTP response parts for all three A4-1 refusal signals.
    /// </summary>
    public static async Task<AuthRedirectRefusalResult> EvaluateResponsePartsAsync(
        HttpClient client,
        ISecurityTestHostContext? hostContext,
        MApiSecurityGraph? graph,
        int statusCode,
        string? locationHeader,
        string? requestedUri,
        Uri? finalRequestUri,
        string? mediaType,
        string? responseBody,
        ILogger? logger = null,
        CancellationToken cancellationToken = default)
    {
        if (IsAuthChallengeRedirect(statusCode, locationHeader, out string? matchedLocation))
        {
            return new AuthRedirectRefusalResult(
                IsRefused: true,
                Reason: "AuthChallengeRedirect",
                Details: $"Status={statusCode}; RedirectLocation={matchedLocation}");
        }

        if (IsFollowedRedirectToLogin(statusCode, requestedUri, finalRequestUri, out string? finalUriText))
        {
            return new AuthRedirectRefusalResult(
                IsRefused: true,
                Reason: "FollowedRedirectToLogin",
                Details: $"Status={statusCode}; RequestedUri={requestedUri ?? "unknown"}; FinalUri={finalUriText}");
        }

        if (statusCode is >= 200 and < 300
            && !string.IsNullOrWhiteSpace(responseBody)
            && IsHtmlLikeResponse(mediaType, responseBody))
        {
            // Never treat the login route itself as a redirected login refusal when explicitly probing a login endpoint.
            if (LooksLikeAuthChallengeUrl(requestedUri))
            {
                return default;
            }

            IReadOnlyList<LoginPageFingerprint> baselines = await GetOrCaptureLoginPageBaselinesAsync(
                client,
                hostContext,
                graph,
                logger,
                cancellationToken).ConfigureAwait(false);

            if (baselines.Count > 0 && TryMatchLoginPageBaseline(responseBody, baselines, out LoginPageFingerprint? matched) && matched is not null)
            {
                return new AuthRedirectRefusalResult(
                    IsRefused: true,
                    Reason: "LoginPageHtmlResponse",
                    Details: $"Status={statusCode}; MatchedLoginRoute={matched.Route}; Title={matched.NormalizedTitle ?? "none"}");
            }
        }

        return default;
    }

    internal static bool LooksLikeAuthChallengeUrl(string? uriText)
    {
        if (string.IsNullOrWhiteSpace(uriText))
        {
            return false;
        }

        string trimmed = uriText.Trim();
        string pathAndQuery = trimmed;
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? absUri))
        {
            pathAndQuery = absUri.PathAndQuery;
        }

        int queryIdx = pathAndQuery.IndexOf('?', StringComparison.Ordinal);
        string path = queryIdx >= 0 ? pathAndQuery[..queryIdx] : pathAndQuery;
        string query = queryIdx >= 0 ? pathAndQuery[(queryIdx + 1)..] : string.Empty;

        string[] segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        foreach (string rawSeg in segments)
        {
            string seg = Uri.UnescapeDataString(rawSeg).Trim();
            foreach (string marker in AuthChallengePathSegments)
            {
                if (string.Equals(seg, marker, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(query))
        {
            foreach (string queryMarker in AuthChallengeQueryMarkers)
            {
                if (query.Contains(queryMarker, StringComparison.OrdinalIgnoreCase))
                {
                    // ReturnUrl / redirect_uri on a path mentioning auth/account/identity/connect/oauth/oidc
                    if (path.Contains("account", StringComparison.OrdinalIgnoreCase)
                        || path.Contains("auth", StringComparison.OrdinalIgnoreCase)
                        || path.Contains("identity", StringComparison.OrdinalIgnoreCase)
                        || path.Contains("connect", StringComparison.OrdinalIgnoreCase)
                        || path.Contains("oauth", StringComparison.OrdinalIgnoreCase)
                        || path.Contains("oidc", StringComparison.OrdinalIgnoreCase)
                        || path.Contains("login", StringComparison.OrdinalIgnoreCase)
                        || path.Contains("signin", StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private static async Task<IReadOnlyList<LoginPageFingerprint>> GetOrCaptureLoginPageBaselinesAsync(
        HttpClient client,
        ISecurityTestHostContext? hostContext,
        MApiSecurityGraph? graph,
        ILogger? logger,
        CancellationToken cancellationToken)
    {
        if (hostContext is not null
            && hostContext.Properties.TryGetValue(LoginBaselinesPropertyKey, out object? cachedObj)
            && cachedObj is IReadOnlyList<LoginPageFingerprint> cached)
        {
            return cached;
        }

        List<string> candidateRoutes = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);

        if (graph is not null)
        {
            foreach (MApiSecurityEndpointNode ep in graph.Endpoints)
            {
                if (!string.Equals(ep.Transport.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string route = ep.Transport.RouteTemplate ?? string.Empty;
                if (string.IsNullOrWhiteSpace(route) || route.Contains('{', StringComparison.Ordinal))
                {
                    continue;
                }

                string normalized = route.StartsWith('/') ? route : "/" + route;
                if (LooksLikeAuthChallengeUrl(normalized) && seen.Add(normalized))
                {
                    candidateRoutes.Add(normalized);
                }
            }
        }

        foreach (string defaultPath in DefaultCandidateLoginPaths)
        {
            if (seen.Add(defaultPath))
            {
                candidateRoutes.Add(defaultPath);
            }
        }

        List<LoginPageFingerprint> captured = [];
        HashSet<string> seenHashes = new(StringComparer.Ordinal);

        foreach (string route in candidateRoutes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using HttpRequestMessage req = new(HttpMethod.Get, route);
                using HttpResponseMessage resp = await client.SendAsync(req, cancellationToken).ConfigureAwait(false);
                if ((int)resp.StatusCode is not (>= 200 and < 300))
                {
                    continue;
                }

                string? mediaType = resp.Content?.Headers.ContentType?.MediaType;
                string body = resp.Content is not null
                    ? await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false)
                    : string.Empty;
                if (!IsHtmlLikeResponse(mediaType, body))
                {
                    continue;
                }

                LoginPageFingerprint fp = ComputeLoginPageFingerprint(route, body);
                if (seenHashes.Add(fp.NormalizedBodySha256))
                {
                    captured.Add(fp);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger?.LogDebug(
                    "[AuthRedirectRefusalDetector] Anonymous login baseline probe for '{Route}' failed: {Message}",
                    route,
                    ex.Message);
            }
        }

        IReadOnlyList<LoginPageFingerprint> result = captured.AsReadOnly();
        if (hostContext is not null)
        {
            hostContext.Properties[LoginBaselinesPropertyKey] = result;
        }

        return result;
    }

    private static bool TryMatchLoginPageBaseline(
        string responseBody,
        IReadOnlyList<LoginPageFingerprint> baselines,
        out LoginPageFingerprint? matched)
    {
        matched = null;
        LoginPageFingerprint candidate = ComputeLoginPageFingerprint(string.Empty, responseBody);

        foreach (LoginPageFingerprint baseline in baselines)
        {
            if (string.Equals(candidate.NormalizedBodySha256, baseline.NormalizedBodySha256, StringComparison.Ordinal))
            {
                matched = baseline;
                return true;
            }

            if (candidate.HasPasswordInput
                && baseline.HasPasswordInput
                && !string.IsNullOrWhiteSpace(candidate.NormalizedTitle)
                && string.Equals(candidate.NormalizedTitle, baseline.NormalizedTitle, StringComparison.OrdinalIgnoreCase))
            {
                matched = baseline;
                return true;
            }
        }

        return false;
    }

    private static LoginPageFingerprint ComputeLoginPageFingerprint(string route, string htmlBody)
    {
        string? title = null;
        Match titleMatch = HtmlTitleRegex().Match(htmlBody);
        if (titleMatch.Success)
        {
            string rawTitle = WhitespaceRegex().Replace(titleMatch.Groups["title"].Value, " ").Trim();
            if (!string.IsNullOrWhiteSpace(rawTitle))
            {
                title = rawTitle;
            }
        }

        bool hasPasswordInput = PasswordInputRegex().IsMatch(htmlBody);

        // Strip dynamic anti-forgery hidden inputs and ReturnUrl query values so identical login pages
        // rendered for different target routes hash identically.
        string scrubbed = AntiForgeryInputRegex().Replace(htmlBody, static m =>
            HtmlValueAttributeRegex().Replace(m.Value, "value=\"\""));
        scrubbed = Regex.Replace(
            scrubbed,
            @"(returnurl|return_url|redirect_uri)=[^""'&\s<>]*",
            "$1=",
            RegexOptions.IgnoreCase);
        string normalized = WhitespaceRegex().Replace(scrubbed, " ").Trim();
        string sha256 = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)));

        return new LoginPageFingerprint(route, sha256, title, hasPasswordInput);
    }

    private static bool IsHtmlLikeResponse(string? mediaType, string? responseBody)
    {
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(mediaType))
        {
            if (mediaType.Contains("html", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return false;
        }

        string trimmed = responseBody.TrimStart();
        return trimmed.StartsWith("<!DOCTYPE html", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("<html", StringComparison.OrdinalIgnoreCase);
    }

    private static string ExtractNormalizedPath(string? uriText)
    {
        if (string.IsNullOrWhiteSpace(uriText))
        {
            return string.Empty;
        }

        string trimmed = uriText.Trim();
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? abs))
        {
            trimmed = abs.AbsolutePath;
        }
        else
        {
            int q = trimmed.IndexOf('?', StringComparison.Ordinal);
            if (q >= 0)
            {
                trimmed = trimmed[..q];
            }
        }

        return "/" + trimmed.Trim('/');
    }
}
