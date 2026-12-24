# Business-Logic Scenario Packs & Extended IAST Sink Probes

Beyond static OWASP policy gates (`MSEC001`–`MSEC004`) and 1-at-a-time validation boundary mutations, `SecurityAuditOrchestrator` executes two extensible runtime engines:

- **Phase 6 — Business-Logic Attack Scenarios (`MSEC201`–`MSEC205`)** via `ISecurityAttackScenario` and the fluent `SecurityScenarioBuilder` DSL.
- **Phase 7 — Extended IAST Sink Probes (`MSEC108`–`MSEC113`)** via `ISecurityIastProbe`.

All built-in OSS packs and probes run automatically with zero extra configuration and are fully toggleable via `MuonroiSecurityTestOptions`.

---

## Built-In Business-Logic Attack Packs (`MSEC201`–`MSEC205`)

| Rule ID | Pack Class | Tier | Auto-Discovery Trigger | What It Probes & Flags |
| --- | --- | --- | --- | --- |
| `MSEC201` | `ConcurrencyRaceConditionPack` | **Enterprise** | Mutating routes matching keywords: `redeem`, `claim`, `transfer`, `withdraw`, `consume`, `quota`, `checkout`, `purchase`, `coupon`, `voucher`, `credit`, `debit`, `reserve`, `allocate` | Launches `RaceConditionBurstSize` (default `8`) identical requests simultaneously behind a `TaskCompletionSource` barrier. Flags single-use endpoints accepting `> 1` HTTP `2xx` (TOCTOU double-spend) or any HTTP `5xx` / unhandled concurrency exception (`CWE-362`, `API6:2023`, `A04:2025`). |
| `MSEC202` | `PrivilegeEscalationAndImpersonationPack` | **Enterprise** | Mutating routes matching keywords: `impersonate`, `act-as`, `actas`, `promote`, `assign-role`, `grant`, `role`, `permission`, `privilege`, `switch-user`, `switch-tenant`, `delegate` | Probes with unprivileged personas (`InsufficientPermissionOrRole`, `IntraTenantNonOwner`) sending privilege-escalation payloads (`role: "Admin"`, `isAdmin: true`, `permissions: ["*"]`, `impersonateUserId`). Flags any HTTP `2xx` acceptance (`CWE-269`, `API5:2023`, `A01:2025`). |
| `MSEC203` | `WebhookForgeryAndReplayScenario` | **OSS** | `POST` endpoints whose route contains `webhook`, `callback`, `/hook`, `ipn`, `hooks`, or whose header parameters include `X-Signature`, `X-Hub-Signature`, `X-Hub-Signature-256`, `Stripe-Signature`, `X-Webhook-Signature`, `X-Signature-256` | Executes 3 live attack vectors: (a) unsigned JSON `POST`, (b) forged HMAC headers (`X-Signature`, `X-Hub-Signature-256`, `X-Hub-Signature`, `Stripe-Signature`), and (c) stale replay timestamp (2 hours old). Flags any vector returning HTTP `2xx` (`CWE-345`, `API8:2023`, `A07:2025`). |
| `MSEC204` | `WorkflowStateMachineSkippingPack` | **Enterprise** | Mutating routes matching terminal transition keywords: `refund`, `cancel`, `approve`, `reject`, `finalize`, `complete`, `close`, `settle`, `archive`, `publish` | Invokes the transition endpoint **twice sequentially** against the same entity ID. Flags endpoints accepting both transitions with HTTP `2xx` (missing state-machine guard / duplicate terminal transition, `CWE-841`, `API6:2023`, `A04:2025`). |
| `MSEC205` | `BulkAmplificationAndRateLimitScenario` | **OSS** | `POST`/`PUT` endpoints with route segments `/batch`, `/bulk`, `/import`, or `/mass` | Auto-synthesizes a DTO-accurate payload containing `BulkAmplificationItemCount` (default `250`) items. Flags endpoints accepting the oversized batch with HTTP `2xx` or crashing with HTTP `5xx` instead of enforcing a max batch limit with `4xx` (`CWE-770`, `API4:2023`, `A04:2025`). |

### Configuring Built-In Business-Logic Packs

```csharp
await AspNetSecurityAudit.RunAndAssertAsync<Program>(options =>
{
    options.EnableBuiltInBusinessLogicPacks = true; // default: true (MSEC203 & MSEC205)
    options.BulkAmplificationItemCount = 250;       // default: 250 items for MSEC205
    options.RaceConditionBurstSize = 8;             // default: 8 simultaneous requests
});
```

For Enterprise packs (`MSEC201`, `MSEC202`, `MSEC204`), configure `EnterpriseSecurityAuditOptions`:

```csharp
services.AddMuonroiSecurityTestingEnterprise(enterprise =>
{
    enterprise.EnableBusinessLogicScenarioPacks = true; // default: true
    enterprise.RaceConditionBurstSize = 12;
});
```

---

## Extended IAST Sink Probes (`MSEC108`–`MSEC113`)

| Rule ID | Probe Class | Tier | Auto-Discovery Trigger | What It Probes & Flags |
| --- | --- | --- | --- | --- |
| `MSEC108` | `ExpressionAndTemplateInjectionProbe` | **Enterprise** | `GET`/`POST`/`PUT`/`PATCH` routes, query parameters, or DTO body fields matching: `expression`, `expr`, `formula`, `template`, `render`, `evaluate`, `eval`, `script`, `feel`, `liquid`, `razor`, `handlebars`, `compile` | Injects deterministic prime-product arithmetic canaries (`{{1337*7331}}`, `${1337*7331}`, `#{1337*7331}`, `@(1337*7331)`, `1337*7331`). Flags any response containing the evaluated result `9801547` (`CWE-94`, `API8:2023`, `A03:2025` / `A05:2025`). |
| `MSEC109` | `FileUploadPathTraversalProbe` | **Enterprise** | Upload/download routes (`upload`, `file`, `files`, `attachment`, `attachments`, `media`, `download`), `IFormFile` parameters, or `fileName`/`filePath`/`path` parameters | Sends multipart traversal filename (`../../muonroi_traversal_probe.txt`), double-extension executable (`invoice.pdf.exe`), active-script SVG (`probe.svg` with `onload`), and download traversal (`../../etc/passwd`, `..\..\Windows\win.ini`). Flags unstripped `..`, 5xx IO crash, dangerous file acceptance, or file content leak (`CWE-22`, `CWE-434`). |
| `MSEC110` | `PdfAndHtmlRenderingSsrfProbe` | **Enterprise** | Rendering routes (`pdf`, `render`, `export`, `report`, `certificate`, `print`, `html`, `document`) accepting markup/URL input | Injects `<img src="http://169.254.169.254/latest/meta-data/muonroi-pdf-ssrf"><iframe src="file:///etc/passwd"></iframe>`. Inspects `SsrfHttpSpyStore` for outbound metadata fetches and response bodies for local file/metadata signatures (`CWE-918`, `API7:2023`). |
| `MSEC111` | `DeserializationAndNestingProbe` | **OSS** | All `POST`/`PUT`/`PATCH` endpoints with a non-`IFormFile` JSON request body | Sends (1) polymorphic `$type` payload targeting `System.Diagnostics.Process` and flags TypeNameHandling/Process 5xx errors or 2xx echo (`CWE-502`), and (2) a 128-level deep JSON nesting bomb and flags HTTP 5xx crashes instead of safe `400 Bad Request`. |
| `MSEC112` | `SignalRHubAuthorizationProbe` | **OSS** | Reflects ASP.NET Core `EndpointDataSource` for `Microsoft.AspNetCore.SignalR.HubMetadata` | Sends an anonymous `POST <hubRoute>/negotiate?negotiateVersion=1`. Flags hubs without `[Authorize]`/`[MPublicEndpoint]` or any hub issuing a live `connectionToken`/`connectionId` to anonymous callers (`CWE-306`, `API2:2023`). |
| `MSEC113` | `OpenRedirectAndHeadersProbe` | **OSS** | `GET` endpoints with redirect query params (`returnUrl`, `redirect`, `redirectUrl`, `redirectUri`, `next`, `continue`, `goto`, `target`, `callbackUrl`) + optional header scan | Injects `https://evil.muonroi.invalid/phish` and `//evil.muonroi.invalid/phish`; flags `3xx` redirects to external hosts (`CWE-601`). When `EnforceStrictSecurityHeaders = true`, also verifies `X-Content-Type-Options: nosniff` and `X-Frame-Options` / `CSP frame-ancestors` (`CWE-693`). |

### Configuring Extended IAST Sink Probes

```csharp
await AspNetSecurityAudit.RunAndAssertAsync<Program>(options =>
{
    options.EnableBuiltInSinkProbes = true;       // default: true (MSEC111-MSEC113)
    options.EnforceStrictSecurityHeaders = true;  // opt-in strict header check on MSEC113
});
```

---

## Authoring Custom Domain Business-Logic Scenarios (`SecurityScenarioBuilder`)

Use the fluent `SecurityScenarioBuilder` (ships in OSS `Muonroi.SecurityTesting.Scenarios`) to encode your own domain invariants — wallet double-spend, promo code stacking, subscription downgrade bypasses, or negative-quantity refunds — and run them as first-class findings in SARIF, HTML, and Auto-Reproducer reports.

### Step 1: Single-Request Probe Scenario (Example: Unauthorized Approval / State Skip)

```csharp
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Scenarios;

ISecurityAttackScenario skipDraftApprovalScenario = SecurityScenarioBuilder
    .Create("SkipDraftToPaidTransition", MSecurityRuleIds.MSEC204)
    .WithSeverity(MSecuritySeverity.High)
    .WithTaxonomy(owaspApi: "API6:2023", owaspTop10: "A04:2025", cweId: "CWE-841")
    .AddProbe(
        method: HttpMethod.Post,
        relativeUri: "/api/invoices/draft-001/pay",
        persona: SecurityPersonaDescriptor.AuthorizedOwner,
        jsonBody: """{"paymentMethod":"card"}""",
        vulnerabilityDetector: async (ctx, response, body) =>
        {
            // Return non-null evidence string when vulnerable; return null when properly blocked
            if ((int)response.StatusCode is >= 200 and <= 299)
            {
                return $"Draft invoice was paid without manager approval: HTTP {(int)response.StatusCode} Body={body}";
            }

            return null;
        })
    .Build();
```

> If `vulnerabilityDetector` is omitted on `AddProbe(...)`, any HTTP `2xx` returned to a non-`AuthorizedOwner` persona (such as `Anonymous`, `InsufficientPermissionOrRole`, `CrossTenantAttacker`, or `IntraTenantNonOwner`) is automatically flagged.

### Step 2: Synchronized Simultaneous Burst Scenario (Example: Coupon Double-Spend / TOCTOU)

`AddConcurrentBurst` prepares `concurrency` authenticated requests, aligns all worker tasks on a `TaskCompletionSource` launch gate, and fires them simultaneously:

```csharp
ISecurityAttackScenario couponRaceScenario = SecurityScenarioBuilder
    .Create("SingleUseCouponDoubleSpend", MSecurityRuleIds.MSEC201)
    .WithSeverity(MSecuritySeverity.Critical)
    .AddConcurrentBurst(
        concurrency: 10,
        method: HttpMethod.Post,
        relativeUri: "/api/coupons/redeem",
        persona: SecurityPersonaDescriptor.AuthorizedOwner,
        jsonBodyFactory: _ => """{"code":"WELCOME-50"}""",
        vulnerabilityDetector: (ctx, responses) =>
        {
            int succeeded = responses.Count(static r => r.StatusCode is >= 200 and <= 299);
            int crashed = responses.Count(static r => r.StatusCode >= 500);

            if (succeeded > 1 || crashed > 0)
            {
                string codes = string.Join(",", responses.Select(static r => r.StatusCode));
                return Task.FromResult<string?>(
                    $"Expected <=1 success and 0 crashes; observed Success={succeeded}, 5xx={crashed}, Statuses=[{codes}]");
            }

            return Task.FromResult<string?>(null);
        })
    .Build();
```

> If `vulnerabilityDetector` is omitted on `AddConcurrentBurst(...)`, the builder automatically flags the burst whenever `> 1` concurrent request returns HTTP `2xx`.

### Step 3: Declarative Multi-Step Business Flow Scenarios (`AddFlowStep` + `AssertFlowInvariant`)

For cross-persona stateful workflows (for example, User A creates an order, User B attempts to approve it, and User A reads the order back to verify its state did not change), chain `AddFlowStep(...)` calls with `{{varName}}` template interpolation and a final `AssertFlowInvariant(...)`:

```csharp
using System.Text.Json;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Runtime;
using Muonroi.SecurityTesting.Scenarios;

ISecurityAttackScenario crossPersonaOrderApprovalFlow = SecurityScenarioBuilder
    .Create("CrossPersonaOrderApprovalInvariant", MSecurityRuleIds.MSEC303)
    .WithSeverity(MSecuritySeverity.Critical)
    .WithTaxonomy(owaspApi: "API1:2023", owaspTop10: "A01:2025", cweId: "CWE-639")
    .AddFlowStep(
        stepName: "CreateOrder",
        method: HttpMethod.Post,
        relativeUriTemplate: "/api/v1/orders",
        persona: SecurityPersonaDescriptor.AuthorizedOwner,
        jsonBodyTemplate: """{"amount":250.00,"currency":"USD"}""",
        extractVariables: (outcome, vars) =>
        {
            string? orderId = ResponseEnvelopeInspector.TryHarvestEntityId(response: null, outcome.ResponseBody, singularResourceName: "order");
            if (!string.IsNullOrWhiteSpace(orderId))
            {
                vars["orderId"] = orderId;
            }
        },
        continueIf: static outcome => outcome.IsSuccess)
    .AddFlowStep(
        stepName: "UnauthorizedApprove",
        method: HttpMethod.Post,
        relativeUriTemplate: "/api/v1/orders/{{orderId}}/approve",
        persona: SecurityPersonaDescriptor.IntraTenantNonOwner,
        jsonBodyTemplate: """{"orderId":"{{orderId}}","reason":"self-approved"}""")
    .AddFlowStep(
        stepName: "VerifyOrderState",
        method: HttpMethod.Get,
        relativeUriTemplate: "/api/v1/orders/{{orderId}}",
        persona: SecurityPersonaDescriptor.AuthorizedOwner)
    .AssertFlowInvariant((ctx, outcomes, vars) =>
    {
        SecurityFlowStepOutcome? approveStep = outcomes.FirstOrDefault(static o => o.StepName == "UnauthorizedApprove");
        SecurityFlowStepOutcome? verifyStep = outcomes.FirstOrDefault(static o => o.StepName == "VerifyOrderState");

        if (approveStep is { IsSuccess: true })
        {
            return Task.FromResult<string?>(
                $"Non-owner persona approved order '{vars.GetValueOrDefault("orderId")}' (HTTP {approveStep.StatusCode}).");
        }

        if (verifyStep is { IsSuccess: true }
            && verifyStep.ResponseBody.Contains("\"Approved\"", StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult<string?>(
                $"Order '{vars.GetValueOrDefault("orderId")}' transitioned to Approved despite rejected approval step.");
        }

        return Task.FromResult<string?>(null);
    })
    .Build();
```

> Each `SecurityFlowStepOutcome.IsSuccess` automatically inspects both HTTP `2xx` status codes and structured error envelopes (via `ResponseEnvelopeInspector.TryDetectStructuredErrorEnvelope`), so HTTP `200` responses carrying `{"isSuccess":false}` are accurately classified as failures.

### Step 4: Register Your Custom Scenarios

Attach scenarios via `MuonroiSecurityTestOptions.CustomScenarios` (or register `ISecurityAttackScenario` singletons in DI via `configureTestServices`):

```csharp
await AspNetSecurityAudit.RunAndAssertAsync<Program>(options =>
{
    options.Profile = SecurityAuditProfile.SingleTenant;
    options.AuthAdapter = myAuthAdapter;
    options.CustomScenarios.Add(skipDraftApprovalScenario);
    options.CustomScenarios.Add(couponRaceScenario);
    options.CustomScenarios.Add(crossPersonaOrderApprovalFlow);
});
```

---

## Authoring Custom IAST Sink Probes (`ISecurityIastProbe`)

When your application uses a specialized sink (GraphQL depth limiting, XML XXE parsing, gRPC reflection, custom template engine, or internal webhook dispatcher), implement `ISecurityIastProbe`:

```csharp
using Muonroi.Core.Abstractions.SecurityTesting;

public sealed class XmlExternalEntityProbe : ISecurityIastProbe
{
    public string Name => nameof(XmlExternalEntityProbe);

    public string RuleId => "MSEC199";

    public async Task<SecurityIastProbeResult> ProbeAsync(
        SecurityScenarioContext context,
        CancellationToken cancellationToken = default)
    {
        List<MSecurityFinding> findings = [];
        int probes = 0;

        foreach (MApiSecurityEndpointNode endpoint in context.Graph.Endpoints)
        {
            if (!endpoint.Transport.RouteTemplate.Contains("xml", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            using HttpRequestMessage? request = await context.CreateAuthenticatedRequestAsync(
                HttpMethod.Post,
                endpoint.Transport.RouteTemplate,
                SecurityPersonaDescriptor.AuthorizedOwner,
                endpoint,
                cancellationToken: cancellationToken);

            if (request is null)
            {
                continue;
            }

            request.Content = new StringContent(
                "<?xml version=\"1.0\"?><!DOCTYPE x [<!ENTITY ext SYSTEM \"file:///etc/passwd\">]><doc>&ext;</doc>",
                System.Text.Encoding.UTF8,
                "application/xml");

            probes++;
            using HttpResponseMessage response = await context.Client.SendAsync(request, cancellationToken);
            string body = await response.Content.ReadAsStringAsync(cancellationToken);

            if (body.Contains("root:x:0:0", StringComparison.OrdinalIgnoreCase))
            {
                findings.Add(new MSecurityFinding
                {
                    RuleId = RuleId,
                    Severity = MSecuritySeverity.Critical,
                    OwaspApiCategory = "API8:2023",
                    OwaspTop10Category = "A05:2025",
                    CweId = "CWE-611",
                    EndpointId = endpoint.EndpointId,
                    LocationType = endpoint.Transport.ControllerTypeName ?? Name,
                    LocationMember = endpoint.Transport.ActionMethodName ?? Name,
                    Message = $"XML External Entity (XXE) injection detected on '{endpoint.EndpointId}'.",
                    Evidence = $"Status=HTTP {(int)response.StatusCode}; LeakedMarker=root:x:0:0",
                    IsRuntimeFinding = true
                });
            }
        }

        return new SecurityIastProbeResult
        {
            Findings = findings,
            ProbesExecuted = probes
        };
    }
}
```

Register your custom probe via `options.CustomIastProbes.Add(new XmlExternalEntityProbe())` or DI (`services.AddSingleton<ISecurityIastProbe, XmlExternalEntityProbe>()`). Every finding emitted merges seamlessly into `MSecurityAuditReport`, SARIF v2.1.0, HTML Executive Reports, and Auto-Reproducer bundles.
