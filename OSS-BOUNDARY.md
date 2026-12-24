# OSS / Commercial Package Boundary

## Rule
- OSS packages MUST NOT depend on Commercial packages.
- Verified by: `scripts/check-modular-boundaries.ps1`

## Design Intent - Why Enterprise Source Is In This Public Repo

This repository uses a BUSL-style (Business Source License) open-core model:
source code is publicly visible but usage of Commercial packages requires a
valid commercial license. This is intentional, not an oversight.

Why source is public:
- Transparency builds trust: customers can audit security and data-handling code before purchasing.
- Forkability is a feature: OSS components (Core, RuleEngine, Tenancy) are freely forkable under Apache 2.0.
- The real monetization moat is the SaaS Control Plane (private repos: `muonroi-control-plane`, `muonroi-license-server`), not the package source code.

What protects Commercial revenue:
1. Root-of-trust license signatures - the license server signs payloads and activation proofs with a rotating signing key, and each signing key carries a `SigningKeyCertificate` signed by the Muonroi license root key. Clients trust only the root public key compiled into `Muonroi.Governance` (`LicenseTrustAnchors`); `LicenseConfigs.PublicKeyPath` is honoured only when it holds that root key. A host can therefore no longer self-sign an Enterprise license by pointing `PublicKeyPath` at its own key — it would have to modify the shipped assemblies (see 2). Activation proofs are also machine-bound: the server signs the activating host's fingerprint into the proof (`MachineBoundSignature`) and the client rejects it on any other fingerprint, so a proof cannot be copied past `MaxActivations` (`FingerprintScope = ProjectOnly` deliberately binds to the project instead of the host).
2. Assembly hash verification - `CodeIntegrityVerifier` checks that all Muonroi.* assemblies in the process match the hashes approved at activation time. Licensed/Enterprise tiers fail closed when the proof has no approved manifest, and the license server refuses empty manifests for paid tiers. The release pipeline (`scripts/register-assembly-hashes.ps1`, run by `publish-all.yml`) approves the hashes of every published assembly. Note: a failed check throws only when the effective `FailMode` is not `Soft`; in `Soft` mode it is logged.

Limits (managed code): anyone can still patch the IL of the shipped assemblies or call internals by reflection. These controls turn "change a config value" into "tamper with signed product binaries", which is a clear license violation; they are not DRM.
3. Heartbeat + grace period - revoked licenses degrade to Free tier after the configured grace period (24h Enterprise / 72h Licensed).
4. SaaS lock-in - hot-reload, approval workflows, canary rollout, and audit trail all require the private `muonroi-control-plane` service. These cannot be replicated by forking OSS packages.

What to do if you find a legitimate fork that bypasses commercial features:
Report it at https://github.com/muonroi/muonroi-building-block/security/advisories/new.
Per our Commercial License Agreement, production use without a valid license key is
a license violation regardless of source visibility.

---

## OSS Packages (Apache 2.0 - public NuGet)
- Muonroi.Core.Abstractions
- Muonroi.Core
- Muonroi.Governance.Abstractions        (Phase 0.2 creates this)
- Muonroi.Governance
- Muonroi.Tenancy.Abstractions
- Muonroi.Tenancy.Core
- Muonroi.Tenancy
- Muonroi.RuleEngine.Abstractions
- Muonroi.RuleEngine.Core
- Muonroi.RuleEngine.SourceGenerators
- Muonroi.RuleEngine.Testing
- Muonroi.RuleEngine.DecisionTable
- Muonroi.RuleEngine.NRules
- Muonroi.RuleEngine.CEP
- Muonroi.Data.Abstractions
- Muonroi.Data.Dapper
- Muonroi.Data.EntityFrameworkCore
- Muonroi.Caching.Abstractions
- Muonroi.Caching.Memory
- Muonroi.Auth
- Muonroi.AspNetCore
- Muonroi.AspNetCore.OpenApi
- Muonroi.Http
- Muonroi.Resilience
- Muonroi.Mapper
- Muonroi.Mediator
- Muonroi.Messaging.Abstractions
- Muonroi.Observability
- Muonroi.BackgroundJobs.Abstractions
- Muonroi.BuildingBlock.Shared
- Muonroi.Logging
- Muonroi.Logging.Abstractions
- Muonroi.Pdf.Abstractions
- Muonroi.Pdf
- Muonroi.Pdf.Governance
- Muonroi.Billing.Abstractions          (Phase 17 creates this; record-only seam, no payment SDK)
- Muonroi.SecurityTesting

## Commercial Packages (Muonroi Commercial License — published on nuget.org)

> All commercial packages are publicly distributed on nuget.org for ease of consumption.
> Source visibility does NOT imply free production use — see the Commercial License Agreement.
> The only truly private artifacts are the SaaS services `muonroi-control-plane` and
> `muonroi-license-server` (separate private repositories), not these packages.

- Muonroi.Governance.Enterprise           (Phase 0.2 creates this)
- Muonroi.AuthZ
- Muonroi.Caching.Redis
- Muonroi.Messaging.MassTransit
- Muonroi.BackgroundJobs.Hangfire
- Muonroi.BackgroundJobs.Quartz
- Muonroi.SignalR
- Muonroi.Grpc
- Muonroi.Secrets
- Muonroi.Bff
- Muonroi.ServiceDiscovery.Consul
- Muonroi.RuleEngine.Runtime.Web
- Muonroi.RuleEngine.DecisionTable.Web
- Muonroi.UiEngine.Catalog
- Muonroi.Pdf.Enterprise
- Muonroi.SecurityTesting.Enterprise
