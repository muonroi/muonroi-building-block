using System.Net.Http;

namespace Muonroi.Core.Abstractions.SecurityTesting;

/// <summary>
/// Canonical rule identifiers emitted by the Muonroi Runtime Security and Validation Coverage Engine.
/// </summary>
public static class MSecurityRuleIds
{
    /// <summary>OSS Static: Missing authentication/authorization metadata without <see cref="MPublicEndpointAttribute"/>.</summary>
    public const string MSEC001 = "MSEC001";

    /// <summary>OSS Static: Direct domain entity binding or unredacted sensitive entity exposure on transport boundary.</summary>
    public const string MSEC002 = "MSEC002";

    /// <summary>OSS Static + Runtime: DTO/FluentValidation vs EF Core column drift or unbounded pagination causing 5xx.</summary>
    public const string MSEC003 = "MSEC003";

    /// <summary>OSS Static: Insecure runtime posture (public Swagger, deep trace header in non-Development, lax tenant claim policy).</summary>
    public const string MSEC004 = "MSEC004";

    /// <summary>OSS Static: Deprecated or shadow API endpoint (<c>[Obsolete]</c> or OpenAPI <c>deprecated: true</c>) still exposed (OWASP API9:2023).</summary>
    public const string MSEC005 = "MSEC005";

    /// <summary>Enterprise Runtime: Broken Authentication (Anonymous, Expired, Revoked, InvalidAlg, or Tenant Header/Claim mismatch accepted).</summary>
    public const string MSEC101 = "MSEC101";

    /// <summary>Enterprise Runtime: Broken Function Level Authorization (BFLA) via missing permission bit or role or side-effect leak.</summary>
    public const string MSEC102 = "MSEC102";

    /// <summary>Enterprise Runtime: Broken Object Level Authorization (Cross-Tenant BOLA or intra-tenant <see cref="MOwnerScopedAttribute"/> BOLA).</summary>
    public const string MSEC103 = "MSEC103";

    /// <summary>Enterprise Runtime: Mass Assignment mutating protected columns (<c>TenantId</c>, <c>IsDeleted</c>, <c>CreatorUserId</c>, or sensitive fields).</summary>
    public const string MSEC104 = "MSEC104";

    /// <summary>Enterprise IAST Sink: Unparameterized SQL command or rule expression sink containing raw canary taint token.</summary>
    public const string MSEC105 = "MSEC105";

    /// <summary>Enterprise IAST Sink: Outbound HTTP SSRF sink receiving canary taint token or targeting loopback/link-local/private metadata addresses.</summary>
    public const string MSEC106 = "MSEC106";

    /// <summary>Enterprise IAST Sink: Value of a <c>MTraceSensitiveAttribute</c> member leaked to HTTP response, log sink, trace store, or message bus.</summary>
    public const string MSEC107 = "MSEC107";

    /// <summary>IAST Sink: Expression, template (SSTI), or rule-engine injection evaluating attacker-controlled arithmetic or code.</summary>
    public const string MSEC108 = "MSEC108";

    /// <summary>IAST Sink: File upload path traversal, Zip-Slip, dangerous double extension, or active SVG/HTML script acceptance.</summary>
    public const string MSEC109 = "MSEC109";

    /// <summary>IAST Sink: PDF or HTML rendering engine performing outbound SSRF or local file inclusion (<c>file://</c>, cloud metadata).</summary>
    public const string MSEC110 = "MSEC110";

    /// <summary>IAST Sink: Unsafe polymorphic <c>$type</c> deserialization, prototype pollution, or unhandled deep JSON nesting DoS.</summary>
    public const string MSEC111 = "MSEC111";

    /// <summary>IAST Sink: SignalR / real-time hub or hub method missing authorization or allowing unauthenticated/cross-tenant access.</summary>
    public const string MSEC112 = "MSEC112";

    /// <summary>IAST Sink: Unvalidated external open redirect (<c>3xx Location</c> to attacker host) or insecure security response headers.</summary>
    public const string MSEC113 = "MSEC113";

    /// <summary>Business Logic: Concurrency race condition, double-spend, or quota bypass under simultaneous burst requests (TOCTOU).</summary>
    public const string MSEC201 = "MSEC201";

    /// <summary>Business Logic: Vertical/horizontal privilege escalation or unauthorized user/tenant impersonation.</summary>
    public const string MSEC202 = "MSEC202";

    /// <summary>Business Logic: Webhook or callback forgery, missing/invalid HMAC signature acceptance, or timestamp replay acceptance.</summary>
    public const string MSEC203 = "MSEC203";

    /// <summary>Business Logic: Workflow state-machine skipping or duplicate terminal state transition acceptance.</summary>
    public const string MSEC204 = "MSEC204";

    /// <summary>Business Logic: Unbounded batch amplification, bulk array DoS, or missing rate-limiting on sensitive endpoints.</summary>
    public const string MSEC205 = "MSEC205";

    /// <summary>Business Logic: Missing rate-limiting or account lockout on authentication / OTP endpoints allowing brute-force attacks (OWASP API2:2023).</summary>
    public const string MSEC206 = "MSEC206";

    /// <summary>Deep Runtime Simulation: DI container or startup lifecycle defect (missing registration, captive Scoped-in-Singleton dependency, or root disposable leak).</summary>
    public const string MSEC301 = "MSEC301";

    /// <summary>Deep Runtime Simulation: Middleware pipeline defect (swallowed exception returning 200 or cross-request AsyncLocal/tenant/header bleed).</summary>
    public const string MSEC302 = "MSEC302";

    /// <summary>Deep Runtime Simulation: Combinatorial multi-step API flow vulnerability (post-transition mutation, FK-less cross-resource BOLA pivot, use-after-delete zombie action, post-revoke replay, or cross-endpoint concurrent race).</summary>
    public const string MSEC303 = "MSEC303";

    /// <summary>Deep Runtime Simulation: Inside-Out differential or REST contract defect (safe GET mutating DB, domain exception leaking 500/stack trace, or strict REST violation).</summary>
    public const string MSEC304 = "MSEC304";

    /// <summary>Deep Runtime Simulation: Cross-service mesh Confused Deputy vulnerability (dropped/mutated tenant or auth context across service boundary).</summary>
    public const string MSEC305 = "MSEC305";

    /// <summary>Deep Runtime Simulation: Cross-service partial-failure, duplicate-event corruption, or zero-trust virtual downstream resilience failure.</summary>
    public const string MSEC306 = "MSEC306";

    /// <summary>Deep Runtime Simulation: IL branch-seeded deep input fuzzing uncovered an unhandled server error or stack-trace leak inside an internal application branch.</summary>
    public const string MSEC307 = "MSEC307";

    /// <summary>Deep Runtime Simulation: Second-order injection or stored taint chaining (stored cleanly at API 1, triggered at SQL/SSRF/Template/PDF sink at API 2).</summary>
    public const string MSEC308 = "MSEC308";

    /// <summary>Deep Runtime Simulation: Inbound gRPC server method accepted unauthenticated, forged-token, or cross-tenant spoofed metadata calls.</summary>
    public const string MSEC309 = "MSEC309";

    /// <summary>Deep Runtime Simulation: Inbound gRPC server method crashed with unhandled INTERNAL error, stack-trace leak, or malformed-frame failure under Protobuf fuzzing.</summary>
    public const string MSEC310 = "MSEC310";

    /// <summary>Deep Runtime Simulation: Inbound event/queue consumer crashed on poison-pill payload or leaked/violated tenant isolation in an ambient-free scope.</summary>
    public const string MSEC311 = "MSEC311";

    /// <summary>Deep Runtime Simulation: Inbound event/queue consumer lacked idempotency and duplicated persistent mutations on replay/redelivery of the same event.</summary>
    public const string MSEC312 = "MSEC312";

    /// <summary>Deep Runtime Simulation: Background job crashed without HttpContext, mutated multi-tenant data without tenant scoping, or duplicated mutations on repeated execution.</summary>
    public const string MSEC313 = "MSEC313";

    /// <summary>
    /// Determines whether a finding with the specified rule ID and runtime classification is eligible
    /// for temporary suppression in <c>security-baseline.json</c>.
    /// Critical authentication, authorization, tenant-isolation, and injection rules can never be baselined.
    /// </summary>
    /// <param name="ruleId">The rule identifier (for example <c>MSEC002</c>).</param>
    /// <param name="isRuntimeFinding">Whether the finding originated from a live runtime probe (such as a 500 crash).</param>
    /// <returns><see langword="true"/> when baseline suppression is permitted; otherwise <see langword="false"/>.</returns>
    public static bool CanBeBaselined(string ruleId, bool isRuntimeFinding = false)
    {
        if (string.IsNullOrWhiteSpace(ruleId) || isRuntimeFinding)
        {
            return false;
        }

        return string.Equals(ruleId, MSEC002, StringComparison.OrdinalIgnoreCase)
            || string.Equals(ruleId, MSEC003, StringComparison.OrdinalIgnoreCase)
            || string.Equals(ruleId, MSEC004, StringComparison.OrdinalIgnoreCase)
            || string.Equals(ruleId, MSEC005, StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>
/// Severity levels for security and validation coverage findings.
/// </summary>
public enum MSecuritySeverity
{
    /// <summary>Informational observation.</summary>
    Info = 0,

    /// <summary>Low-severity configuration or validation hygiene issue.</summary>
    Low = 1,

    /// <summary>Medium-severity validation drift or hardening gap.</summary>
    Medium = 2,

    /// <summary>High-severity security or availability defect.</summary>
    High = 3,

    /// <summary>Critical authentication, authorization, tenant-isolation, or sink-injection vulnerability.</summary>
    Critical = 4
}

/// <summary>
/// Five-layer security and validation anatomy graph extracted from a live Muonroi application host.
/// </summary>
public sealed class MApiSecurityGraph
{
    /// <summary>Gets or sets the scanned application or entry assembly name.</summary>
    public string ApplicationName { get; set; } = string.Empty;

    /// <summary>Gets or sets the UTC timestamp when the graph was extracted.</summary>
    public DateTimeOffset GeneratedAtUtc { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>Gets or sets the host-wide runtime security posture metadata.</summary>
    public MApiRuntimePostureMetadata Posture { get; set; } = new();

    /// <summary>Gets or sets the discovered API endpoint nodes.</summary>
    public IReadOnlyList<MApiSecurityEndpointNode> Endpoints { get; set; } = [];

    /// <summary>Gets or sets discovered non-HTTP async/RPC surfaces (gRPC methods, event consumers, background jobs, SignalR hubs).</summary>
    public IReadOnlyList<SecurityAsyncSurfaceRecord> AsyncSurfaces { get; set; } = [];
}

/// <summary>
/// Host-wide security configuration posture evaluated by <c>MSEC004</c>.
/// </summary>
public sealed class MApiRuntimePostureMetadata
{
    /// <summary>Gets or sets the host environment name (for example <c>Production</c> or <c>Development</c>).</summary>
    public string EnvironmentName { get; set; } = "Production";

    /// <summary>Gets or sets a value indicating whether public Swagger endpoints are exposed without authentication in non-Development.</summary>
    public bool SwaggerExposedPublicly { get; set; }

    /// <summary>Gets or sets a value indicating whether external <c>X-Muonroi-Trace</c> deep-tracing headers are honored in non-Development.</summary>
    public bool DeepTraceHeaderAllowedInNonDevelopment { get; set; }

    /// <summary>Gets or sets a value indicating whether authenticated requests strictly require a tenant claim.</summary>
    public bool RequireTenantClaimForAuthenticatedUser { get; set; } = true;

    /// <summary>Gets or sets a value indicating whether Muonroi diagnostics/tracing middleware is registered in the host.</summary>
    public bool HasMuonroiDiagnostics { get; set; }

    /// <summary>Gets or sets redacted config file and key path locations (never secret values) where hardcoded secrets were detected (for example <c>appsetting-prod.json:TokenConfigs:SymmetricSecretKey</c>).</summary>
    public IReadOnlyList<string> ExposedConfigSecretLocations { get; set; } = [];

    /// <summary>Gets or sets redacted config file and key path locations (never key values) where a usable default or placeholder signing key (&gt;= 32 bytes, non-template) is committed in non-Development configuration files.</summary>
    public IReadOnlyList<string> DefaultSigningKeyConfigLocations { get; set; } = [];
}

/// <summary>
/// Complete five-layer security contract for a single HTTP endpoint.
/// </summary>
public sealed class MApiSecurityEndpointNode
{
    /// <summary>Gets or sets the stable endpoint identifier (for example <c>POST /api/v1/orders</c>).</summary>
    public string EndpointId { get; set; } = string.Empty;

    /// <summary>Gets or sets Layer 1: HTTP transport, parameter binding, and DTO/entity exposure metadata.</summary>
    public MApiTransportMetadata Transport { get; set; } = new();

    /// <summary>Gets or sets Layer 2: Endpoint authentication, RBAC/bitmask permission, tenancy, and ownership metadata.</summary>
    public MEndpointAuthMetadata EndpointAuth { get; set; } = new();

    /// <summary>Gets or sets Layer 3: Mediator command/query authorization and tenancy contract metadata, if mapped.</summary>
    public MMediatorAuthMetadata? Mediator { get; set; }

    /// <summary>Gets or sets Layer 4: FluentValidation boundaries, EF Core column constraints, and sensitive fields.</summary>
    public MValidationAndStorageMetadata ValidationAndStorage { get; set; } = new();

    /// <summary>Gets or sets Layer 5: Rule flow contracts, FEEL boundaries, and outbound sink descriptors.</summary>
    public MRuleFlowEndpointSummary? RuleEngineAndSinks { get; set; }
}

/// <summary>
/// Layer 1 metadata describing HTTP transport routing, parameter binding, and entity exposure.
/// </summary>
public sealed class MApiTransportMetadata
{
    /// <summary>Gets or sets the HTTP verb (for example <c>GET</c>, <c>POST</c>, <c>PUT</c>, <c>DELETE</c>).</summary>
    public string HttpMethod { get; set; } = "GET";

    /// <summary>Gets or sets the normalized route template (for example <c>/api/v1/orders/{id}</c>).</summary>
    public string RouteTemplate { get; set; } = "/";

    /// <summary>Gets or sets the declaring controller full type name, if backed by MVC.</summary>
    public string? ControllerTypeName { get; set; }

    /// <summary>Gets or sets the controller action method name, if backed by MVC.</summary>
    public string? ActionMethodName { get; set; }

    /// <summary>Gets or sets the bound request body CLR type full name, if any.</summary>
    public string? RequestBodyTypeName { get; set; }

    /// <summary>Gets or sets the unwrapped response payload CLR type full name, if any.</summary>
    public string? ResponseTypeName { get; set; }

    /// <summary>Gets or sets a value indicating whether an action parameter binds a domain <c>MEntity</c> directly.</summary>
    public bool BindsEntityDirectly { get; set; }

    /// <summary>Gets or sets a value indicating whether the response directly exposes an entity containing <c>MTraceSensitiveAttribute</c> members.</summary>
    public bool ExposesSensitiveEntityDirectly { get; set; }

    /// <summary>Gets or sets the bound route, query, header, and body parameters.</summary>
    public IReadOnlyList<MApiParameterDescriptor> Parameters { get; set; } = [];

    /// <summary>Gets or sets a value indicating whether the action invokes a record <c>with</c> (<c>&lt;Clone&gt;$</c>) expression on a <c>[FromBody]</c> parameter without an obvious null guard.</summary>
    public bool HasUncheckedRecordWithOnBody { get; set; }

    /// <summary>Gets or sets the <c>[FromBody]</c> parameter name dereferenced via record <c>with</c> without a null guard, if detected.</summary>
    public string? UncheckedRecordWithBodyParameter { get; set; }

    /// <summary>Gets or sets a value indicating whether the endpoint or declaring controller is marked deprecated (<see cref="ObsoleteAttribute"/> or OpenAPI <c>deprecated: true</c>).</summary>
    public bool IsDeprecated { get; set; }

    /// <summary>Gets or sets the optional deprecation message declared on <see cref="ObsoleteAttribute"/>.</summary>
    public string? DeprecationMessage { get; set; }
}

/// <summary>
/// Describes a single bound HTTP parameter on an API endpoint.
/// </summary>
public sealed class MApiParameterDescriptor
{
    /// <summary>Gets or sets the parameter name.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Gets or sets the binding source (<c>Route</c>, <c>Query</c>, <c>Body</c>, <c>Header</c>, or <c>Services</c>).</summary>
    public string Source { get; set; } = "Query";

    /// <summary>Gets or sets the CLR type full name of the parameter.</summary>
    public string TypeName { get; set; } = string.Empty;

    /// <summary>Gets or sets a value indicating whether the parameter accepts null or has a default value.</summary>
    public bool IsOptional { get; set; }

    /// <summary>Gets or sets a value indicating whether this parameter controls query pagination (<c>pageIndex</c>, <c>pageSize</c>, etc.).</summary>
    public bool IsPaginationParameter { get; set; }

    /// <summary>Gets or sets a value indicating whether the parameter or its type carries <c>MTraceSensitiveAttribute</c>.</summary>
    public bool IsSensitive { get; set; }
}

/// <summary>
/// Layer 2 metadata describing endpoint-level authentication, permission bitmasks, and ownership scoping.
/// </summary>
public sealed class MEndpointAuthMetadata
{
    /// <summary>Gets or sets a value indicating whether <c>[AllowAnonymous]</c> is applied.</summary>
    public bool HasAllowAnonymous { get; set; }

    /// <summary>Gets or sets a value indicating whether <see cref="MPublicEndpointAttribute"/> is applied.</summary>
    public bool HasPublicEndpointAttribute { get; set; }

    /// <summary>Gets or sets the recorded <see cref="MPublicEndpointAttribute.Reason"/> when public.</summary>
    public string? PublicEndpointReason { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether live application authentication configuration,
    /// framework middleware endpoint metadata, or action IL inspection proved this endpoint is a
    /// public-by-design authentication flow, framework health/discovery probe, or OpenAPI document middleware endpoint.
    /// </summary>
    public bool HasEvidenceVerifiedPublicFlow { get; set; }

    /// <summary>
    /// Gets or sets the auditable evidence reason when <see cref="HasEvidenceVerifiedPublicFlow"/> is <see langword="true"/>
    /// (for example <c>ConfiguredAuthPath:LoginPath</c>, <c>ActionIl:SignInAsync</c>, <c>MiddlewareMetadata:HealthCheck</c>,
    /// <c>MiddlewareMetadata:OpenApiDocument</c>, or <c>MiddlewareMetadata:OidcDiscovery</c>).
    /// </summary>
    public string? PublicFlowEvidenceReason { get; set; }

    /// <summary>Gets or sets a value indicating whether <c>IAuthorizeData</c> (for example <c>[Authorize]</c>) is present.</summary>
    public bool HasAuthorizeAttribute { get; set; }

    /// <summary>Gets or sets required roles declared at the endpoint layer.</summary>
    public IReadOnlyList<string> Roles { get; set; } = [];

    /// <summary>Gets or sets required authorization policy names declared at the endpoint layer.</summary>
    public IReadOnlyList<string> Policies { get; set; } = [];

    /// <summary>Gets or sets required permission descriptors extracted from Muonroi permission attributes.</summary>
    public IReadOnlyList<MPermissionRequirementDescriptor> Permissions { get; set; } = [];

    /// <summary>Gets or sets a value indicating whether <see cref="MOwnerScopedAttribute"/> is applied.</summary>
    public bool IsOwnerScoped { get; set; }

    /// <summary>Gets or sets the owner property name when <see cref="IsOwnerScoped"/> is true.</summary>
    public string? OwnerPropertyName { get; set; }

    /// <summary>Gets or sets the route parameter name carrying the entity key when <see cref="IsOwnerScoped"/> is true.</summary>
    public string? OwnerRouteParameterName { get; set; }

    /// <summary>Gets or sets a value indicating whether cross-tenant isolation is enforced for this endpoint.</summary>
    public bool RequiresTenantIsolation { get; set; } = true;

    /// <summary>Gets or sets a value indicating whether a user-declared custom authentication attribute or filter protects this endpoint.</summary>
    public bool HasRecognizedCustomAuthGate { get; set; }

    /// <summary>Gets or sets the short type name of the recognized custom authentication attribute or filter, if any.</summary>
    public string? RecognizedCustomAuthGateName { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the action's IL (or helper methods on its controller/base class)
    /// explicitly invokes an authorization/permission decision (e.g. <c>IAuthorizationService</c>, permission check,
    /// <c>IsInRole</c>, <c>Forbid</c>, <c>Unauthorized</c>, or HTTP 401/403 status return) for per-row authorization.
    /// </summary>
    public bool HasInCodeAuthorizationDecision { get; set; }

    /// <summary>Gets or sets the evidence marker explaining <see cref="HasInCodeAuthorizationDecision"/>, if detected.</summary>
    public string? InCodeAuthorizationEvidence { get; set; }
}

/// <summary>
/// Represents a Muonroi permission requirement extracted from <c>PermissionAttribute&lt;T&gt;</c>,
/// <c>AuthorizePermissionAttribute</c>, or <c>GenericCrudPermissionAttribute</c>.
/// </summary>
public sealed class MPermissionRequirementDescriptor
{
    /// <summary>Gets or sets the logical permission key or enum member name.</summary>
    public string PermissionName { get; set; } = string.Empty;

    /// <summary>Gets or sets the numeric bitmask value when backed by a flags enum, or <c>0</c> when string-keyed.</summary>
    public long BitmaskValue { get; set; }

    /// <summary>Gets or sets the attribute short name that declared this permission.</summary>
    public string SourceAttribute { get; set; } = string.Empty;
}

/// <summary>
/// Layer 3 metadata describing Mediator command/query authorization and tenant scoping contracts.
/// </summary>
public sealed class MMediatorAuthMetadata
{
    /// <summary>Gets or sets the Mediator request CLR type full name.</summary>
    public string RequestTypeName { get; set; } = string.Empty;

    /// <summary>Gets or sets the Mediator response CLR type full name, if known.</summary>
    public string? ResponseTypeName { get; set; }

    /// <summary>Gets or sets a value indicating whether <c>[MAuthorize]</c> is applied to the Mediator request.</summary>
    public bool HasMAuthorize { get; set; }

    /// <summary>Gets or sets required roles declared on <c>[MAuthorize]</c>.</summary>
    public IReadOnlyList<string> Roles { get; set; } = [];

    /// <summary>Gets or sets required permissions declared on <c>[MAuthorize]</c>.</summary>
    public IReadOnlyList<string> Permissions { get; set; } = [];

    /// <summary>Gets or sets the authorization policy declared on <c>[MAuthorize]</c>, if any.</summary>
    public string? Policy { get; set; }

    /// <summary>Gets or sets a value indicating whether the Mediator request implements <c>IMTenantRequest</c>.</summary>
    public bool ImplementsTenantRequest { get; set; }
}

/// <summary>
/// Layer 4 metadata capturing DTO validation boundaries, EF Core column constraints, and sensitive fields.
/// </summary>
public sealed class MValidationAndStorageMetadata
{
    /// <summary>Gets or sets the registered FluentValidation validator type full name, if any.</summary>
    public string? ValidatorTypeName { get; set; }

    /// <summary>Gets or sets the correlated EF Core entity CLR type full name, if resolved.</summary>
    public string? MappedEntityTypeName { get; set; }

    /// <summary>Gets or sets a value indicating whether the correlated EF Core entity implements <c>ITenantScoped</c> or <c>IMustHaveTenant</c>.</summary>
    public bool EntityIsTenantScoped { get; set; }

    /// <summary>Gets or sets extracted per-field validation constraint descriptors.</summary>
    public IReadOnlyList<MFieldConstraintDescriptor> FieldConstraints { get; set; } = [];

    /// <summary>Gets or sets extracted EF Core database column constraint descriptors.</summary>
    public IReadOnlyList<MDbColumnConstraintDescriptor> DbColumnConstraints { get; set; } = [];

    /// <summary>Gets or sets property names marked with <c>MTraceSensitiveAttribute</c> on request, entity, or response types.</summary>
    public IReadOnlyList<string> SensitivePropertyNames { get; set; } = [];

    /// <summary>Gets or sets database table names touched by this endpoint (populated statically or via runtime SQL profiling).</summary>
    public IReadOnlyList<string> TouchedTables { get; set; } = [];
}

/// <summary>
/// Per-property validation boundary metadata extracted from FluentValidation or DataAnnotations.
/// </summary>
public sealed class MFieldConstraintDescriptor
{
    /// <summary>Gets or sets the dot-separated property path on the request DTO.</summary>
    public string FieldPath { get; set; } = string.Empty;

    /// <summary>Gets or sets the property CLR type full name.</summary>
    public string TypeName { get; set; } = string.Empty;

    /// <summary>Gets or sets a value indicating whether a NotNull rule is present.</summary>
    public bool IsNotNull { get; set; }

    /// <summary>Gets or sets a value indicating whether a NotEmpty/Required rule is present.</summary>
    public bool IsNotEmpty { get; set; }

    /// <summary>Gets or sets the minimum string/collection length, if constrained.</summary>
    public int? MinLength { get; set; }

    /// <summary>Gets or sets the maximum string/collection length, if constrained.</summary>
    public int? MaxLength { get; set; }

    /// <summary>Gets or sets the exclusive lower numeric bound (<c>&gt;</c>), if constrained.</summary>
    public decimal? GreaterThan { get; set; }

    /// <summary>Gets or sets the inclusive lower numeric bound (<c>&gt;=</c>), if constrained.</summary>
    public decimal? GreaterThanOrEqual { get; set; }

    /// <summary>Gets or sets the exclusive upper numeric bound (<c>&lt;</c>), if constrained.</summary>
    public decimal? LessThan { get; set; }

    /// <summary>Gets or sets the inclusive upper numeric bound (<c>&lt;=</c>), if constrained.</summary>
    public decimal? LessThanOrEqual { get; set; }

    /// <summary>Gets or sets the regular expression constraint pattern, if any.</summary>
    public string? RegexPattern { get; set; }

    /// <summary>Gets or sets a value indicating whether email format validation is applied.</summary>
    public bool IsEmail { get; set; }

    /// <summary>Gets or sets a value indicating whether the property carries <c>MTraceSensitiveAttribute</c>.</summary>
    public bool IsSensitive { get; set; }

    /// <summary>Gets or sets a value indicating whether the CLR DTO property is explicitly declared nullable (<c>T?</c> or nullable reference type).</summary>
    public bool IsNullable { get; set; }

    /// <summary>Gets or sets explicit allowed/enum member values discovered from CLR enums, <c>[EnumDataType]</c>, <c>[AllowedValues]</c>, or FluentValidation enum validators.</summary>
    public IReadOnlyList<string> AllowedValues { get; set; } = [];

    /// <summary>Gets or sets an explicit date/time format string (e.g. <c>dd/MM/yyyy</c>) discovered from whitebox <c>TryParseExact</c>/<c>ParseExact</c> inspection.</summary>
    public string? DateFormat { get; set; }

    /// <summary>Gets or sets a value indicating whether whitebox code inspection detected an all-digits predicate (e.g. <c>char.IsDigit</c>/<c>char.IsAsciiDigit</c>).</summary>
    public bool DigitsOnly { get; set; }

    /// <summary>Gets or sets a value indicating whether whitebox code inspection detected an all-letters predicate (e.g. <c>char.IsLetter</c>/<c>char.IsAsciiLetter</c>).</summary>
    public bool LettersOnly { get; set; }

    /// <summary>Gets or sets the parsed numeric kind (<c>int</c>, <c>long</c>, <c>double</c>, or <c>decimal</c>) when whitebox/FluentValidation IL inspection detected a numeric <c>TryParse</c> on a string property (Workstream B-8).</summary>
    public string? ParsedNumericKind { get; set; }

    /// <summary>
    /// Gets or sets per-index character constraints discovered from whitebox IL comparisons (Workstream B-7),
    /// e.g. <c>{ [0] = "0", [1] = "3-9" }</c> from <c>phone[0] != '0' || phone[1] is &lt; '3' or &gt; '9'</c>.
    /// </summary>
    public Dictionary<int, string>? PositionalCharConstraints { get; set; }
}

/// <summary>
/// EF Core model column constraint metadata used to detect DTO-to-DB validation drift (<c>MSEC003</c>) and Mass Assignment (<c>MSEC104</c>).
/// </summary>
public sealed class MDbColumnConstraintDescriptor
{
    /// <summary>Gets or sets the CLR property name on the EF Core entity.</summary>
    public string PropertyName { get; set; } = string.Empty;

    /// <summary>Gets or sets the relational column name.</summary>
    public string ColumnName { get; set; } = string.Empty;

    /// <summary>Gets or sets a value indicating whether the database column allows nulls.</summary>
    public bool IsNullable { get; set; }

    /// <summary>Gets or sets the configured maximum length on the database column, if finite.</summary>
    public int? MaxLength { get; set; }

    /// <summary>Gets or sets a value indicating whether this property is part of the primary key.</summary>
    public bool IsPrimaryKey { get; set; }
}

/// <summary>
/// Layer 5 metadata summarizing RuleFlow execution contracts, FEEL boundaries, and outbound sinks associated with an endpoint.
/// </summary>
public sealed class MRuleFlowEndpointSummary
{
    /// <summary>Gets or sets associated workflow or rule-set identifiers.</summary>
    public IReadOnlyList<string> WorkflowNames { get; set; } = [];

    /// <summary>Gets or sets extracted FEEL or rule condition expressions.</summary>
    public IReadOnlyList<string> FeelExpressions { get; set; } = [];

    /// <summary>Gets or sets numeric boundary values extracted from rule conditions.</summary>
    public IReadOnlyList<decimal> NumericThresholds { get; set; } = [];

    /// <summary>Gets or sets outbound or side-effect sinks reachable from the endpoint or rule flow.</summary>
    public IReadOnlyList<MExternalSinkDescriptor> ExternalSinks { get; set; } = [];
}

/// <summary>
/// Describes an external or side-effect sink monitored during runtime security testing.
/// </summary>
public sealed class MExternalSinkDescriptor
{
    /// <summary>Gets or sets the sink category (<c>Sql</c>, <c>Http</c>, <c>MessageBus</c>, <c>BackgroundJob</c>, or <c>DiagnosticsLog</c>).</summary>
    public string SinkKind { get; set; } = string.Empty;

    /// <summary>Gets or sets the logical target or connector name.</summary>
    public string TargetName { get; set; } = string.Empty;
}

/// <summary>
/// Developer-facing category classifying whether a finding represents an actionable security defect,
/// a resilience/availability defect, or a hygiene/hardening recommendation (DR-5).
/// </summary>
public enum MSecurityFindingCategory
{
    /// <summary>Actionable security vulnerability (authentication, authorization, injection, SSRF, traversal, state bypass).</summary>
    Security = 0,

    /// <summary>Resilience, crash handling, idempotency, or downstream fault-handling defect.</summary>
    Resilience = 1,

    /// <summary>Security hygiene or defense-in-depth hardening recommendation (e.g. Swagger exposure, response headers).</summary>
    Hygiene = 2
}

/// <summary>
/// Canonical CWE-family-first rule-to-category classifier used across SARIF, HTML executive/dev reports,
/// and canonical summary exports (DR-5, DR-9).
/// </summary>
public static class MSecurityRuleCategories
{
    private static readonly HashSet<string> SecurityCweIds = new(StringComparer.OrdinalIgnoreCase)
    {
        // Information disclosure, secrets, credentials & cryptographic keys (DR-9)
        "CWE-209", // Generation of Error Message Containing Sensitive Information (e.g. stack trace leak)
        "CWE-200", // Exposure of Sensitive Information to an Unauthorized Actor
        "CWE-312", // Cleartext Storage of Sensitive Information
        "CWE-798", // Use of Hard-coded Credentials / committed secrets / signing keys
        "CWE-321", // Use of Hard-coded Cryptographic Key
        "CWE-522", // Insufficiently Protected Credentials
        "CWE-532", // Insertion of Sensitive Information into Log File

        // Authentication, authorization, tenant isolation, session & token security
        "CWE-284", "CWE-285", "CWE-287", "CWE-306", "CWE-345", "CWE-347",
        "CWE-384", "CWE-613", "CWE-639", "CWE-862", "CWE-863",

        // Injection, SSRF, path traversal, upload, deserialization, open redirect, mass assignment, business logic
        "CWE-22", "CWE-74", "CWE-78", "CWE-79", "CWE-89", "CWE-94", "CWE-362",
        "CWE-434", "CWE-502", "CWE-601", "CWE-840", "CWE-841", "CWE-915", "CWE-918", "CWE-1336"
    };

    private static readonly HashSet<string> HygieneCweIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "CWE-16",  // Configuration posture (non-secret, e.g. public Swagger / trace headers)
        "CWE-693", // Protection Mechanism Failure (missing security headers)
        "CWE-942"  // Overly Permissive Cross-domain Whitelist (hygiene when low/non-exploit)
    };

    private static readonly HashSet<string> ResilienceCweIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "CWE-400", // Uncontrolled Resource Consumption (unbounded pagination / DoS)
        "CWE-476", // NULL Pointer Dereference (unbound null body / consumer NRE)
        "CWE-650", // HTTP verb side-effect / REST semantics
        "CWE-674", // Uncontrolled Recursion / DeepNesting
        "CWE-755", // Improper Handling of Exceptional Conditions (unhandled 500 without disclosure)
        "CWE-770"  // Allocation of Resources Without Limits or Throttling
    };

    /// <summary>
    /// Resolves the canonical <see cref="MSecurityFindingCategory"/> for a rule identifier and optional finding context.
    /// </summary>
    public static MSecurityFindingCategory Resolve(
        string? ruleId,
        MSecuritySeverity severity = MSecuritySeverity.Medium,
        string? message = null,
        string? evidence = null) =>
        Resolve(ruleId, severity, message, evidence, cweId: null);

    /// <summary>
    /// Resolves the canonical <see cref="MSecurityFindingCategory"/> using CWE family first (DR-9),
    /// falling back to rule-level semantics when <paramref name="cweId"/> is omitted.
    /// </summary>
    public static MSecurityFindingCategory Resolve(
        string? ruleId,
        MSecuritySeverity severity,
        string? message,
        string? evidence,
        string? cweId)
    {
        string combined = $"{message} {evidence}";

        // 1. CWE-family classification first (DR-9): information disclosure (CWE-209/200/312/532)
        // and committed secrets/keys (CWE-798/321/522) are always Security regardless of rule ID.
        if (TryResolveFromCweFamily(cweId, out MSecurityFindingCategory cweCategory))
        {
            // Keep MSEC307/MSEC304 with explicit stack-trace disclosure as Security even if CweId was CWE-755.
            if (cweCategory != MSecurityFindingCategory.Security && HasExplicitDisclosureOrSecretEvidence(combined))
            {
                return MSecurityFindingCategory.Security;
            }

            return cweCategory;
        }

        if (HasExplicitDisclosureOrSecretEvidence(combined))
        {
            return MSecurityFindingCategory.Security;
        }

        if (string.IsNullOrWhiteSpace(ruleId))
        {
            return MSecurityFindingCategory.Security;
        }

        string id = ruleId.Trim().ToUpperInvariant();

        return id switch
        {
            MSecurityRuleIds.MSEC001
                or MSecurityRuleIds.MSEC002
                or MSecurityRuleIds.MSEC101
                or MSecurityRuleIds.MSEC102
                or MSecurityRuleIds.MSEC103
                or MSecurityRuleIds.MSEC104
                or MSecurityRuleIds.MSEC105
                or MSecurityRuleIds.MSEC106
                or MSecurityRuleIds.MSEC107
                or MSecurityRuleIds.MSEC108
                or MSecurityRuleIds.MSEC109
                or MSecurityRuleIds.MSEC110
                or MSecurityRuleIds.MSEC112
                or MSecurityRuleIds.MSEC201
                or MSecurityRuleIds.MSEC202
                or MSecurityRuleIds.MSEC203
                or MSecurityRuleIds.MSEC204
                or MSecurityRuleIds.MSEC303
                or MSecurityRuleIds.MSEC305
                or MSecurityRuleIds.MSEC308
                or MSecurityRuleIds.MSEC309 => MSecurityFindingCategory.Security,

            MSecurityRuleIds.MSEC111 =>
                combined.Contains("UnboundNullBodyCrash", StringComparison.OrdinalIgnoreCase)
                || combined.Contains("DeepNesting", StringComparison.OrdinalIgnoreCase)
                || combined.Contains("CWE-476", StringComparison.OrdinalIgnoreCase)
                    ? MSecurityFindingCategory.Resilience
                    : MSecurityFindingCategory.Security,

            MSecurityRuleIds.MSEC113 =>
                combined.Contains("Open Redirect", StringComparison.OrdinalIgnoreCase)
                || combined.Contains("CWE-601", StringComparison.OrdinalIgnoreCase)
                    ? MSecurityFindingCategory.Security
                    : MSecurityFindingCategory.Hygiene,

            MSecurityRuleIds.MSEC311 or MSecurityRuleIds.MSEC313 =>
                combined.Contains("tenant", StringComparison.OrdinalIgnoreCase)
                && (combined.Contains("isolation", StringComparison.OrdinalIgnoreCase)
                    || combined.Contains("violation", StringComparison.OrdinalIgnoreCase)
                    || combined.Contains("cross-tenant", StringComparison.OrdinalIgnoreCase))
                    ? MSecurityFindingCategory.Security
                    : MSecurityFindingCategory.Resilience,

            MSecurityRuleIds.MSEC004 => MSecurityFindingCategory.Hygiene,

            MSecurityRuleIds.MSEC003
                or MSecurityRuleIds.MSEC205
                or MSecurityRuleIds.MSEC301
                or MSecurityRuleIds.MSEC302
                or MSecurityRuleIds.MSEC304
                or MSecurityRuleIds.MSEC306
                or MSecurityRuleIds.MSEC307
                or MSecurityRuleIds.MSEC310
                or MSecurityRuleIds.MSEC312 => MSecurityFindingCategory.Resilience,

            _ => severity >= MSecuritySeverity.High
                ? MSecurityFindingCategory.Security
                : MSecurityFindingCategory.Resilience
        };
    }

    private static bool TryResolveFromCweFamily(string? rawCweId, out MSecurityFindingCategory category)
    {
        category = MSecurityFindingCategory.Security;
        if (string.IsNullOrWhiteSpace(rawCweId))
        {
            return false;
        }

        string[] tokens = rawCweId.Split([',', ';', ' ', '|', '/'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        bool sawHygiene = false;
        bool sawResilience = false;

        foreach (string rawToken in tokens)
        {
            string normalized = rawToken.StartsWith("CWE-", StringComparison.OrdinalIgnoreCase)
                ? rawToken.ToUpperInvariant()
                : (int.TryParse(rawToken, out _) ? $"CWE-{rawToken}" : rawToken.ToUpperInvariant());

            if (SecurityCweIds.Contains(normalized))
            {
                category = MSecurityFindingCategory.Security;
                return true;
            }

            if (HygieneCweIds.Contains(normalized))
            {
                sawHygiene = true;
            }
            else if (ResilienceCweIds.Contains(normalized))
            {
                sawResilience = true;
            }
        }

        if (sawHygiene)
        {
            category = MSecurityFindingCategory.Hygiene;
            return true;
        }

        if (sawResilience)
        {
            category = MSecurityFindingCategory.Resilience;
            return true;
        }

        return false;
    }

    private static bool HasExplicitDisclosureOrSecretEvidence(string combined)
    {
        if (string.IsNullOrWhiteSpace(combined))
        {
            return false;
        }

        return combined.Contains("LeakedStackTrace=True", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("leaking a raw CLR stack trace", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("KeyKind=DefaultSigningKey", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("Hardcoded secret material", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("Default or placeholder signing key", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("CWE-209", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("CWE-798", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("CWE-321", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("CWE-522", StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>
/// Represents an actionable security or validation coverage finding mapped to OWASP and CWE taxonomies.
/// </summary>
public sealed class MSecurityFinding
{
    private MSecurityFindingCategory? _category;
    private string? _devViewExclusionReason;
    /// <summary>Gets or sets the canonical rule identifier (for example <c>MSEC001</c> or <c>MSEC103</c>).</summary>
    public string RuleId { get; set; } = string.Empty;

    /// <summary>Gets or sets the finding severity.</summary>
    public MSecuritySeverity Severity { get; set; } = MSecuritySeverity.High;

    /// <summary>Gets or sets the OWASP API Security Top 10:2023 reference (for example <c>API1:2023</c>).</summary>
    public string OwaspApiCategory { get; set; } = string.Empty;

    /// <summary>Gets or sets the OWASP Top 10:2025 reference (for example <c>A01:2025</c>).</summary>
    public string OwaspTop10Category { get; set; } = string.Empty;

    /// <summary>Gets or sets the CWE identifier (for example <c>CWE-862</c>).</summary>
    public string CweId { get; set; } = string.Empty;

    /// <summary>Gets or sets the endpoint identifier where the finding occurred.</summary>
    public string EndpointId { get; set; } = string.Empty;

    /// <summary>Gets or sets the CLR type name (controller, DTO, validator, or handler) pinpointing the defect.</summary>
    public string? LocationType { get; set; }

    /// <summary>Gets or sets the method or property name pinpointing the defect.</summary>
    public string? LocationMember { get; set; }

    /// <summary>Gets or sets the human-readable diagnostic message.</summary>
    public string Message { get; set; } = string.Empty;

    /// <summary>Gets or sets concrete runtime or static evidence (status code, causal chain, SQL command text, or leaked property name).</summary>
    public string? Evidence { get; set; }

    /// <summary>Gets or sets a value indicating whether the finding was proven via a live runtime request/probe.</summary>
    public bool IsRuntimeFinding { get; set; }

    /// <summary>Gets or sets a value indicating whether this finding matched an allowed entry in <c>security-baseline.json</c>.</summary>
    public bool IsSuppressedByBaseline { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether live runtime behavioral verification proved a static finding
    /// to be a false positive / safely mitigated (for example an endpoint returning HTTP 401/403 anonymously or
    /// clamping pagination in IL), downgrading it to non-blocking <see cref="MSecuritySeverity.Info"/>.
    /// Confirmed runtime vulnerabilities always keep <see langword="false"/> here so they remain blocking.
    /// </summary>
    public bool IsBehavioralVerified { get; set; }

    /// <summary>
    /// Gets or sets the developer-facing category (<see cref="MSecurityFindingCategory.Security"/>,
    /// <see cref="MSecurityFindingCategory.Resilience"/>, or <see cref="MSecurityFindingCategory.Hygiene"/>) (DR-5).
    /// Automatically resolved from <see cref="RuleId"/>, <see cref="Severity"/>, <see cref="Message"/>, and <see cref="Evidence"/>
    /// when not explicitly assigned.
    /// </summary>
    public MSecurityFindingCategory Category
    {
        get => _category ?? MSecurityRuleCategories.Resolve(RuleId, Severity, Message, Evidence, CweId);
        set => _category = value;
    }

    /// <summary>
    /// Gets or sets the full list of affected endpoints when multiple findings are grouped by shared root cause (DR-3).
    /// </summary>
    public IReadOnlyList<string> AffectedEndpoints { get; set; } = [];

    /// <summary>
    /// Gets or sets the full list of affected personas when authentication findings (<c>MSEC101</c>) are grouped by shared root cause (DR-3).
    /// </summary>
    public IReadOnlyList<string> AffectedPersonas { get; set; } = [];

    /// <summary>
    /// Gets or sets the auditable reason why this finding is excluded from the default developer Security view
    /// (for example <c>RuntimeRefused</c>, <c>EnvironmentCaused</c>, <c>DuplicateOf:&lt;id&gt;</c>,
    /// <c>Category:Resilience</c>, <c>Category:Hygiene</c>, <c>PublicByDesign</c>, <c>BaselineSuppressed</c>,
    /// or <c>Informational</c>). Always <see langword="null"/> when <see cref="IsDevViewIncluded"/> is <see langword="true"/> (DR-10).
    /// </summary>
    public string? DevViewExclusionReason
    {
        get => IsDevViewIncluded ? null : ResolveDevViewExclusionReason();
        set => _devViewExclusionReason = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    /// <summary>
    /// Gets a value indicating whether this finding belongs in the default developer-ready Security view (DR-5, DR-10).
    /// Enforces the DR-10 invariant that a non-baseline-suppressed runtime <see cref="MSecurityFindingCategory.Security"/>
    /// finding at <see cref="MSecuritySeverity.Medium"/> or above is never excluded from the default developer view.
    /// </summary>
    public bool IsDevViewIncluded
    {
        get
        {
            if (IsSuppressedByBaseline)
            {
                return false;
            }

            // DR-10 invariant: never exclude a runtime Security finding at Medium or above.
            if (IsRuntimeFinding
                && Category == MSecurityFindingCategory.Security
                && Severity >= MSecuritySeverity.Medium)
            {
                return true;
            }

            if (!string.IsNullOrWhiteSpace(_devViewExclusionReason))
            {
                return false;
            }

            if (IsBehavioralVerified)
            {
                return false;
            }

            return Category == MSecurityFindingCategory.Security
                && Severity >= MSecuritySeverity.Low;
        }
    }

    private string ResolveDevViewExclusionReason()
    {
        if (!string.IsNullOrWhiteSpace(_devViewExclusionReason))
        {
            return _devViewExclusionReason;
        }

        if (IsSuppressedByBaseline)
        {
            return "BaselineSuppressed";
        }

        if (IsBehavioralVerified)
        {
            string evidence = Evidence ?? string.Empty;
            if (evidence.Contains("PublicByDesign", StringComparison.OrdinalIgnoreCase)
                || evidence.Contains("OpenApiSpecificationDocument", StringComparison.OrdinalIgnoreCase)
                || evidence.Contains("PublicHtmlFallbackShell", StringComparison.OrdinalIgnoreCase))
            {
                return "PublicByDesign";
            }

            if (evidence.Contains("HandlerClampingDetected", StringComparison.OrdinalIgnoreCase))
            {
                return "BehavioralVerifiedSafe";
            }

            return "RuntimeRefused";
        }

        if (Category != MSecurityFindingCategory.Security)
        {
            return $"Category:{Category}";
        }

        return "Informational";
    }
}

/// <summary>
/// Quantitative coverage summary across static, validation-boundary, persona, and IAST axes.
/// </summary>
public sealed class MSecurityCoverageAxisReport
{
    /// <summary>Gets or sets the total number of endpoints discovered in <see cref="MApiSecurityGraph"/>.</summary>
    public int TotalEndpoints { get; set; }

    /// <summary>Gets or sets the number of endpoints evaluated by the static policy auditor.</summary>
    public int StaticAuditedEndpoints { get; set; }

    /// <summary>Gets or sets the number of 1-at-a-time validation boundary HTTP mutations executed.</summary>
    public int BoundaryMutationsExecuted { get; set; }

    /// <summary>Gets or sets the number of boundary mutations that passed authentication and authorization gates.</summary>
    public int BoundaryMutationsPassedAuth { get; set; }

    /// <summary>Gets or sets the number of boundary mutations that reached input validation (for example HTTP 400/422).</summary>
    public int BoundaryMutationsReachedValidation { get; set; }

    /// <summary>Gets or sets the number of boundary mutations that reached the application handler.</summary>
    public int BoundaryMutationsReachedHandler { get; set; }

    /// <summary>Gets or sets the number of unhandled 5xx responses observed during boundary or fuzz execution.</summary>
    public int UnhandledServerErrors { get; set; }

    /// <summary>Gets or sets the number of HTTP 5xx server errors that could not be reconciled to a specific known finding category.</summary>
    public int UnreconciledServerErrorsCount { get; set; }

    /// <summary>Gets or sets the number of authenticated/unauthenticated persona BOLA/BFLA probes executed.</summary>
    public int PersonaProbesExecuted { get; set; }

    /// <summary>Gets or sets the number of IAST canary taint and sink verification probes executed.</summary>
    public int IastProbesExecuted { get; set; }

    /// <summary>Gets or sets the number of business-logic attack scenario probes executed (<c>MSEC201</c>–<c>MSEC205</c> and custom scenarios).</summary>
    public int BusinessLogicProbesExecuted { get; set; }

    /// <summary>Gets or sets the number of multi-step combinatorial API flow chains executed during deep runtime simulation (<c>MSEC301</c>–<c>MSEC308</c>).</summary>
    public int SimulationFlowChainsExecuted { get; set; }

    /// <summary>Gets or sets the number of multi-step combinatorial API flow chains attempted during deep runtime simulation.</summary>
    public int SimulationFlowChainsAttempted { get; set; }

    /// <summary>Gets or sets the number of multi-step combinatorial API flow chains that completed all planned steps.</summary>
    public int SimulationFlowChainsCompleted { get; set; }

    /// <summary>Gets or sets the number of multi-step combinatorial API flow chains that reached an actionable oracle evaluation.</summary>
    public int SimulationFlowChainsEvaluated { get; set; }

    /// <summary>Gets or sets the total number of inbound gRPC methods discovered.</summary>
    public int GrpcMethodsDiscovered { get; set; }

    /// <summary>Gets or sets the number of inbound gRPC methods probed.</summary>
    public int GrpcMethodsProbed { get; set; }

    /// <summary>Gets or sets the total number of inbound event/queue consumers discovered.</summary>
    public int EventConsumersDiscovered { get; set; }

    /// <summary>Gets or sets the number of inbound event/queue consumers whose handler was actually entered during <c>ValidEvent</c> execution.</summary>
    public int EventConsumersReachedHandler { get; set; }

    /// <summary>Gets or sets the number of inbound event/queue consumers whose <c>ValidEvent</c> probe completed without throwing an exception.</summary>
    public int EventConsumersCompleted { get; set; }

    /// <summary>Gets or sets the number of inbound event/queue consumers whose <c>ValidEvent</c> probe completed and performed at least one substantive SQL write.</summary>
    public int EventConsumersCompletedWithWrites { get; set; }

    /// <summary>Gets or sets the number of inbound event/queue consumers whose <c>ValidEvent</c> probe completed and wrote to at least one non-infrastructure business table (excluding bus inbox/outbox/scheduler tables such as <c>tcis_bus.*</c> or <c>cap.*</c>).</summary>
    public int EventConsumersCompletedWithBusinessWrites { get; set; }

    /// <summary>Gets or sets the number of inbound event/queue consumers that entered the handler but failed before business logic (zero SQL writes with an exception, such as missing inbox/context metadata).</summary>
    public int EventConsumersFailedBeforeBusinessLogic { get; set; }

    /// <summary>Gets or sets the number of inbound event/queue consumers that could not be resolved or invoked because of DI or probe setup failure (<c>InvalidProbeSetup</c>).</summary>
    public int EventConsumersInvalidSetup { get; set; }

    /// <summary>Gets or sets the number of inbound event/queue consumers that threw an unhandled exception during <c>ValidEvent</c> execution (<c>Crashed</c>).</summary>
    public int EventConsumersCrashed { get; set; }

    /// <summary>Gets or sets the count of <c>MSEC103</c> BOLA oracle checks that reached an actionable verdict (<c>Pass</c> or finding) against an owner-verified target.</summary>
    public int BolaProbesEvaluated { get; set; }

    /// <summary>Gets or sets the total number of <c>MSEC103</c> BOLA oracle checks attempted (including <c>NotEvaluated</c> checks).</summary>
    public int BolaProbesTotal { get; set; }

    /// <summary>Gets or sets the count of <c>MSEC111</c> unbound null/malformed body HTTP 500 findings (counted separately from boundary/simulation <see cref="UnhandledServerErrors"/>).</summary>
    public int DeserializationNullBody5xxCount { get; set; }

    /// <summary>Gets or sets the total number of background jobs/workers discovered.</summary>
    public int BackgroundJobsDiscovered { get; set; }

    /// <summary>Gets or sets the number of background jobs/workers executed for at least one cycle.</summary>
    public int BackgroundJobsExecuted { get; set; }

    /// <summary>Gets or sets the total number of SignalR hubs discovered.</summary>
    public int SignalRHubsDiscovered { get; set; }

    /// <summary>Gets or sets the number of SignalR hub methods probed.</summary>
    public int SignalRHubMethodsProbed { get; set; }

    /// <summary>Gets or sets the active authentication adapter or scheme name used during probing.</summary>
    public string? AuthSchemeName { get; set; }

    /// <summary>Gets or sets persona names skipped because the active authentication scheme does not support them.</summary>
    public IReadOnlyList<string> UnsupportedPersonas { get; set; } = [];

    /// <summary>Gets or sets endpoints skipped or downgraded in coverage because the baseline owner persona lacked required roles (HTTP 403).</summary>
    public IReadOnlyList<string> SkippedRoleGatedEndpoints { get; set; } = [];

    /// <summary>Gets or sets the total number of authenticated endpoints whose owner baseline was evaluated.</summary>
    public int AuthenticatedOwnerEndpointsTotal { get; set; }

    /// <summary>Gets or sets the number of authenticated endpoints where the owner baseline returned HTTP 2xx without a structured error envelope.</summary>
    public int AuthenticatedOwnerEndpointsReached { get; set; }

    /// <summary>Gets or sets the number of authenticated endpoints where the owner baseline returned HTTP 2xx without using <c>OwnerBaselinePayloadOverrides</c>.</summary>
    public int AuthenticatedOwnerEndpointsReachedWithoutOverrides { get; set; }

    /// <summary>Gets or sets the number of authenticated endpoints where the owner baseline returned HTTP 2xx using an explicit entry from <c>OwnerBaselinePayloadOverrides</c>.</summary>
    public int AuthenticatedOwnerEndpointsUsingOverrides { get; set; }

    /// <summary>Gets or sets the number of authenticated endpoints where the owner baseline returned HTTP 2xx via a virtualized downstream stub (HTTP/gRPC) without real SQL evidence.</summary>
    public int AuthenticatedOwnerEndpointsReachedViaVirtualizedDownstream { get; set; }

    /// <summary>Gets or sets the HTTP status code distribution across evaluated owner baselines (for example <c>"200" -&gt; 12</c>, <c>"400" -&gt; 3</c>).</summary>
    public Dictionary<string, int> OwnerBaselineStatusDistribution { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Gets or sets per-endpoint diagnostic reasons for owner baselines that did not return a clean HTTP 2xx response.</summary>
    public Dictionary<string, string> OwnerBaselineNon2xxReasons { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Gets or sets non-public write endpoints without route entity parameters whose request body DTO accepts writable entity-identifier properties.</summary>
    public List<string> BodyIdBolaCandidateEndpoints { get; set; } = [];

    /// <summary>Gets or sets per-chain-type execution and verdict statistics merged from deep simulation modules.</summary>
    public IReadOnlyDictionary<string, FlowChainTypeStats> SimulationFlowChainsByType { get; set; } =
        new Dictionary<string, FlowChainTypeStats>(StringComparer.OrdinalIgnoreCase);

    /// <summary>Gets or sets resource-flow graph edge counts grouped by inference source (<c>Explicit</c>, <c>Name</c>, <c>Sql</c>, <c>Runtime</c>).</summary>
    public IReadOnlyDictionary<string, int> FlowGraphEdgesBySource { get; set; } =
        new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

    /// <summary>Gets or sets endpoint archetype classification summaries produced during flow simulation.</summary>
    public IReadOnlyList<EndpointArchetypeSummaryRecord> EndpointArchetypeSummary { get; set; } = [];

    /// <summary>Gets or sets the ratio of authenticated endpoints reached by the owner baseline (0.0 to 1.0; defaults to 1.0 when zero authenticated endpoints exist).</summary>
    public double AuthenticatedOwnerReachRatio { get; set; }

    /// <summary>Gets or sets the ratio of authenticated endpoints reached by the owner baseline without <c>OwnerBaselinePayloadOverrides</c> (0.0 to 1.0).</summary>
    public double AuthenticatedOwnerReachRatioWithoutOverrides { get; set; }

    /// <summary>Gets or sets the canonical Aspect 3 owner-reach metric: non-public endpoints whose owner baseline answered a genuine HTTP 2xx (not a structured error envelope, not a public HTML fallback shell) divided by total non-public endpoints evaluated (0.0 to 1.0).</summary>
    public double OwnerReach { get; set; }

    /// <summary>Gets or sets the invariant total number of non-public endpoints discovered in <see cref="MApiSecurityGraph"/>.</summary>
    public int AuthenticatedGraphEndpointsTotal { get; set; }

    /// <summary>Gets or sets owner reach computed against the invariant <see cref="AuthenticatedGraphEndpointsTotal"/> denominator (<c>AuthenticatedOwnerEndpointsReached / AuthenticatedGraphEndpointsTotal</c>).</summary>
    public double AuthenticatedGraphOwnerReach { get; set; }

    /// <summary>Gets or sets the pre-Wave-3.4 probed denominator: non-public endpoints probed during Phases 1–5 (plus any endpoint that succeeded during pre-telemetry self-healing).</summary>
    public int PhaseProbedOwnerEndpointsTotal { get; set; }

    /// <summary>Gets or sets owner reach computed against the pre-Wave-3.4 <see cref="PhaseProbedOwnerEndpointsTotal"/> denominator for apples-to-apples trend comparison.</summary>
    public double PhaseProbedOwnerReach { get; set; }

    /// <summary>Gets or sets a human-readable label explaining the denominator used for <see cref="OwnerReach"/>.</summary>
    public string OwnerReachDenominatorDefinition { get; set; } = "AllProbedNonPublicEndpoints";

    /// <summary>Gets or sets the breakdown of non-reached owner baseline endpoints grouped by canonical miss sub-reason (<c>UnresolvedId</c>, <c>ValidationRejected</c>, <c>MediaTypeMismatch</c>, <c>AdminOrRoleGated</c>, <c>OwnerAuthRefused</c>, <c>ConflictOrPrecondition</c>, <c>StructuredErrorEnvelope</c>, <c>PublicShell</c>, <c>DependencyFailed</c>, <c>EndpointTimedOut</c>, <c>ServerError</c>, <c>OtherNon2xx</c>).</summary>
    public Dictionary<string, int> OwnerReachMisses { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Gets or sets the flow coverage sufficiency verdict (<c>Sufficient</c> or <c>InsufficientOwnerCoverage</c>).</summary>
    public string FlowCoverageStatus { get; set; } = "Sufficient";

    /// <summary>Gets or sets the diagnostic explanation when <see cref="FlowCoverageStatus"/> is <c>InsufficientOwnerCoverage</c>.</summary>
    public string? FlowCoverageInsufficientReason { get; set; }

    /// <summary>Gets or sets the resolved effective 64-bit PRNG seed used for deep simulation in this audit run.</summary>
    public ulong SimulationSeed { get; set; }

    /// <summary>Gets or sets the canonical hexadecimal representation (<c>0x...</c>) of <see cref="SimulationSeed"/> for deterministic replay.</summary>
    public string? SimulationSeedHex { get; set; }

    /// <summary>Gets or sets per-persona operational preflight and runtime health statuses observed during deep simulation.</summary>
    public IReadOnlyList<SecurityPersonaOperationalStatusRecord> PersonaOperationalStatuses { get; set; } = [];

    /// <summary>Gets or sets scoped per-(Persona, EndpointId) capability verification records observed during deep simulation (retained under the historical property name for backward compatibility).</summary>
    public IReadOnlyList<SecurityPersonaResourceCapabilityRecord>? PersonaResourceCapabilities { get; set; }

    /// <summary>Gets or sets scoped per-(Persona, EndpointId) own-record self-control capability verification records observed during deep simulation.</summary>
    public IReadOnlyList<SecurityPersonaResourceCapabilityRecord>? PersonaEndpointCapabilities { get; set; }

    /// <summary>Gets or sets endpoints evaluated by ownership chains where zero attacker personas achieved a confirmed Fail or self-control-proven Pass.</summary>
    public IReadOnlyList<string>? OwnershipUnverifiedEndpoints { get; set; }

    /// <summary>Gets or sets a value indicating whether an explicit <c>TokenRevocationEndpointId</c> was declared for C5 live token revocation.</summary>
    public bool TokenRevocationEndpointDeclared { get; set; }

    /// <summary>Gets or sets a top-of-report coverage warning when C5 token revocation was not evaluated because <c>TokenRevocationEndpointId</c> was not declared on a token-authenticated application.</summary>
    public string? TokenRevocationCoverageWarning { get; set; }

    /// <summary>Gets or sets the number of HTTP simulation requests consumed by budgeted deep-simulation modules.</summary>
    public int SimulationRequestsUsed { get; set; }

    /// <summary>Gets or sets the configured maximum HTTP request budget for deep simulation.</summary>
    public int SimulationMaxRequests { get; set; }

    /// <summary>Gets or sets the total number of simulation chains skipped or truncated due to budget exhaustion.</summary>
    public int BudgetExhaustedChainsCount { get; set; }

    /// <summary>Gets or sets budget-exhausted chain counts grouped by chain type.</summary>
    public Dictionary<string, int>? BudgetExhaustedChainsByType { get; set; }

    /// <summary>Gets or sets empty read-only EF Core table names into which the scanner inserted a synthetic reference row for owner-reach evaluation.</summary>
    public IReadOnlyList<string> AutoSeededEmptyReadOnlyTables { get; set; } = [];

    /// <summary>
    /// Gets or sets detected scan-time dependency version drifts (GAP 118-1) where an assembly loaded into the
    /// scan process has a different version than the target application's pinned <c>.deps.json</c> version.
    /// Any non-framework drift is also elevated into <see cref="FidelityViolations"/> as a scan-quality failure.
    /// </summary>
    public IReadOnlyList<MDependencyVersionDriftRecord> DependencyVersionDrift { get; set; } = [];

    /// <summary>
    /// Gets or sets scan-quality fidelity violations (GAP 132-1), such as any non-framework assembly pinned by
    /// the target application drifting to a different loaded version under the scan. Treated as a scan-quality
    /// failure in summary/SARIF reports rather than an informational finding.
    /// </summary>
    public IReadOnlyList<MFidelityViolationRecord> FidelityViolations { get; set; } = [];

    /// <summary>
    /// Gets a value indicating whether any scan-quality fidelity violations were recorded.
    /// </summary>
    public bool HasFidelityViolations => FidelityViolations.Count > 0;

    /// <summary>
    /// Gets or sets the developer-facing coverage disclosure block summarizing owner reach,
    /// unreached endpoints by sub-reason, unsupported personas, and fidelity violations (DR-4).
    /// </summary>
    public MSecurityCoverageDisclosure? Disclosure { get; set; }

    /// <summary>Gets or sets the count of actionable findings in the default developer Security view (DR-5).</summary>
    public int DevViewFindingsCount { get; set; }

    /// <summary>Gets or sets the count of unsuppressed Resilience findings separated from the default Security view (DR-5).</summary>
    public int ResilienceFindingsCount { get; set; }

    /// <summary>Gets or sets the count of unsuppressed Hygiene findings separated from the default Security view (DR-5).</summary>
    public int HygieneFindingsCount { get; set; }
}

/// <summary>
/// Structured coverage disclosure rendered prominently in HTML, SARIF, and summary artifacts so developers
/// see exactly what the scan did and did not exercise (DR-4).
/// </summary>
public sealed class MSecurityCoverageDisclosure
{
    /// <summary>Gets or sets the canonical owner reach ratio over evaluated non-public endpoints (0.0 to 1.0).</summary>
    public double OwnerReach { get; set; }

    /// <summary>Gets or sets the number of non-public endpoints reached cleanly by an authenticated owner.</summary>
    public int OwnerEndpointsReached { get; set; }

    /// <summary>Gets or sets the complete evaluated non-public endpoint denominator.</summary>
    public int OwnerEndpointsEvaluatedTotal { get; set; }

    /// <summary>Gets or sets the pre-self-healing probed non-public endpoint denominator.</summary>
    public int PhaseProbedEndpointsTotal { get; set; }

    /// <summary>Gets or sets owner reach computed against <see cref="PhaseProbedEndpointsTotal"/>.</summary>
    public double PhaseProbedOwnerReach { get; set; }

    /// <summary>Gets or sets the invariant graph non-public endpoint denominator.</summary>
    public int GraphNonPublicEndpointsTotal { get; set; }

    /// <summary>Gets or sets owner reach computed against <see cref="GraphNonPublicEndpointsTotal"/>.</summary>
    public double GraphOwnerReach { get; set; }

    /// <summary>Gets or sets the count of endpoints not exercised cleanly by an authenticated owner.</summary>
    public int UnreachedEndpointsCount { get; set; }

    /// <summary>Gets or sets the denominator used in <see cref="PlainSummary"/>.</summary>
    public int TotalEndpointsCount { get; set; }

    /// <summary>Gets or sets unreached endpoint counts grouped by miss sub-reason.</summary>
    public Dictionary<string, int> UnreachedEndpointsByReason { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Gets or sets unreached endpoint identifiers grouped by miss sub-reason.</summary>
    public Dictionary<string, IReadOnlyList<string>> UnreachedEndpointIdsByReason { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Gets or sets security personas unsupported by the active authentication adapter.</summary>
    public IReadOnlyList<string> UnsupportedPersonas { get; set; } = [];

    /// <summary>Gets or sets scan-quality dependency fidelity violations observed during the run.</summary>
    public IReadOnlyList<MFidelityViolationRecord> FidelityViolations { get; set; } = [];

    /// <summary>
    /// Gets or sets the plain-language coverage disclosure sentence:
    /// <c>"{N} of {M} endpoints were not exercised by an authenticated owner; absence of findings there is not evidence of safety."</c>
    /// </summary>
    public string PlainSummary { get; set; } = string.Empty;
}

/// <summary>
/// Records a single scan-time dependency version drift between the target application's <c>.deps.json</c>
/// pinned version and the assembly version actually loaded in the scan process (GAP 118-1).
/// </summary>
public sealed record MDependencyVersionDriftRecord(
    string PackageOrAssembly,
    string AppPinnedVersion,
    string LoadedVersion,
    string? DepsJsonPath = null);

/// <summary>
/// Records a scan-quality fidelity violation (GAP 132-1), such as a pinned non-framework dependency
/// being lifted or replaced by the scanner/harness environment.
/// </summary>
public sealed record MFidelityViolationRecord(
    string Category,
    string Severity,
    string PackageOrAssembly,
    string AppPinnedVersion,
    string LoadedVersion,
    string Message,
    string? DepsJsonPath = null);

/// <summary>
/// Structured owner-baseline reachability and Body-ID BOLA scope telemetry published into
/// <c>ISecurityTestHostContext.Properties</c> under <see cref="PropertyKey"/>.
/// </summary>
public sealed class SecurityOwnerBaselineTelemetry
{
    /// <summary>Well-known host context property key for owner-baseline telemetry.</summary>
    public const string PropertyKey = "Muonroi.SecurityTesting.OwnerBaselineTelemetry";

    /// <summary>Well-known host context property key for per-endpoint owner-baseline JSON payload overrides (<c>IReadOnlyDictionary&lt;string, string&gt;</c> mapping <c>EndpointId -&gt; JSON body</c>).</summary>
    public const string OwnerBaselinePayloadOverridesPropertyKey = "Muonroi.SecurityTesting.OwnerBaselinePayloadOverrides";

    /// <summary>Well-known host context property key publishing protected security persona subject IDs that must not be targeted by destructive probes.</summary>
    public const string ProtectedPersonaIdsPropertyKey = "Muonroi.SecurityTesting.ProtectedPersonaIds";

    /// <summary>Well-known host context property key for disposable Tenant-A target entity IDs (<c>IReadOnlyDictionary&lt;string, string&gt;</c> mapping field/entity hint such as <c>"userId"</c> to a disposable non-persona ID).</summary>
    public const string DisposableTargetEntityIdsPropertyKey = "Muonroi.SecurityTesting.DisposableTargetEntityIds";

    /// <summary>Gets or sets the total number of authenticated endpoints whose owner baseline was evaluated.</summary>
    public int AuthenticatedOwnerEndpointsTotal { get; set; }

    /// <summary>Gets or sets the number of authenticated endpoints where the owner baseline returned HTTP 2xx without a structured error envelope.</summary>
    public int AuthenticatedOwnerEndpointsReached { get; set; }

    /// <summary>Gets or sets the number of authenticated endpoints where the owner baseline returned HTTP 2xx without using <c>OwnerBaselinePayloadOverrides</c>.</summary>
    public int AuthenticatedOwnerEndpointsReachedWithoutOverrides { get; set; }

    /// <summary>Gets or sets the number of authenticated endpoints where the owner baseline returned HTTP 2xx using an explicit entry from <c>OwnerBaselinePayloadOverrides</c>.</summary>
    public int AuthenticatedOwnerEndpointsUsingOverrides { get; set; }

    /// <summary>Gets or sets the number of authenticated endpoints where the owner baseline returned HTTP 2xx via a virtualized downstream stub (HTTP/gRPC) without real SQL evidence.</summary>
    public int AuthenticatedOwnerEndpointsReachedViaVirtualizedDownstream { get; set; }

    /// <summary>Gets or sets the HTTP status code distribution across evaluated owner baselines.</summary>
    public Dictionary<string, int> OwnerBaselineStatusDistribution { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Gets or sets per-endpoint diagnostic reasons for owner baselines that did not return a clean HTTP 2xx response.</summary>
    public Dictionary<string, string> OwnerBaselineNon2xxReasons { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Gets or sets non-public write endpoints without route entity parameters whose request body DTO accepts writable entity-identifier properties.</summary>
    public List<string> BodyIdBolaCandidateEndpoints { get; set; } = [];

    /// <summary>Gets or sets per-chain-type execution and verdict statistics merged from deep simulation modules.</summary>
    public IReadOnlyDictionary<string, FlowChainTypeStats> SimulationFlowChainsByType { get; set; } =
        new Dictionary<string, FlowChainTypeStats>(StringComparer.OrdinalIgnoreCase);

    /// <summary>Gets or sets resource-flow graph edge counts grouped by inference source (<c>Explicit</c>, <c>Name</c>, <c>Sql</c>, <c>Runtime</c>).</summary>
    public IReadOnlyDictionary<string, int> FlowGraphEdgesBySource { get; set; } =
        new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

    /// <summary>Gets or sets endpoint archetype classification summaries produced during flow simulation.</summary>
    public IReadOnlyList<EndpointArchetypeSummaryRecord> EndpointArchetypeSummary { get; set; } = [];

    /// <summary>Gets or sets the ratio of authenticated endpoints reached by the owner baseline (0.0 to 1.0; defaults to 1.0 when zero authenticated endpoints exist).</summary>
    public double AuthenticatedOwnerReachRatio { get; set; }

    /// <summary>Gets or sets the ratio of authenticated endpoints reached by the owner baseline without <c>OwnerBaselinePayloadOverrides</c> (0.0 to 1.0).</summary>
    public double AuthenticatedOwnerReachRatioWithoutOverrides { get; set; }

    /// <summary>Gets or sets the canonical Aspect 3 owner-reach metric: non-public endpoints whose owner baseline answered a genuine HTTP 2xx (not a structured error envelope, not a public HTML fallback shell) divided by total non-public endpoints evaluated (0.0 to 1.0).</summary>
    public double OwnerReach { get; set; }

    /// <summary>Gets or sets the invariant total number of non-public endpoints discovered in <see cref="MApiSecurityGraph"/>.</summary>
    public int AuthenticatedGraphEndpointsTotal { get; set; }

    /// <summary>Gets or sets owner reach computed against the invariant <see cref="AuthenticatedGraphEndpointsTotal"/> denominator.</summary>
    public double AuthenticatedGraphOwnerReach { get; set; }

    /// <summary>Gets or sets the pre-Wave-3.4 probed denominator: non-public endpoints probed during Phases 1–5 (plus any endpoint that succeeded during pre-telemetry self-healing).</summary>
    public int PhaseProbedOwnerEndpointsTotal { get; set; }

    /// <summary>Gets or sets owner reach computed against the pre-Wave-3.4 <see cref="PhaseProbedOwnerEndpointsTotal"/> denominator.</summary>
    public double PhaseProbedOwnerReach { get; set; }

    /// <summary>Gets or sets a human-readable label explaining the denominator used for <see cref="OwnerReach"/>.</summary>
    public string OwnerReachDenominatorDefinition { get; set; } = "AllProbedNonPublicEndpoints";

    /// <summary>Gets or sets the breakdown of non-reached owner baseline endpoints grouped by canonical miss sub-reason (<c>UnresolvedId</c>, <c>ValidationRejected</c>, <c>MediaTypeMismatch</c>, <c>AdminOrRoleGated</c>, <c>OwnerAuthRefused</c>, <c>ConflictOrPrecondition</c>, <c>StructuredErrorEnvelope</c>, <c>PublicShell</c>, <c>DependencyFailed</c>, <c>EndpointTimedOut</c>, <c>ServerError</c>, <c>OtherNon2xx</c>).</summary>
    public Dictionary<string, int> OwnerReachMisses { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Gets or sets the flow coverage sufficiency verdict (<c>Sufficient</c> or <c>InsufficientOwnerCoverage</c>).</summary>
    public string FlowCoverageStatus { get; set; } = "Sufficient";

    /// <summary>Gets or sets the diagnostic explanation when <see cref="FlowCoverageStatus"/> is <c>InsufficientOwnerCoverage</c>.</summary>
    public string? FlowCoverageInsufficientReason { get; set; }

    /// <summary>Gets or sets proven successful <c>AuthorizedOwner</c> baseline request samples keyed by <c>EndpointId</c>.</summary>
    public Dictionary<string, SecuritySuccessfulOwnerBaselineSample> SuccessfulOwnerBaselines { get; set; } =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Gets or sets empty read-only EF Core table names into which the scanner inserted a synthetic reference row for owner-reach evaluation.</summary>
    public List<string> AutoSeededEmptyReadOnlyTables { get; set; } = [];
}

/// <summary>
/// Captures a proven successful <c>AuthorizedOwner</c> baseline HTTP probe (resolved URI, entity identifier,
/// request JSON payload, and 2xx status code) so downstream simulation chains can reuse valid payloads and IDs.
/// </summary>
/// <param name="EndpointId">Canonical endpoint identifier (for example <c>PUT /api/v1/mdm/ports/{code}</c>).</param>
/// <param name="ResolvedUri">Materialized relative URI that succeeded during owner baseline probing.</param>
/// <param name="EntityId">Optional entity identifier resolved or targeted during the successful owner baseline probe.</param>
/// <param name="RequestBodyJson">Optional JSON request payload that succeeded during the owner baseline probe.</param>
/// <param name="StatusCode">Observed HTTP 2xx status code returned to <c>AuthorizedOwner</c>.</param>
public sealed record SecuritySuccessfulOwnerBaselineSample(
    string EndpointId,
    string ResolvedUri,
    string? EntityId,
    string? RequestBodyJson,
    int StatusCode);

/// <summary>
/// Structured execution and observability record for a non-HTTP surface (gRPC method, Kafka/Event consumer,
/// background job/worker, or SignalR hub/method) so audit reports distinguish discovered, invoked,
/// handler-reached, invalid-setup, and not-evaluated states explicitly.
/// </summary>
public sealed class SecurityAsyncSurfaceRecord
{
    /// <summary>Gets or sets the surface category (<c>GrpcMethod</c>, <c>EventConsumer</c>, <c>BackgroundJob</c>, <c>SignalRHub</c>).</summary>
    public string SurfaceKind { get; set; } = string.Empty;

    /// <summary>Gets or sets the declaring service, consumer, worker, or hub type name.</summary>
    public string ServiceName { get; set; } = string.Empty;

    /// <summary>Gets or sets the method, handler, or event name.</summary>
    public string MemberName { get; set; } = string.Empty;

    /// <summary>Gets or sets the canonical target identifier (for example <c>GRPC /pkg.Svc/Method</c> or <c>EVENT Handler&lt;Msg&gt;</c>).</summary>
    public string Target { get; set; } = string.Empty;

    /// <summary>Gets or sets the execution status (<c>Discovered</c>, <c>AuthRejected</c>, <c>ReachedHandler</c>, <c>Executed</c>, <c>InvalidProbeSetup</c>, <c>NotEvaluated</c>, <c>Crashed</c>).</summary>
    public string Status { get; set; } = "Discovered";

    /// <summary>Gets or sets the number of probes or cycles executed against this surface.</summary>
    public int ProbesRun { get; set; }

    /// <summary>Gets or sets the number of SQL read commands observed via EF Core or ADO.NET/Dapper listeners.</summary>
    public int ObservedSqlReads { get; set; }

    /// <summary>Gets or sets the number of SQL write commands observed via EF Core or ADO.NET/Dapper listeners.</summary>
    public int ObservedSqlWrites { get; set; }

    /// <summary>Gets or sets the count of warning logs emitted while exercising this surface.</summary>
    public int LogWarnings { get; set; }

    /// <summary>Gets or sets the count of error logs emitted while exercising this surface.</summary>
    public int LogErrors { get; set; }

    /// <summary>Gets or sets an optional summary of any exception encountered during probing.</summary>
    public string? ExceptionSummary { get; set; }

    /// <summary>Gets or sets diagnostic notes (for example idempotency evaluation status or internal-port posture).</summary>
    public string? Notes { get; set; }

    /// <summary>Gets or sets structured per-phase execution outcomes (for example <c>AmbientFreePoisonPill</c>, <c>BootstrappedPoisonPill</c>, <c>ValidEvent</c>, <c>DuplicateRedelivery</c>, <c>CrossTenantProbe</c>).</summary>
    public IReadOnlyList<SecurityAsyncPhaseOutcome>? PhaseOutcomes { get; set; }
}

/// <summary>
/// Structured outcome of an individual probe phase executed against an async surface (for example an event consumer).
/// </summary>
/// <param name="Phase">Logical phase name (for example <c>ValidEvent</c>, <c>AmbientFreePoisonPill</c>, <c>BootstrappedPoisonPill</c>, <c>DuplicateRedelivery</c>, <c>CrossTenantProbe</c>).</param>
/// <param name="Outcome">Machine-readable phase verdict (for example <c>Completed</c>, <c>CompletedNoBusinessEffect</c>, <c>Rejected</c>, <c>NotEvaluated</c>, <c>DiFailedWithoutTenant</c>, <c>Exception</c>).</param>
/// <param name="SqlReads">Number of SQL read commands observed during this phase.</param>
/// <param name="SqlWrites">Number of substantive SQL write commands observed during this phase.</param>
/// <param name="Details">Optional diagnostic context (for example exception type or tenant rejection detail).</param>
public sealed record SecurityAsyncPhaseOutcome(
    string Phase,
    string Outcome,
    int SqlReads = 0,
    int SqlWrites = 0,
    string? Details = null);

/// <summary>
/// Runtime provenance record identifying an exact loaded <c>Muonroi.SecurityTesting*</c> binary.
/// </summary>
public sealed record SecurityRuntimeAssemblyProvenance(
    string AssemblyName,
    string Version,
    string InformationalVersion,
    string Sha256);

/// <summary>
/// Explicit verification ledger entry proving that a security oracle actively evaluated an endpoint
/// and recorded a <c>Pass</c>, <c>Fail</c>, or <c>NotEvaluated</c> outcome (for example <c>MSEC101</c>
/// authoritative-claim parity or <c>MSEC103</c> cross-tenant BOLA verification) so review audits have
/// complete oracle parity for every evaluated endpoint.
/// </summary>
/// <param name="RuleId">The canonical rule identifier evaluated (for example <c>MSEC101</c> or <c>MSEC103</c>).</param>
/// <param name="Persona">The security persona evaluated (for example <c>CrossTenantAttacker</c> or <c>TenantHeaderClaimMismatch</c>).</param>
/// <param name="EndpointId">The evaluated endpoint identifier (for example <c>GET /api/v1/workspaces/{id}</c>).</param>
/// <param name="Outcome">The oracle verification outcome (<c>Pass</c>, <c>Fail</c>, or <c>NotEvaluated</c>).</param>
/// <param name="StatusCode">The HTTP status code returned to the probed persona, or <c>0</c> when no probe request could be dispatched.</param>
/// <param name="Reason">The machine-readable reason code explaining the verification outcome.</param>
/// <param name="Details">Optional diagnostic details (for example <c>OwnerStatus</c>, <c>TargetEntityId</c>, <c>EntitySeedSource</c>, and <c>DbObservation</c>).</param>
/// <param name="OwnerStatusCode">Optional HTTP status code observed for the <c>AuthorizedOwner</c> baseline on the same resource and target entity, when captured.</param>
/// <param name="OwnerDataState">Optional classification of the <c>AuthorizedOwner</c> baseline response body (<c>NonEmptyData</c>, <c>EmptyOrNull</c>, <c>NonJson</c>, or <c>NotCaptured</c>) so empty-response PASS vs NotEvaluated verdicts are transparent.</param>
public sealed record SecurityOracleVerificationRecord(
    string RuleId,
    string Persona,
    string EndpointId,
    string Outcome,
    int StatusCode,
    string Reason,
    string? Details = null,
    int? OwnerStatusCode = null,
    string? OwnerDataState = null);

/// <summary>
/// Sanitized forensic telemetry record for a single cross-service HTTP or HTTP/2 gRPC hop observed inside
/// a multi-service <c>SecurityMeshHost</c> audit run.
/// </summary>
/// <param name="SourceService">Logical name of the calling service.</param>
/// <param name="TargetService">Logical name of the peer destination service.</param>
/// <param name="Method">HTTP method executed (for example <c>POST</c> for gRPC or <c>GET</c>).</param>
/// <param name="RequestUri">Sanitized outbound request URI (excluding query secrets/tokens).</param>
/// <param name="StatusCode">HTTP status code returned by the peer service, or <c>0</c> when the hop threw an exception or timed out.</param>
/// <param name="GrpcStatus">Optional HTTP/2 <c>grpc-status</c> trailer or header value when the hop was a gRPC call.</param>
/// <param name="TimestampUtc">UTC timestamp when the hop completed.</param>
/// <param name="CorrelationId">Optional trace/correlation identifier linking the hop to its originating probe.</param>
/// <param name="IsVirtualized"><see langword="false"/> when served by a real in-process peer service; <see langword="true"/> when served by a synthetic stub.</param>
/// <param name="ExceptionSummary">Optional sanitized exception summary when the hop failed or timed out.</param>
/// <param name="ElapsedMs">Optional round-trip latency in milliseconds.</param>
/// <param name="PeerSqlReadCount">Number of SQL <c>SELECT</c> commands executed by the target peer service during this hop.</param>
/// <param name="PeerSqlWriteCount">Number of substantive (non-infrastructure) SQL write commands executed by the target peer service during this hop.</param>
/// <param name="PeerSqlWriteTables">Optional distinct ordered list of substantive table names mutated by the target peer service during this hop, or <see langword="null"/> when no substantive writes occurred.</param>
/// <param name="PeerSqlReferencedIds">Optional distinct sanitized entity identifier values (GUIDs or positive ID parameters, never secrets) referenced by non-infrastructure SQL commands executed by the target peer service during this hop, or <see langword="null"/> when SQL parameter capture was unavailable.</param>
public sealed record SecurityMeshCallTelemetry(
    string SourceService,
    string TargetService,
    string Method,
    string RequestUri,
    int StatusCode,
    string? GrpcStatus,
    DateTimeOffset TimestampUtc,
    string? CorrelationId,
    bool IsVirtualized,
    string? ExceptionSummary = null,
    long? ElapsedMs = null,
    int PeerSqlReadCount = 0,
    int PeerSqlWriteCount = 0,
    IReadOnlyList<string>? PeerSqlWriteTables = null,
    IReadOnlyList<string>? PeerSqlReferencedIds = null);

/// <summary>
/// Sanitized forensic record of an external outbound HTTP/HTTPS call blocked in-process during a security audit,
/// including calls that bypassed <c>IHttpClientFactory</c> (for example raw <c>HttpClient</c>, raw <c>SocketsHttpHandler</c>,
/// or third-party HTTP wrappers) and were intercepted by the process-wide loopback block proxy.
/// </summary>
/// <param name="HttpMethod">HTTP method or protocol marker observed for the blocked call.</param>
/// <param name="RequestUri">Sanitized target external URI that was prevented from leaving the host.</param>
/// <param name="Reason">Machine-readable named reason explaining why and how the call was blocked.</param>
/// <param name="InterceptedAtUtc">UTC timestamp when the outbound call was blocked.</param>
/// <param name="TraceId">Optional active distributed trace identifier, if any.</param>
/// <param name="CorrelationId">Optional active probe correlation identifier, if any.</param>
public sealed record SecurityBlockedOutboundCallRecord(
    string HttpMethod,
    string RequestUri,
    string Reason,
    DateTimeOffset InterceptedAtUtc,
    string? TraceId = null,
    string? CorrelationId = null);

/// <summary>
/// Sanitized forensic record of an outbound network connection or HTTP request that bypassed the
/// proxy guard (for example raw TCP / SMTP, <c>SocketsHttpHandler { UseProxy = false }</c>, a custom
/// <c>Proxy</c>, or a pre-used <c>HttpClient</c>) and was observed by the process-wide
/// <c>System.Net.Sockets</c> / <c>System.Net.Http</c> <c>EventListener</c> layer.
/// </summary>
/// <param name="Reason">Machine-readable reason code (<c>OutboundEscaped</c>).</param>
/// <param name="Address">Destination network address (<c>ip:port</c> or <c>scheme://host:port/path</c>) reached outside allowed loopback/database endpoints.</param>
/// <param name="Source">Active endpoint identifier (<c>METHOD /route</c>) that triggered the escape, or <c>background</c> when no probe was running.</param>
/// <param name="Transport">Telemetry layer that observed the escape (<c>SocketConnect</c> or <c>HttpRequest</c>).</param>
/// <param name="ObservedAtUtc">UTC timestamp when the escape was observed.</param>
/// <param name="TraceId">Optional active distributed trace identifier, if any.</param>
/// <param name="CorrelationId">Optional active probe correlation identifier, if any.</param>
public sealed record SecurityOutboundEscapeRecord(
    string Reason,
    string Address,
    string Source,
    string Transport,
    DateTimeOffset ObservedAtUtc,
    string? TraceId = null,
    string? CorrelationId = null);

/// <summary>
/// Consolidated result of an OSS + optional Enterprise security and validation coverage audit run.
/// </summary>
public sealed class MSecurityAuditReport
{
    /// <summary>Gets or sets the extracted five-layer API security graph.</summary>
    public MApiSecurityGraph Graph { get; set; } = new();

    /// <summary>Gets or sets all findings (including baseline-suppressed findings marked via <see cref="MSecurityFinding.IsSuppressedByBaseline"/>).</summary>
    public IReadOnlyList<MSecurityFinding> Findings { get; set; } = [];

    /// <summary>Gets or sets the multi-axis execution coverage metrics.</summary>
    public MSecurityCoverageAxisReport Coverage { get; set; } = new();

    /// <summary>Gets or sets the exported compliance evidence pack path when Enterprise audit is active.</summary>
    public string? EvidencePackFilePath { get; set; }

    /// <summary>Gets or sets the SHA-256 digest of the exported compliance evidence pack when Enterprise audit is active.</summary>
    public string? EvidencePackSha256 { get; set; }

    /// <summary>
    /// Gets or sets deterministic multi-step flow transcripts (including delta-debugged minimal steps)
    /// captured for failing combinatorial flows (<c>MSEC303</c> / <c>MSEC308</c>).
    /// </summary>
    public IReadOnlyList<SecurityFlowTranscript> FlowTranscripts { get; set; } = [];

    /// <summary>Gets or sets explicit execution records for discovered gRPC, event consumer, background job, and SignalR surfaces.</summary>
    public IReadOnlyList<SecurityAsyncSurfaceRecord> AsyncSurfaceExecution { get; set; } = [];

    /// <summary>Gets or sets loaded <c>Muonroi.SecurityTesting*</c> assembly versions and SHA-256 hashes for audit provenance.</summary>
    public IReadOnlyList<SecurityRuntimeAssemblyProvenance> RuntimeProvenance { get; set; } = [];

    /// <summary>Gets or sets explicit oracle PASS/skip verification records (for example <c>MSEC101</c> owner-parity and <c>MSEC103</c> empty/404 denials).</summary>
    public IReadOnlyList<SecurityOracleVerificationRecord> OracleVerifications { get; set; } = [];

    /// <summary>Gets or sets the canonical SHA-256 digest of the finalized <see cref="Graph"/> (including <see cref="MApiSecurityGraph.AsyncSurfaces"/>).</summary>
    public string? FinalGraphSha256 { get; set; }

    /// <summary>Gets or sets sanitized cross-service HTTP/gRPC hop telemetry recorded when auditing inside a multi-service mesh.</summary>
    public IReadOnlyList<SecurityMeshCallTelemetry> MeshCrossServiceCalls { get; set; } = [];

    /// <summary>
    /// Gets or sets sanitized records of external outbound HTTP/HTTPS calls that were blocked in-process
    /// during the audit (including calls that bypassed <c>IHttpClientFactory</c> and were intercepted by the
    /// process-wide loopback block proxy), each carrying a machine-readable named reason.
    /// </summary>
    public IReadOnlyList<SecurityBlockedOutboundCallRecord> BlockedOutboundExternalCalls { get; set; } = [];

    /// <summary>
    /// Gets or sets sanitized records of outbound connections or HTTP requests that escaped the proxy guard
    /// (raw TCP, <c>UseProxy = false</c>, custom <c>Proxy</c>, or pre-used clients) and were observed by the
    /// lower <c>System.Net.Sockets</c> / <c>System.Net.Http</c> <c>EventListener</c> layer.
    /// </summary>
    public IReadOnlyList<SecurityOutboundEscapeRecord> OutboundEscapedCalls { get; set; } = [];

    /// <summary>
    /// Gets or sets a value indicating whether the process-wide <c>System.Net.Sockets</c> / <c>System.Net.Http</c>
    /// outbound escape monitor was active during this audit run.
    /// </summary>
    public bool OutboundEscapeMonitorActive { get; set; }

    /// <summary>
    /// Gets a value indicating whether the audit verified that nothing left the machine: <see langword="true"/>
    /// only when <see cref="OutboundEscapeMonitorActive"/> is <see langword="true"/> and
    /// <see cref="OutboundEscapedCalls"/> is empty.
    /// </summary>
    public bool OutboundIsolationVerified => OutboundEscapeMonitorActive && OutboundEscapedCalls.Count == 0;

    /// <summary>
    /// Gets a concise human-readable summary of outbound network isolation for the executive report.
    /// Claims "nothing left the machine" only when <see cref="OutboundIsolationVerified"/> is <see langword="true"/>.
    /// </summary>
    public string OutboundIsolationStatus => OutboundIsolationVerified
        ? "Verified: nothing left the machine (outbound escape monitor active, 0 escapes)"
        : (!OutboundEscapeMonitorActive
            ? "Unverified: outbound escape monitor was not active during this scan"
            : $"Escaped: {OutboundEscapedCalls.Count} outbound connection(s) escaped the proxy guard");

    /// <summary>Gets or sets startup environment or health-check gaps detected during host preflight (for example unhealthy readiness probes).</summary>
    public IReadOnlyList<string> EnvironmentHealthGaps { get; set; } = [];

    /// <summary>Gets or sets a structured summary of the startup readiness preflight probe (for example <c>Healthy (HTTP 200; Checks=eventbus-outbox:Healthy)</c> or <c>TimedOut</c>).</summary>
    public string? StartupReadinessStatus { get; set; }

    /// <summary>
    /// Gets or sets the canonical summary JSON file path written automatically by the orchestrator when
    /// <c>SummaryOutputPath</c>, <c>SarifOutputPath</c>, or <c>HtmlReportOutputPath</c> is configured.
    /// </summary>
    public string? CanonicalSummaryOutputPath { get; set; }

    /// <summary>
    /// Gets or sets the minimum finding severity that fails the CI gate (<see cref="HasBlockingFailures"/>).
    /// Defaults to <see cref="MSecuritySeverity.Low"/> so informational findings (<see cref="MSecuritySeverity.Info"/>)
    /// never block releases.
    /// </summary>
    public MSecuritySeverity MinimumBlockingSeverity { get; set; } = MSecuritySeverity.Low;

    /// <summary>
    /// Gets a value indicating whether the audit contains any unsuppressed findings at or above
    /// <see cref="MinimumBlockingSeverity"/> that must fail a CI gate.
    /// </summary>
    public bool HasBlockingFailures => Findings.Any(
        f => !f.IsSuppressedByBaseline
            && !f.IsBehavioralVerified
            && f.Severity >= MinimumBlockingSeverity);
}

/// <summary>
/// Extracts the five-layer <see cref="MApiSecurityGraph"/> from a configured application <see cref="IServiceProvider"/>.
/// </summary>
public interface IApiAnatomyScanner
{
    /// <summary>
    /// Scans endpoint metadata, Mediator handlers, FluentValidation descriptors, EF Core models, and RuleFlows.
    /// </summary>
    /// <param name="serviceProvider">The root or scoped service provider of the target application host.</param>
    /// <returns>The populated <see cref="MApiSecurityGraph"/>.</returns>
    MApiSecurityGraph Scan(IServiceProvider serviceProvider);
}

/// <summary>
/// Custom hook allowing applications with complex domain invariants to seed baseline records for a given tenant and user
/// before stateful BOLA, BFLA, and Mass Assignment probes execute.
/// </summary>
public interface ISecurityDataSeeder
{
    /// <summary>
    /// Seeds domain entities owned by the specified <paramref name="tenantId"/> and <paramref name="userId"/>.
    /// </summary>
    /// <param name="serviceProvider">A scoped service provider bound to the test host.</param>
    /// <param name="tenantId">The owner tenant identifier (for example Tenant A).</param>
    /// <param name="userId">The owner user identifier (for example User A).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A dictionary mapping route template or entity name keys to seeded entity identifier strings.</returns>
    Task<IReadOnlyDictionary<string, string>> SeedAsync(
        IServiceProvider serviceProvider,
        string tenantId,
        string userId,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Abstraction over the in-process security test host passed from the OSS runner to an optional Enterprise plugin.
/// </summary>
public interface ISecurityTestHostContext
{
    /// <summary>Gets the root <see cref="IServiceProvider"/> of the in-process test host.</summary>
    IServiceProvider Services { get; }

    /// <summary>Gets shared key/value state collected by host spies and interceptors.</summary>
    IDictionary<string, object?> Properties { get; }

    /// <summary>Creates an <see cref="HttpClient"/> wired to the in-process test server.</summary>
    /// <returns>An in-process <see cref="HttpClient"/>.</returns>
    HttpClient CreateClient();
}

/// <summary>
/// Result returned by <see cref="ISecuritySuiteEnterprisePlugin"/> to merge into the unified <see cref="MSecurityAuditReport"/>.
/// </summary>
public sealed class MSecurityEnterpriseRunResult
{
    /// <summary>Gets or sets findings detected by Enterprise BOLA/BFLA/Mass-Assignment/IAST probes.</summary>
    public IReadOnlyList<MSecurityFinding> Findings { get; set; } = [];

    /// <summary>Gets or sets the count of persona probes executed.</summary>
    public int PersonaProbesExecuted { get; set; }

    /// <summary>Gets or sets the count of IAST sink probes executed.</summary>
    public int IastProbesExecuted { get; set; }

    /// <summary>Gets or sets the count of business-logic scenario probes executed.</summary>
    public int BusinessLogicProbesExecuted { get; set; }

    /// <summary>Gets or sets the written compliance evidence pack file path, if enabled.</summary>
    public string? EvidencePackFilePath { get; set; }

    /// <summary>Gets or sets the SHA-256 hash of the written compliance evidence pack, if enabled.</summary>
    public string? EvidencePackSha256 { get; set; }

    /// <summary>Gets or sets persona names reported as unsupported by the active auth adapter.</summary>
    public IReadOnlyList<string> UnsupportedPersonas { get; set; } = [];

    /// <summary>Gets or sets endpoints where the baseline owner persona lacked required roles (HTTP 403).</summary>
    public IReadOnlyList<string> SkippedRoleGatedEndpoints { get; set; } = [];

    /// <summary>Gets or sets explicit PASS verification records produced by Enterprise oracles (<c>MSEC101</c>, <c>MSEC103</c>).</summary>
    public IReadOnlyList<SecurityOracleVerificationRecord> OracleVerifications { get; set; } = [];
}

/// <summary>
/// Optional commercial plugin interface implemented by <c>Muonroi.SecurityTesting.Enterprise</c>
/// so <c>Muonroi.SecurityTesting</c> (OSS) can invoke Enterprise runtime probes via DI without a reverse package reference.
/// </summary>
public interface ISecuritySuiteEnterprisePlugin
{
    /// <summary>
    /// Executes 7-persona BOLA/BFLA, Mass Assignment, IAST sink verification, and compliance evidence export.
    /// </summary>
    /// <param name="hostContext">The active in-process security test host context.</param>
    /// <param name="graph">The scanned five-layer API security graph.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The enterprise audit execution result.</returns>
    Task<MSecurityEnterpriseRunResult> ExecuteEnterpriseAuditAsync(
        ISecurityTestHostContext hostContext,
        MApiSecurityGraph graph,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Optional post-simulation hook invoked by the orchestrator AFTER all OSS, Enterprise, business-logic,
    /// IAST, and deep-simulation phases have completed so the Runtime Role Matrix runs last without altering
    /// state needed by any earlier phase and deduplicates against all prior findings.
    /// </summary>
    /// <param name="hostContext">The active in-process security test host context.</param>
    /// <param name="graph">The scanned five-layer API security graph.</param>
    /// <param name="priorFindings">All findings already produced by prior audit phases.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The post-simulation role-matrix findings and oracle records, or <see langword="null"/> if not applicable.</returns>
    Task<MSecurityEnterpriseRunResult?> ExecutePostSimulationRoleMatrixAsync(
        ISecurityTestHostContext hostContext,
        MApiSecurityGraph graph,
        IReadOnlyList<MSecurityFinding> priorFindings,
        CancellationToken cancellationToken = default)
        => Task.FromResult<MSecurityEnterpriseRunResult?>(null);

    /// <summary>
    /// Optional post-consolidation hook invoked by the orchestrator after all OSS, Enterprise, IAST, and deep-simulation
    /// stages finish so the compliance evidence pack seals the complete consolidated findings and exact total probe counts.
    /// </summary>
    /// <param name="report">The finalized consolidated audit report.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Updated evidence pack path and SHA-256 hash.</returns>
    Task<(string? EvidencePackFilePath, string? EvidencePackSha256)> FinalizeEvidencePackAsync(
        MSecurityAuditReport report,
        CancellationToken cancellationToken = default)
        => Task.FromResult((report.EvidencePackFilePath, report.EvidencePackSha256));
}
