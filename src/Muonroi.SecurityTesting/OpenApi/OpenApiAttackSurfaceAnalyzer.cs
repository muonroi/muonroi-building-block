namespace Muonroi.SecurityTesting.OpenApi;

/// <summary>
/// Pure in-memory static analyzer for OpenAPI 3.x and Swagger 2.0 JSON specifications.
/// Never performs outbound HTTP requests (zero SSRF surface) and maps discovered operations,
/// parameters, and <c>$ref</c> request schemas onto canonical <see cref="MSecurityRuleIds"/>
/// (<c>MSEC001</c>, <c>MSEC003</c>, <c>MSEC005</c>, <c>MSEC102</c>, <c>MSEC103</c>, <c>MSEC104</c>,
/// <c>MSEC106</c>, <c>MSEC201</c>, <c>MSEC206</c>).
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone OSS SecurityTesting package uses standard .NET argument/format validation.")]
public static partial class OpenApiAttackSurfaceAnalyzer
{
    private static readonly string[] HttpMethods = ["get", "post", "put", "patch", "delete", "head", "options"];
    private static readonly string[] PaginationParamNames = ["take", "limit", "pagesize", "page_size", "size", "perpage", "per_page", "top", "count"];
    private static readonly string[] PublicInfraPathHints = ["/health", "/ready", "/live", "/ping", "/public", "/metrics", "/swagger", "/openapi"];

    [GeneratedRegex(@"\{[^}]+\}")]
    private static partial Regex RouteParamRegex();

    [GeneratedRegex(@"(^|/)(login|signin|sign-in|register|signup|sign-up|oauth|token|check-otp|check_otp|verify-otp|verify_otp|otp|forgot-password|forgot_password|reset-password|reset_password|verify-email|verify_email)(/|$)", RegexOptions.IgnoreCase)]
    private static partial Regex AuthEntryPathRegex();

    [GeneratedRegex(@"(^|/)(admin|manage|internal|tenants|audit|roles|permissions|impersonat[a-z]*|secrets|system)(/|$)", RegexOptions.IgnoreCase)]
    private static partial Regex AdminSegmentRegex();

    [GeneratedRegex(@"(^|/)users/\{[^}]+\}", RegexOptions.IgnoreCase)]
    private static partial Regex AdminUsersItemRegex();

    [GeneratedRegex(@"(billing|payment|checkout|order|return[_-]?order|transfer|withdraw|refund|coupon|voucher|promo|redeem|credit|quota|change[_-]?plan|wallet|balance|claim|points|gift[_-]?card|top[_-]?up)", RegexOptions.IgnoreCase)]
    private static partial Regex MoneyOrRacePathRegex();

    /// <summary>
    /// Statically analyzes an OpenAPI 3.x or Swagger 2.0 JSON document completely in memory
    /// and returns per-endpoint OWASP API Top 10 / MSEC risk targets plus a tailored xUnit test scaffold.
    /// </summary>
    /// <param name="openApiJson">Raw OpenAPI 3.x or Swagger 2.0 JSON text.</param>
    /// <param name="options">Optional analysis and code-generation options.</param>
    /// <returns>The consolidated <see cref="OpenApiAttackSurfaceReport"/>.</returns>
    public static OpenApiAttackSurfaceReport Analyze(string openApiJson, OpenApiAnalysisOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(openApiJson);
        OpenApiAnalysisOptions cfg = options ?? new OpenApiAnalysisOptions();
        int maxOps = Math.Clamp(cfg.MaxOperations, 1, 2000);

        using JsonDocument doc = JsonDocument.Parse(openApiJson);
        JsonElement root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new FormatException("OpenAPI JSON root must be a JSON object.");
        }

        string specVersion = ReadString(root, "openapi") ?? ReadString(root, "swagger") ?? "3.0";
        if (!root.TryGetProperty("paths", out JsonElement pathsEl) || pathsEl.ValueKind != JsonValueKind.Object)
        {
            throw new FormatException("OpenAPI document is missing the required 'paths' object.");
        }

        string apiTitle = "TargetApi";
        string apiVersion = "1.0.0";
        if (root.TryGetProperty("info", out JsonElement infoEl) && infoEl.ValueKind == JsonValueKind.Object)
        {
            apiTitle = ReadString(infoEl, "title") ?? apiTitle;
            apiVersion = ReadString(infoEl, "version") ?? apiVersion;
        }

        string[] detectedSchemes = ExtractSchemes(root);
        bool hasGlobalSecurity = HasNonEmptySecurityArray(root);
        List<OpenApiEndpointAnalysis> endpoints = [];
        bool truncated = false;

        foreach (JsonProperty pathProp in pathsEl.EnumerateObject())
        {
            if (pathProp.Value.ValueKind != JsonValueKind.Object) continue;
            string route = pathProp.Name;
            foreach (JsonProperty opProp in pathProp.Value.EnumerateObject())
            {
                string methodLower = opProp.Name.ToLowerInvariant();
                if (!HttpMethods.Contains(methodLower) || opProp.Value.ValueKind != JsonValueKind.Object)
                    continue;
                if (endpoints.Count >= maxOps)
                {
                    truncated = true;
                    break;
                }

                endpoints.Add(AnalyzeOperation(root, methodLower.ToUpperInvariant(), route, opProp.Value, hasGlobalSecurity, detectedSchemes));
            }
            if (truncated) break;
        }

        if (endpoints.Count == 0)
        {
            throw new FormatException("OpenAPI document declares no HTTP operations under 'paths'.");
        }

        int authProtected = endpoints.Count(e => e.AuthMode == "Protected");
        int authMissing = endpoints.Count - authProtected;
        int highRisks = endpoints.Sum(e => e.Risks.Count(r => r.Severity is "Critical" or "High"));
        int mediumRisks = endpoints.Sum(e => e.Risks.Count(r => r.Severity == "Medium"));
        int bolaCount = endpoints.Count(e => e.Risks.Any(r => r.RuleId == MSecurityRuleIds.MSEC103));
        int bflaCount = endpoints.Count(e => e.Risks.Any(r => r.RuleId == MSecurityRuleIds.MSEC102));
        int toctouCount = endpoints.Count(e => e.Risks.Any(r => r.RuleId == MSecurityRuleIds.MSEC201));
        int ssrfCount = endpoints.Count(e => e.Risks.Any(r => r.RuleId == MSecurityRuleIds.MSEC106));
        int massAssignCount = endpoints.Count(e => e.Risks.Any(r => r.RuleId == MSecurityRuleIds.MSEC104));
        int authBruteCount = endpoints.Count(e => e.Risks.Any(r => r.RuleId == MSecurityRuleIds.MSEC206));
        int deprecatedCount = endpoints.Count(e => e.Risks.Any(r => r.RuleId == MSecurityRuleIds.MSEC005));

        string generatedCs = OpenApiSecurityTestGenerator.GenerateCSharpTest(
            cfg.ProjectName,
            cfg.EntryPointType,
            apiTitle,
            endpoints);

        return new OpenApiAttackSurfaceReport(
            string.IsNullOrWhiteSpace(specVersion) ? "3.0" : specVersion,
            apiTitle,
            apiVersion,
            endpoints.Count,
            truncated,
            authProtected,
            authMissing,
            highRisks,
            mediumRisks,
            bolaCount,
            bflaCount,
            toctouCount,
            ssrfCount,
            massAssignCount,
            authBruteCount,
            deprecatedCount,
            detectedSchemes,
            endpoints,
            generatedCs);
    }

    private static OpenApiEndpointAnalysis AnalyzeOperation(
        JsonElement root,
        string method,
        string route,
        JsonElement op,
        bool hasGlobalSecurity,
        string[] globalSchemes)
    {
        string summary = ReadString(op, "summary") ?? ReadString(op, "operationId") ?? string.Empty;
        (string authMode, string[] schemes) = ResolveAuth(op, hasGlobalSecurity, globalSchemes);
        string lowerRoute = route.ToLowerInvariant();
        bool isWrite = method is "POST" or "PUT" or "PATCH" or "DELETE";
        bool isAuthEntry = AuthEntryPathRegex().IsMatch(lowerRoute);
        bool looksPublicInfra = PublicInfraPathHints.Any(h => lowerRoute.Contains(h, StringComparison.Ordinal));
        bool looksPublic = looksPublicInfra || isAuthEntry;
        bool isAdmin = IsAdminEndpoint(method, lowerRoute, isAuthEntry);
        bool hasRouteParam = RouteParamRegex().IsMatch(route);
        bool isDeprecated = op.TryGetProperty("deprecated", out JsonElement depEl) && depEl.ValueKind == JsonValueKind.True;
        string archetype = ClassifyArchetype(method, lowerRoute);
        List<OpenApiRiskFlag> risks = [];

        if (authMode != "Protected" && !looksPublic)
        {
            risks.Add(new OpenApiRiskFlag(
                MSecurityRuleIds.MSEC001,
                isWrite ? "High" : "Medium",
                "OSS",
                "API5:2023",
                "Missing authentication requirement",
                "Add [Authorize] / OpenAPI security scheme or explicitly declare [MPublicEndpoint(reason)].",
                []));
        }

        if (isAuthEntry && method is "POST" or "PUT")
        {
            risks.Add(new OpenApiRiskFlag(
                MSecurityRuleIds.MSEC206,
                "High",
                "Enterprise",
                "API2:2023",
                "Authentication / OTP brute-force and missing rate-limit target",
                "Enforce per-IP and per-account rate limits (HTTP 429) or progressive lockout (HTTP 423); Enterprise probes rapid invalid credential/OTP bursts.",
                []));
        }

        if (isDeprecated)
        {
            risks.Add(new OpenApiRiskFlag(
                MSecurityRuleIds.MSEC005,
                "Medium",
                "OSS",
                "API9:2023",
                "Deprecated / Shadow API operation still exposed",
                "Decommission legacy API versions or enforce a Sunset blocking policy to eliminate Shadow APIs.",
                []));
        }

        if (HasUnboundedPagination(op, out IReadOnlyList<string> unboundedParams))
        {
            risks.Add(new OpenApiRiskFlag(
                MSecurityRuleIds.MSEC003,
                "Medium",
                "OSS",
                "API4:2023",
                "Unbounded pagination parameter missing maximum bound",
                "Add [Range(1, 100)] or an OpenAPI maximum constraint to prevent unbounded list queries.",
                unboundedParams));
        }

        if (method is "POST" or "PUT" or "PATCH" && HasUnboundedWriteBody(root, op))
        {
            risks.Add(new OpenApiRiskFlag(
                MSecurityRuleIds.MSEC003,
                "Medium",
                "OSS",
                "API4:2023",
                "Write request body missing length/range bounds",
                "Add [StringLength]/[Range] constraints on DTOs; OSS Boundary Runner fuzzes 30 mutations per endpoint.",
                []));
        }

        if (hasRouteParam && !looksPublic)
        {
            risks.Add(new OpenApiRiskFlag(
                MSecurityRuleIds.MSEC103,
                "High",
                "Enterprise",
                "API1:2023",
                "BOLA / IDOR probe candidate (route ID parameter)",
                "Enterprise 7-Persona probes cross-tenant and cross-owner object access against this route parameter.",
                []));
        }

        if (isAdmin)
        {
            risks.Add(new OpenApiRiskFlag(
                MSecurityRuleIds.MSEC102,
                "High",
                "Enterprise",
                "API5:2023",
                "BFLA / privilege escalation probe candidate",
                "Enterprise 7-Persona probes with zero-permission and standard-user personas to verify admin authorization gates.",
                []));
        }

        SchemaSignals signals = InspectSchemaSignals(root, op);
        AddSchemaDrivenRisks(risks, method, lowerRoute, isWrite, isAdmin, isAuthEntry, signals);

        return new OpenApiEndpointAnalysis($"{method} {route}", method, route, summary, archetype, authMode, isDeprecated, schemes, risks);
    }

    private static bool IsAdminEndpoint(string method, string lowerRoute, bool isAuthEntry)
    {
        if (isAuthEntry) return false;
        if (AdminSegmentRegex().IsMatch(lowerRoute)) return true;
        return method is "PUT" or "PATCH" or "DELETE" or "POST" && AdminUsersItemRegex().IsMatch(lowerRoute);
    }

    private static (string AuthMode, string[] Schemes) ResolveAuth(
        JsonElement op,
        bool hasGlobalSecurity,
        string[] globalSchemes)
    {
        if (op.TryGetProperty("security", out JsonElement sec) && sec.ValueKind == JsonValueKind.Array)
        {
            if (sec.GetArrayLength() == 0) return ("Public", []);
            HashSet<string> names = new(StringComparer.Ordinal);
            bool hasAnonymousOption = false;
            foreach (JsonElement item in sec.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                int count = 0;
                foreach (JsonProperty p in item.EnumerateObject())
                {
                    names.Add(p.Name);
                    count++;
                }
                if (count == 0) hasAnonymousOption = true;
            }
            if (hasAnonymousOption) return (names.Count > 0 ? "Mixed" : "Public", [.. names]);
            return ("Protected", [.. names]);
        }

        return hasGlobalSecurity ? ("Protected", globalSchemes) : ("Missing", []);
    }

    private static string ClassifyArchetype(string method, string lowerRoute) => method switch
    {
        "DELETE" => "Deleter",
        "PUT" or "PATCH" => "Updater",
        "POST" when lowerRoute.Contains("/login", StringComparison.Ordinal)
            || lowerRoute.Contains("/auth", StringComparison.Ordinal)
            || lowerRoute.Contains("/token", StringComparison.Ordinal) => "PrivilegeSession",
        "POST" => "Creator",
        "GET" when lowerRoute.Contains("/export", StringComparison.Ordinal)
            || lowerRoute.Contains("/download", StringComparison.Ordinal)
            || lowerRoute.Contains("/report", StringComparison.Ordinal) => "Exporter",
        _ => "Reader"
    };

    private static string[] ExtractSchemes(JsonElement root)
    {
        HashSet<string> schemes = new(StringComparer.Ordinal);
        if (root.TryGetProperty("components", out JsonElement comp) && comp.ValueKind == JsonValueKind.Object &&
            comp.TryGetProperty("securitySchemes", out JsonElement ss) && ss.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty p in ss.EnumerateObject()) schemes.Add(p.Name);
        }
        if (root.TryGetProperty("securityDefinitions", out JsonElement sd) && sd.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty p in sd.EnumerateObject()) schemes.Add(p.Name);
        }
        return [.. schemes];
    }

    private static bool HasNonEmptySecurityArray(JsonElement root) =>
        root.TryGetProperty("security", out JsonElement sec)
        && sec.ValueKind == JsonValueKind.Array
        && sec.GetArrayLength() > 0;

    private static string? ReadString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out JsonElement el) && el.ValueKind == JsonValueKind.String
            ? el.GetString()
            : null;
}
