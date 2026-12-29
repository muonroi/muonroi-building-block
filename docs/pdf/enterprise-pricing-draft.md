# Muonroi.Pdf Enterprise Pricing & SLA — DRAFT

> **⚠️ DRAFT FOR CLARA'S APPROVAL — NOT FOR PUBLICATION.**
> Every price, response time, term and contact channel below is a
> **placeholder proposal** written 2026-12-29. Nothing here is an offer,
> a quote, or a commitment until Clara approves/edits it and it is moved
> to a public page. Items marked **[DECIDE]** need her call; items marked
> **[CONFIRM]** must be verified against actual product/license behaviour
> before publishing.
>
> No customers, logos, testimonials or usage numbers are claimed anywhere
> in this draft — none should be added without written permission.
>
> Competitor anchors are *indicative public prices accessed 2026-12-29*
> (source: `~/workspace/recompare/COMPARISON-1.2.0.md`): QuestPDF Pro
> **$1,999/yr**, Enterprise **$4,999/yr** (free only under $1M revenue);
> Apryse **from $1,500/yr** modular; Syncfusion **$1,199/dev/yr**
> (community edition capped); iText AGPL or quote-only; IronPDF $999+
> perpetual; Aspose from $1,199 perpetual.

---

## 1. Positioning in one paragraph (draft copy)

Muonroi.Pdf's engine is free and Apache-2.0 — unconditionally: no revenue
cap, no developer-seat cap, no watermark, no native binaries. You pay
only when documents become *governed*: when templates must be designed,
versioned, approved, canaried, metered and traced back to the rule-engine
decision that produced them. Enterprise pricing therefore buys
governance and support, not permission to render a PDF.

## 2. Proposed tiers (placeholder prices)

| | **Community** | **Enterprise** | **Enterprise + Support** |
|---|---|---|---|
| Price (placeholder) | **$0** | **$1,499 / year** [DECIDE] | **$4,999 / year** [DECIDE] |
| Licensing unit | Apache-2.0 | Per production deployment / organisation [DECIDE: per-deployment vs per-developer vs per-tenant] | Same as Enterprise |
| PDF engine (HTML/CSS → PDF) | ✅ | ✅ | ✅ |
| Signing, manipulation, barcode/QR, PDF/A-3 | ✅ (community scope) [CONFIRM exact package split] | ✅ | ✅ |
| Template designer (Studio) | Demo only | ✅ | ✅ |
| Template registry + versioning/lifecycle | — | ✅ | ✅ |
| Canary rollout of template versions | — | ✅ | ✅ |
| Governance: approval workflow, audit/trace | — | ✅ | ✅ |
| Usage metering | — | ✅ | ✅ |
| Agent API | — | ✅ [CONFIRM tier placement] | ✅ |
| Rule-engine decision trace on documents | — | ✅ | ✅ |
| Support | Community (GitHub issues) | Email, business hours, SLA §4 | Priority SLA §4 + named contact [DECIDE] |
| Security fixes | Latest release | Supported versions per §4.5 | Supported versions + backport window [DECIDE] |
| Onboarding / migration help | — | — | Included hours [DECIDE: e.g. 8h] |

### Why these anchor numbers (for Clara, not for publication)

- **$1,499 Enterprise** sits deliberately *between* Syncfusion's
  $1,199/dev/yr and QuestPDF Pro's $1,999/yr, and at Apryse's $1,500
  entry point — but unlike all three it is **not per-developer** and the
  underlying engine stays free, so the comparison a buyer makes is
  "governance layer vs. nothing", not "engine vs. engine". If Clara
  prefers a land-grab price, $999/yr undercuts every anchor; if she
  prefers margin over volume, $1,999/yr matches QuestPDF Pro exactly
  while including designer+registry+canary that QuestPDF does not sell
  at any tier. **[DECIDE: $999 / $1,499 / $1,999]**
- **$4,999 Enterprise + Support** mirrors QuestPDF Enterprise's public
  anchor, which buyers already budget against. Alternative: $3,999 to
  be visibly cheaper than the anchor. **[DECIDE]**
- **Vietnam market:** a USD list price may be a barrier for VN SMEs even
  though the governed-document + VN-signing story is strongest there.
  Options: VND price list, regional pricing, or a lower "Enterprise VN"
  tier. No FX figure is proposed here. **[DECIDE]**
- **OEM / redistribution / SaaS embedding** is not covered by the table
  above and should be quote-only until Clara decides. **[DECIDE]**
- Multi-year and volume discounts: not proposed; quote-only. **[DECIDE]**

> Naming note: the repo's existing `COMMERCIAL-EDITIONS.md` (origin/develop)
> uses **Free / Licensed / Enterprise** for the whole building-block, with
> premium modules and signed-policy/server-validation tiers. This draft's
> **Community / Enterprise / Enterprise + Support** is Pdf-specific.
> Before publishing, harmonise the two so a buyer doesn't meet two
> different edition ladders. **[DECIDE]**

## 3. What's gated vs. open source (draft copy)

**Open source (Apache-2.0, no activation, no revenue/seat cap):**
the Muonroi.Pdf engine — HTML/CSS layout and rendering, font subsetting
and fallback, barcode/QR, PDF/A-3 (Factur-X), existing-PDF manipulation
(inspect/merge/split/extract-text/redact/stamp), digital signing.
[CONFIRM this list package-by-package against OSS-BOUNDARY.md before
publishing; do not promise a feature as OSS that ships in a commercial
package.]

**Enterprise (license-gated):** pdf.designer (visual template designer
bound to rule-engine decisions), template registry with versioned
lifecycle, canary rollout, governance/approval, metering, document
trace/audit, and the agent API. These are the capabilities a regulated
or multi-team organisation needs once templates are business assets
rather than code.

**Never gated:** rendering a PDF in production, commercial use of the
community engine, security fixes to the community engine. [CONFIRM —
this is a policy commitment Clara must explicitly approve.]

## 4. SLA draft (placeholder — Enterprise + Support unless noted)

### 4.1 Severity definitions

| Severity | Definition (draft) | Example |
|---|---|---|
| S1 — Critical | Production document generation/signing down, no workaround | Renderer crashes on all templates |
| S2 — High | Major function broken, workaround exists or impact limited | Canary rollout blocked; signing fails for one HSM type |
| S3 — Normal | Minor defect or degraded behaviour | Layout glitch in an edge-case CSS construct |
| S4 — Low | Question, documentation, feature request | "How do I…?" |

### 4.2 Response-time targets (first human response, not resolution)

| Severity | Enterprise | Enterprise + Support |
|---|---|---|
| S1 | 8 business hours [DECIDE] | **4 hours**, 24×5 [DECIDE: 24×7?] |
| S2 | 2 business days [DECIDE] | 8 business hours [DECIDE] |
| S3 | 5 business days [DECIDE] | 2 business days [DECIDE] |
| S4 | Best effort | 5 business days [DECIDE] |

Business hours draft: Mon–Fri 09:00–18:00 Asia/Ho_Chi_Minh, excluding
Vietnam public holidays. **[DECIDE — publishing ICT hours is honest for
a VN-based vendor, but consider what EU/US buyers will read into it.]**
Support languages: Vietnamese and English. [CONFIRM]

### 4.3 Channels

- Support email: **[DECIDE — do not publish until the mailbox exists and is monitored]**
- GitHub issues remain the channel for Community; Enterprise customers
  may still file public issues, but SLA clocks run on the email channel.
- No phone support is proposed at launch. **[DECIDE]**

### 4.4 What the SLA does not cover (draft)

Customer infrastructure, third-party HSM/CA outages, templates authored
by the customer, unsupported versions (§4.5), and force majeure.
Response-time targets are targets, not resolution guarantees.

### 4.5 Version support window (draft)

Security fixes for the current minor release line; previous minor line
supported for **[DECIDE: 6 / 12] months** after its successor ships.
End-of-life announced at least **[DECIDE: 90] days** ahead.

### 4.6 Service credits

Not proposed at launch — credits require metering of SLA breaches and
contract machinery that doesn't exist yet. If Clara wants credits for
credibility with larger buyers, cap them (e.g. ≤10% of annual fee) and
have the clause reviewed. **[DECIDE]**

### 4.7 Security disclosure

Report vulnerabilities privately via **[DECIDE channel — e.g. security@
mailbox or GitHub private vulnerability reporting]**; acknowledgement
target **[DECIDE: 2 business days]**. No public disclosure timeline is
promised in this draft.

## 5. FAQ (draft copy)

**Is the community engine really free for commercial use?**
Yes. Muonroi.Pdf community is Apache-2.0 with no revenue cap, no
developer-seat cap and no watermark. If all you need is HTML/CSS → PDF
(plus signing/manipulation in community scope [CONFIRM]), you never
need a license. This differs from engines that are free only below a
revenue threshold or under community-edition caps.

**Then what am I paying for?**
Governance: designing templates visually against rule-engine decisions,
versioning and approving them in a registry, canarying new versions,
metering usage, and tracing any generated document back to the decision
and template version that produced it — plus support with an SLA.

**Can I evaluate Enterprise before buying?**
[DECIDE: trial length, e.g. 30 days; how it's issued; whether the
public demo at demo.muonroi.com (Studio → PDF tab, template gallery)
is the evaluation path or a separate trial license is offered.]

**How does licensing/activation work?**
[CONFIRM and describe honestly: license key/file, activation count,
offline/air-gapped behaviour, what happens on expiry — graceful
degradation vs. hard stop. Do not publish until this matches the
shipped behaviour.]

**Does it phone home?**
[CONFIRM. State exactly what, if anything, leaves the customer's
network, and the air-gapped option if one exists.]

**What happens if my license lapses?**
[CONFIRM/DECIDE: community engine keeps working regardless — state
whether gated features stop, become read-only, or continue for already
deployed versions.]

**Is JavaScript executed in templates?**
No — by design. Muonroi.Pdf renders HTML/CSS without a browser or JS
runtime, which keeps rendering deterministic and safe for untrusted
templates. If your templates depend on client-side JS, render that
state server-side first. [CONFIRM wording vs. any future JS package.]

**Which platforms?**
Pure managed .NET, zero native dependencies — anywhere .NET runs,
including containers and AOT scenarios [CONFIRM AOT claim scope].
No Chromium, no wkhtmltopdf, no native Skia/Blink binaries to ship.

**Can I embed it in a product I sell (OEM/SaaS)?**
Community engine: yes, under Apache-2.0. Enterprise features embedded
in a redistributed product: talk to us. [DECIDE final OEM policy.]

**Do you offer support in Vietnamese?**
[CONFIRM — proposed yes, alongside English; see §4.2.]

**Who else uses Muonroi.Pdf?**
We don't publish customer names without permission. Evaluate it
yourself: the live demo, the benchmark page and the conformance reports
are public. [This answer stays until real, permissioned references exist.]

## 6. Open decisions checklist for Clara

1. Enterprise price point: $999 / $1,499 / $1,999; +Support: $3,999 / $4,999.
2. Licensing unit: per deployment / per organisation / per developer / per tenant; activation count included.
3. VN/regional pricing (VND list?) and OEM/redistribution policy.
4. Edition naming vs. existing `COMMERCIAL-EDITIONS.md` (Free/Licensed/Enterprise).
5. SLA hours (ICT business hours vs. 24×5/24×7 for S1), response targets, credits yes/no.
6. Support mailbox + security-disclosure channel actually created and monitored.
7. Trial/evaluation mechanism and length.
8. License expiry + phone-home behaviour, verified against shipped code, then FAQ finalised.
9. Version support window and EOL notice period.
10. Legal review of SLA/license terms before any of this becomes an offer.
