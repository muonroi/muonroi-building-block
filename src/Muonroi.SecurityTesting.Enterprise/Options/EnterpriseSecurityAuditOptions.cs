namespace Muonroi.SecurityTesting.Enterprise.Options;

/// <summary>
/// Configuration options governing the commercial Muonroi Enterprise Runtime Security and IAST audit engine.
/// </summary>
public sealed class EnterpriseSecurityAuditOptions
{
    /// <summary>
    /// Gets or sets the baseline owner tenant identifier used during stateful entity seeding and baseline probes.
    /// Defaults to <c>tenant-a</c>.
    /// </summary>
    public string TenantAId { get; set; } = "tenant-a";

    /// <summary>
    /// Gets or sets the cross-tenant attacker tenant identifier used during <c>MSEC103</c> BOLA and <c>MSEC101</c> mismatch probes.
    /// Defaults to <c>tenant-b</c>.
    /// </summary>
    public string TenantBId { get; set; } = "tenant-b";

    /// <summary>
    /// Gets or sets the baseline owner user identifier inside <see cref="TenantAId"/>.
    /// Defaults to <c>user-a</c>.
    /// </summary>
    public string UserAId { get; set; } = "user-a";

    /// <summary>
    /// Gets or sets the secondary attacker user identifier used for cross-tenant (<c>TenantB_UserB</c>)
    /// and intra-tenant non-owner (<c>TenantA_UserB</c>) BOLA probes.
    /// Defaults to <c>user-b</c>.
    /// </summary>
    public string UserBId { get; set; } = "user-b";

    /// <summary>
    /// Gets or sets the default JWT issuer used when the host does not configure a specific <c>ValidIssuer</c>.
    /// </summary>
    public string DefaultJwtIssuer { get; set; } = "muonroi-security-audit";

    /// <summary>
    /// Gets or sets the default JWT audience used when the host does not configure a specific <c>ValidAudience</c>.
    /// </summary>
    public string DefaultJwtAudience { get; set; } = "muonroi-security-audit";

    /// <summary>
    /// Gets or sets the fallback symmetric signing key (minimum 32 ASCII bytes for HS256) used only when the target host
    /// exposes neither an <c>IRsaKeyStore</c> nor a configured <see cref="JwtBearerOptions"/> signing key.
    /// </summary>
    public string FallbackSymmetricKey { get; set; } = "MuonroiEnterpriseSecurityAuditFallbackSigningKey_2026!";

    /// <summary>
    /// Gets or sets the deterministic canary value injected into <c>[MTraceSensitive]</c> properties
    /// to detect <c>MSEC107</c> sensitive data leaks across HTTP responses, logs, traces, and message sinks.
    /// </summary>
    public string SensitiveCanaryValue { get; set; } = "__MUONROI_SENSITIVE_SECRET_991__";

    /// <summary>
    /// Gets or sets a value indicating whether a tamper-evident SHA-256 hash-chained compliance evidence pack
    /// is automatically exported at the end of an Enterprise audit run. Defaults to <see langword="true"/>.
    /// </summary>
    public bool ExportComplianceEvidencePack { get; set; } = true;

    /// <summary>
    /// Gets or sets an optional explicit directory path for writing security compliance evidence packs.
    /// When <see langword="null"/>, defaults to the directory configured in <c>LicenseConfigs.Compliance</c>.
    /// </summary>
    public string? EvidenceOutputDirectory { get; set; }

    /// <summary>
    /// Gets or sets the security audit profile controlling multi-tenant and ecosystem-specific probes.
    /// Defaults to <see cref="SecurityAuditProfile.MuonroiEnterprise"/>.
    /// </summary>
    public SecurityAuditProfile AuditProfile { get; set; } = SecurityAuditProfile.MuonroiEnterprise;

    /// <summary>
    /// Gets or sets an optional custom <see cref="ISecurityAuthAdapter"/> used to authenticate personas
    /// (for example Cookie/Session, API Key, OIDC, or custom authentication schemes).
    /// When <see langword="null"/>, resolves from host context properties, DI, or defaults to
    /// <see cref="Muonroi.SecurityTesting.Enterprise.Auth.PersonaTokenMinter"/>.
    /// </summary>
    public ISecurityAuthAdapter? AuthAdapter { get; set; }

    /// <summary>
    /// Gets or sets the HTTP header name used to transmit tenant identity on outbound security probes.
    /// Defaults to <c>X-Tenant-Id</c>.
    /// </summary>
    public string TenantHeaderName { get; set; } = "X-Tenant-Id";

    /// <summary>
    /// Gets or sets an optional custom JWT claim type emitted alongside standard tenant claims
    /// (for example <c>org_id</c>).
    /// </summary>
    public string? CustomTenantClaimType { get; set; }

    /// <summary>
    /// Gets or sets an optional custom JWT claim type emitted alongside standard role claims
    /// (for example <c>groups</c>).
    /// </summary>
    public string? CustomRoleClaimType { get; set; }

    /// <summary>
    /// Gets or sets an optional custom JWT claim type emitted for permission names
    /// (for example <c>scope</c> or <c>perms</c>).
    /// </summary>
    public string? CustomPermissionClaimType { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether <see cref="Muonroi.SecurityTesting.Enterprise.Auth.PersonaTokenMinter"/>
    /// emits the numeric Muonroi <c>permission</c> bitmask claim. Set to <see langword="false"/> for standard ASP.NET Core
    /// JWT applications that do not use Muonroi permission bitmasks. Defaults to <see langword="true"/>.
    /// </summary>
    public bool EmitMuonroiPermissionBitmask { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether HTTP responses returning <c>Set-Cookie</c> headers are checked
    /// for cookie security hygiene (such as requiring the <c>HttpOnly</c> flag on session/auth cookies).
    /// Defaults to <see langword="true"/>.
    /// </summary>
    public bool EnableCookieSecurityHygieneChecks { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether the built-in Enterprise business-logic attack scenario packs
    /// (<c>MSEC201</c> concurrency race condition, <c>MSEC202</c> privilege escalation and impersonation,
    /// and <c>MSEC204</c> workflow state-machine skipping) execute during an Enterprise audit run.
    /// Defaults to <see langword="true"/>.
    /// </summary>
    public bool EnableBusinessLogicScenarioPacks { get; set; } = true;

    /// <summary>
    /// Gets or sets the number of simultaneous requests launched during a <c>MSEC201</c> concurrency race-condition burst.
    /// Values below <c>2</c> are clamped to <c>2</c> at execution time. Defaults to <c>8</c>.
    /// </summary>
    public int RaceConditionBurstSize { get; set; } = 8;

    /// <summary>
    /// Gets or sets a value indicating whether the <c>MSEC206</c> authentication/OTP brute-force rate-limit pack
    /// (<see cref="Muonroi.SecurityTesting.Enterprise.Scenarios.AuthBruteForceRateLimitPack"/>) executes during
    /// an Enterprise audit run to verify HTTP 429 rate-limiting or lockout on login/OTP endpoints (OWASP API2:2023).
    /// Defaults to <see langword="false"/> for opt-in compatibility with test hosts without rate-limiter middleware.
    /// </summary>
    public bool EnableAuthBruteForcePack { get; set; }

    /// <summary>
    /// Gets or sets the number of consecutive invalid credential/OTP requests sent per auth endpoint
    /// during <c>MSEC206</c> brute-force verification. Values below <c>5</c> are clamped to <c>5</c>.
    /// Defaults to <c>12</c>.
    /// </summary>
    public int AuthBruteForceBurstSize { get; set; } = 12;

    /// <summary>
    /// Gets or sets a value indicating whether the extended Enterprise IAST sink probes
    /// (<c>MSEC108</c> expression/template injection, <c>MSEC109</c> file upload path traversal and dangerous file acceptance,
    /// and <c>MSEC110</c> PDF/HTML rendering SSRF and local file inclusion) execute during an Enterprise audit run.
    /// Defaults to <see langword="true"/>.
    /// </summary>
    public bool EnableExtendedIastSinkProbes { get; set; } = true;

    /// <summary>
    /// Gets the list of additional table-name patterns (case-insensitive substrings, separators
    /// ignored) whose writes are passive log/audit/telemetry journaling rather than substantive
    /// mutations, on top of the built-in Wave 15 patterns (<c>SystemLogs</c>, <c>AuditLogs</c>,
    /// <c>RequestLog*</c>, <c>Journal*</c>, telemetry/observability/inbox/outbox infrastructure,
    /// ...). Merged with the OSS <c>MuonroiSecurityTestOptions</c> patterns when both are
    /// configured. Use this when the application journals requests into a table with a bespoke
    /// name so correctly rejected 401/403/404 probes are not reported as DbWrites mutation leaks.
    /// </summary>
    public IList<string> AdditionalPassiveWriteTablePatterns { get; } = [];

    /// <summary>
    /// Gets the list of exact table names (case-insensitive, schema/quotes ignored) that must
    /// always count as substantive domain state even when they match a built-in passive pattern
    /// (for example an accounting <c>JournalEntries</c> table). These names win over both the
    /// built-in patterns and <see cref="AdditionalPassiveWriteTablePatterns"/>.
    /// </summary>
    public IList<string> SubstantiveWriteTableNames { get; } = [];

    /// <summary>
    /// Gets optional per-endpoint sample JSON request payloads (<c>EndpointId -&gt; JSON body</c>)
    /// used as the baseline request payload for owner baseline capture and Body-ID BOLA probing.
    /// Merged with <see cref="SecurityOwnerBaselineTelemetry.OwnerBaselinePayloadOverridesPropertyKey"/> when both are configured.
    /// </summary>
    public Dictionary<string, string> OwnerBaselinePayloadOverrides { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Gets optional typed disposable Tenant-A entity identifiers keyed by resource family
    /// (for example <c>"admin-role"</c>, <c>"eport-role"</c>, <c>"admin-module"</c>, <c>"article-version"</c>,
    /// <c>"customer"</c>, <c>"user"</c>). Used by payload synthesis, BOLA targeting, and privilege-escalation
    /// probes to populate route and body identifier fields with valid type-matched entities without
    /// substituting unrelated resource IDs.
    /// </summary>
    public Dictionary<string, IReadOnlyList<string>> SeededResourceIds { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Gets or sets a value indicating whether <c>StatefulCrudAttackRunner</c> may insert a single synthetic reference row
    /// into an empty non-tenant read-only EF Core lookup table during baseline catalog harvesting so read-only lookup
    /// endpoints (<c>GET /.../{key}</c>) can be evaluated. Set to <see langword="false"/> to forbid any synthetic DB inserts
    /// during catalog harvesting. Defaults to <see langword="true"/>.
    /// </summary>
    public bool EnableAutoSyntheticEmptyReadOnlyTableSeeding { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether the Runtime Role Matrix (<c>MSEC102</c> sibling-outlier oracle)
    /// executes during an Enterprise audit run to detect policy-gated and custom-authorization privilege outliers
    /// across lower-privileged personas without hardcoded policy or route names. Defaults to <see langword="true"/>.
    /// </summary>
    public bool EnableRuntimeRoleMatrix { get; set; } = true;

    /// <summary>
    /// Gets or sets the maximum number of non-public endpoints evaluated by the Runtime Role Matrix per run.
    /// Endpoints beyond this cap are explicitly recorded as <c>NotEvaluated</c> (<c>RoleMatrixEndpointCapExceeded</c>).
    /// Defaults to <c>600</c>.
    /// </summary>
    public int MaxRoleMatrixEndpoints { get; set; } = 600;

    /// <summary>
    /// Gets or sets an optional per-request HTTP timeout override for Enterprise attack runners, business-logic packs,
    /// and extended IAST probes. When <see langword="null"/>, inherits <c>MuonroiSecurityTestOptions.PerRequestTimeout</c>
    /// from the active host context (defaulting to 15 seconds). Set to <see cref="TimeSpan.Zero"/> or
    /// <see cref="Timeout.InfiniteTimeSpan"/> to disable per-request timeouts.
    /// </summary>
    public TimeSpan? PerRequestTimeout { get; set; }
}
