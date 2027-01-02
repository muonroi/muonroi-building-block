# Muonroi.Pdf Enterprise Editions & SLA

Enterprise editions are quoted per deployment — see
[muonroi.com/pricing](https://muonroi.com/pricing) or contact us for a
quote. The SLA terms below are the approved terms for those tiers.
Final commercial terms in an order or license agreement prevail if they
differ from this page.

No customers, logos, testimonials or usage numbers are claimed here.

---

## 1. Positioning

Muonroi.Pdf's engine is free and Apache-2.0 — unconditionally: no revenue
cap, no developer-seat cap, no watermark, no native binaries. You pay
only when documents become *governed*: when templates must be designed,
versioned, approved, canaried, metered and traced back to the rule-engine
decision that produced them. Enterprise pricing therefore buys
governance and support, not permission to render a PDF.

## 2. Tiers

| | **Community** | **Enterprise** | **Enterprise + Support** |
|---|---|---|---|
| Price | Free (Apache-2.0) | [Contact for a quote](https://muonroi.com/pricing) | [Contact for a quote](https://muonroi.com/pricing) |
| Licensing unit | Apache-2.0 | Per production deployment / organisation | Same as Enterprise |
| PDF engine (HTML/CSS → PDF) | ✅ | ✅ | ✅ |
| Signing, manipulation, barcode/QR, PDF/A-3 | ✅ | ✅ | ✅ |
| Template designer (Studio) | Demo only | ✅ | ✅ |
| Template registry + versioning/lifecycle | — | ✅ | ✅ |
| Canary rollout of template versions | — | ✅ | ✅ |
| Governance: approval workflow, audit/trace | — | ✅ | ✅ |
| Usage metering | — | ✅ | ✅ |
| Agent API | — | ✅ | ✅ |
| Rule-engine decision trace on documents | — | ✅ | ✅ |
| Support | Community (GitHub issues) | Email, business hours, SLA §4 | Priority SLA §4 + named contact |
| Security fixes | Latest release | Supported versions per §4.5 | Supported versions + backport window per §4.5 |
| Onboarding / migration help | — | — | 8 hours included |

OEM, redistribution, SaaS embedding, multi-year and volume arrangements
are quoted separately. Regional pricing may be offered in an individual
quote.

## 3. What's gated vs. open source

**Open source (Apache-2.0, no activation, no revenue/seat cap):**
the Muonroi.Pdf engine — HTML/CSS layout and rendering, font subsetting
and fallback, barcode/QR, PDF/A-3 (Factur-X), existing-PDF manipulation
(inspect/merge/split/extract-text/redact/stamp), and digital signing.

**Enterprise (license-gated):** pdf.designer (visual template designer
bound to rule-engine decisions), template registry with versioned
lifecycle, canary rollout, governance/approval, metering, document
trace/audit, and the agent API. These are the capabilities a regulated
or multi-team organisation needs once templates are business assets rather
than code.

**Never gated:** rendering a PDF in production, commercial use of the
community engine, and security fixes to the community engine.

## 4. SLA

Enterprise + Support receives the priority targets below; Enterprise
receives the standard targets in the same table.

### 4.1 Severity definitions

| Severity | Definition | Example |
|---|---|---|
| S1 — Critical | Production document generation/signing down, no workaround | Renderer crashes on all templates |
| S2 — High | Major function broken, workaround exists or impact limited | Canary rollout blocked; signing fails for one HSM type |
| S3 — Normal | Minor defect or degraded behaviour | Layout glitch in an edge-case CSS construct |
| S4 — Low | Question, documentation, feature request | "How do I…?" |

### 4.2 Response-time targets (first human response, not resolution)

| Severity | Enterprise | Enterprise + Support |
|---|---|---|
| S1 | 8 business hours | **4 hours**, 24×5 |
| S2 | 2 business days | 8 business hours |
| S3 | 5 business days | 2 business days |
| S4 | Best effort | 5 business days |

Business hours are Monday–Friday 09:00–18:00 Asia/Ho_Chi_Minh, excluding
Vietnam public holidays. Support is available in Vietnamese and English.

### 4.3 Channels

- Enterprise support is provided through the support channel supplied with
  the customer's license/order confirmation; SLA clocks run on that
  channel.
- GitHub issues remain the channel for Community. Enterprise customers
  may still file public issues.
- Phone support is not included.

### 4.4 What the SLA does not cover

Customer infrastructure, third-party HSM/CA outages, templates authored
by the customer, unsupported versions (§4.5), and force majeure.
Response-time targets are targets, not resolution guarantees.

### 4.5 Version support window

Security fixes are provided for the current minor release line. The
previous minor line is supported for 12 months after its successor ships,
including backports for Enterprise + Support customers. End-of-life is
announced at least 90 days ahead.

### 4.6 Service credits

Service credits are not included in the standard tiers. Any credits must
be stated in the customer's order or license agreement.

### 4.7 Security disclosure

Report vulnerabilities privately through the security channel supplied with
the customer's license/order confirmation. The acknowledgement target is
2 business days.

## 5. FAQ

**Is the community engine really free for commercial use?**
Yes. Muonroi.Pdf community is Apache-2.0 with no revenue cap, no
developer-seat cap and no watermark. If all you need is HTML/CSS → PDF,
plus signing/manipulation in community scope, you never need a license.

**Then what am I paying for?**
Governance: designing templates visually against rule-engine decisions,
versioning and approving them in a registry, canarying new versions,
metering usage, and tracing any generated document back to the decision
and template version that produced it — plus support with an SLA.

**Can I evaluate Enterprise before buying?**
Yes. The public demo at [demo.muonroi.com](https://demo.muonroi.com)
(Studio → PDF tab, template gallery and agent API) is the evaluation path;
a trial license can be arranged as part of a quote.

**How does licensing/activation work?**
Enterprise features are enabled by a signed license and activation proof.
Online activation contacts the license server and saves the proof locally;
a pre-generated proof can be verified offline for air-gapped deployments.
The activation count and deployment scope are stated in the order.

**Does it phone home?**
Online activation and, when enabled, license heartbeat/server validation
contact the license server. Offline activation-proof verification does not
require internet access. Document contents are not sent for licensing.

**What happens if my license lapses?**
The Apache-2.0 community engine keeps working. Enterprise-gated features
require a valid license; revoked licenses degrade to the Free tier after
the configured grace period (24 hours for Enterprise).

**Is JavaScript executed in templates?**
No — by design. Muonroi.Pdf renders HTML/CSS without a browser or JS
runtime, which keeps rendering deterministic and safe for untrusted
templates. If your templates depend on client-side JS, render that state
server-side first.

**Which platforms?**
Pure managed .NET, zero native dependencies — anywhere supported .NET
versions run, including containers and AOT scenarios within the documented
AOT scope. No Chromium, no wkhtmltopdf, and no native Skia/Blink binaries
to ship. Optional OCR uses a separately installed Tesseract.

**Can I embed it in a product I sell (OEM/SaaS)?**
Community engine: yes, under Apache-2.0. Enterprise features embedded in
a redistributed product are quoted separately.

**Do you offer support in Vietnamese?**
Yes, alongside English; see §4.2.

**Who else uses Muonroi.Pdf?**
We don't publish customer names without permission. Evaluate it yourself:
the live demo, the benchmark page and the conformance reports are public.

## 6. Decision record

Resolved 2026-12-29:

- Community is free under Apache-2.0; Enterprise and
  Enterprise + Support are quoted per deployment (no public list
  prices — see [muonroi.com/pricing](https://muonroi.com/pricing)).
- SLA severity definitions, response targets, business hours, support
  languages, exclusions, version-support window, service-credit position
  and security-acknowledgement target as stated in §4.
