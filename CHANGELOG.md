# Changelog

All notable changes to this project will be documented in this file.

## [Unreleased]
### Fixed
- **Data.EntityFrameworkCore — JWT validation failures go through `IMLog`**: a rejected bearer token is now logged once as a warning with the exception, HTTP method and path instead of being written to `Console.Error`, so it reaches the configured log sinks. The response is still 401 and the token is never logged.
- **SecurityTesting — Wave 15 passive log/audit oracle exclusion**: every mutation oracle (Enterprise probe capture/Layer Oracle/privilege-escalation pack, EF + ADO.NET/Dapper interceptors, and the gRPC/background-job/event-consumer/InsideOut deep-simulation modules) now classifies writes through one shared `PassiveWriteTableClassifier`. Writes touching only passive log/audit/telemetry/infrastructure tables — including durable request journals such as `SystemLogs`, `AuditLogs`, `SystemAudit*`/`SecurityAudit*`/`TenantAudit*`, `RequestLog*`, `ApiLogs`, `LogEntries`, `Journal*` — no longer count as `DbWrites`/substantive mutations for any verb (INSERT/UPDATE/DELETE/MERGE/REPLACE), so a correctly rejected 401/403/404 probe that only appended a journal row stops cleanly instead of raising false Critical MSEC101/102/103 findings. Batched commands that also mutate a domain table still count, business tables that merely contain "log" (`Catalog`, `OrderLogs`) stay substantive, and unparseable writes fail closed. Passive writes are kept as evidence (`ExecutedPassiveWriteSqlCommands`, `PassiveDbWrites=`, `AuditOnlyTables`). Bespoke journal tables can be added via `AdditionalPassiveWriteTablePatterns` and substantive tables that match a built-in pattern (for example accounting `JournalEntries`) forced back via `SubstantiveWriteTableNames` on both `MuonroiSecurityTestOptions` and `EnterpriseSecurityAuditOptions`.

### Added
- **RuleEngine — static rule analysis** (`Muonroi.RuleEngine.DecisionTable.Analysis`, registered by `AddDecisionTableEngine` as `IRuleStaticAnalyzer`/`DecisionTableStaticAnalyzer`): analyze a decision table or a ruleset (`StaticRule`) without executing it. Structured findings (`RuleStaticAnalysisReport`/`RuleStaticAnalysisFinding`: severity, stable code, row positions/ids, column, detail, fix suggestion) for same-condition/different-output conflicts, overlapping threshold intervals (severity follows the hit policy: UNIQUE/ANY violations and single-result conflicts are blocking `Error`s, FIRST/PRIORITY partial overlaps are warnings, COLLECT stacking is info), rows that can never run (shadowed by an earlier row or their union under FIRST/PRIORITY, unsatisfiable conditions including contradictory bounds on one field), numeric threshold gaps (interior, point gaps from exclusive bounds, and leading/trailing gaps against an optional expected `NumericDomain`), and exact duplicate rows. Conservative on exotic FEEL: unsupported expressions are opaque and only compared by normalized text, so findings are provable, never invented.
- **Muonroi.Pdf — nested report grouping + placeholder-anchored form fields**: `PdfReportBuilder.GroupBy` can be called repeatedly (outermost → innermost, up to 5 levels) for multi-level master-detail reports — every level gets its own header row and subtotal (aggregated over all descendant rows; Average/Min/Max recomputed from raw rows), subtotal labels carry the full key path, active group headers repeat under the column header on continuation pages (`RepeatGroupHeaders`, default on), and nested header/subtotal chains never orphan at page breaks. `PdfFormField.AnchoredTo(placeholder)` anchors a fillable field to an HTML placeholder (`data-mr-field="key"` element or `{{key}}` text token) instead of absolute coordinates — page/rectangle (and optionally size) are computed from the laid-out placeholder, missing/duplicate placeholders fail with `FORM-ANCHOR-*`, and absolute-coordinate fields keep working alongside. Excel export of report HTML now sums detail rows only in the grand-total formula (group/subtotal rows no longer double-counted).
- **RuleEngine — unified idempotency + trace API**: one call with `DecisionExecutionOptions` (idempotency key + resource-limit overrides) returns facts plus the `DecisionTrace` on every engine — `IDecisionExecutor<TContext>.ExecuteAsync(context, options, ...)`, `RuleOrchestrator.ExecuteWithTraceAsync(context, RuleExecutionRequest, ...)`, `IDecisionTableExecutor.ExecuteWithTraceAsync(table, inputs, options, ...)`, `RulesEngineService.ExecuteWithTraceAsync(workflow, context, initialFacts, options, ...)` / `ExecuteAsync(...)`, and the Runtime `RuleEngine<T>`. Concurrent duplicates execute exactly once; later duplicates replay an isolated copy of the stored result (same trace id, `WasReplayed` set). Executions that error or breach a limit (including timeout) return a failed result whose trace root is `Error` with the reason and an `errorKind` metadata entry (`timeout` / `limitExceeded` / `executionError`), with not-yet-run rules/rows marked skipped, and are not stored so a retry re-runs; completed decisions (including validation failures) replay. The legacy Microsoft RulesEngine path now emits the full per-rule trace (applied / not-applied with the deciding expression / skipped when disabled / error with the exception message, nested operator children, action-output fact changes) instead of a root-only trace; only per-rule timing is unobservable there. `AddDecisionTableEngine`/`AddRuleEngineStore` register the singleton idempotency store like `AddRuleEngine` already did.
- **RuleEngine — unified DecisionTrace**: `ExecuteWithTraceAsync` on the orchestrator, decision-table executor and Runtime (`IDecisionExecutor<TContext>`) returns one explanation tree (applied / not-applied / skipped / failed / error per rule and table row, reason, timing, before/after fact changes, nested decision-table children). Plain execution paths collect no trace and are unchanged; traced runs still enforce the resource limits below.
- **Muonroi.Pdf — master-detail reports + fillable AcroForm**: `PdfReport`/`PdfReportBuilder` master-detail model rendered via `RenderReportAsync`, and fillable form fields (`PdfFormField` text/checkbox/radio/dropdown attached through `PdfRenderOptions.FormFields`).
- **RuleEngine — full DMN hit policies**: `HitPolicy.Any` and `HitPolicy.RuleOrder` added (appended; existing numeric values unchanged), and `OutputOrder` / `CollectSum` / `CollectMin` / `CollectMax` / `CollectCount` are now actually executed instead of silently falling back to First. Collect aggregation is decimal-exact for money, returns one synthetic output row (empty `RowId`) and lists every contributing row in `MatchedRowIds`. `RawHitPolicy` gained the same full set for CSV import; DMN mapper round-trips `ANY` / `RULE ORDER`.
- **RuleEngine — golden-set regression** (`Muonroi.RuleEngine.Testing.Golden`): `GoldenSet`/`GoldenCase` JSON baselines, `GoldenSetRunner.CaptureAsync` to record a baseline and `RunAsync` to replay it, reporting per-case changes with numeric amount deltas (`GoldenRunReport.Format()` / `EnsurePassed()`).
- **RuleEngine — idempotency + resource limits**: `RuleExecutionRequest` (idempotency key + limit overrides) on `RuleOrchestrator.ExecuteAsync`/`ExecuteWithResultAsync`; `IRuleIdempotencyStore` with singleton in-memory implementation registered by `AddRuleEngine` (duplicate keys replay the first result, concurrent duplicates execute once, failures are not cached). `RuleExecutionLimits` (timeout / max steps / max facts / max expression length) enforced on the orchestrator and decision-table executor, configurable via `MRuleEngineOptions.ExecutionLimits`, `DecisionTableEngineOptions.ExecutionLimits`, or per call; breaches throw `RuleExecutionLimitExceededException`.
- **Muonroi.Pdf — Excel/Word export**: `Muonroi.Pdf.Export` (`MDocumentExport`, `IDocumentExporter`, registered by `AddPdf`) exports the same HTML document model used for PDF rendering to .xlsx/.docx using pure BCL OpenXML (no third-party dependencies). Headings/paragraphs/lists/tables with header/data/total rows and merged cells; Vietnamese and invariant number formats, percentages and currency become typed Excel cells with `SUM` total formulas; repeating table headers, freeze panes, auto-filter and print setup for long tables; full Vietnamese diacritic round-trip.
- **Muonroi.Logging — admission and metrics**: the async writer reserves queue capacity before masking and scope capture; meter `Muonroi.Logging` with `muonroi.log.dropped{level,reason}`, `spilled`, `replayed`, `delivery_failures{sink}` and gauges `muonroi.log.queue.pending`, `muonroi.log.spool.bytes` (added to the OpenTelemetry setup by Muonroi.Observability).
- **Muonroi.Logging — durable disk spool**: spilled priority records are replayed while the app runs (live records first, oldest file first), claimed by atomic rename, deleted only after delivery, retried after a failure and set aside as `.failed` after 3 failed replays; 64 MiB cap; audit priority and property types survive the spool.
- **Muonroi.Logging — ECS file sink with receipts**: `AddMuonroiEcsFile(...)` writes rotating ECS NDJSON files for Filebeat/Alloy; the file is the required sink and MEL providers become observers; fsync per batch with priority records; spool files are acked only after the fsync.
- **Governance — container fingerprint warning**: `LicenseConfigurationValidationHostedService` logs a startup warning when the app runs in a container (`DOTNET_RUNNING_IN_CONTAINER=true`) with `FingerprintScope=MachineAndProject`. That fingerprint includes the host name (container id / pod name), so every recreated container invalidates the machine-bound activation proof and takes a new activation seat; use `ProjectOnly` for containers.

### Changed (breaking)
- **Governance — license root of trust**: `LicenseVerifier` no longer trusts the key at `LicenseConfigs.PublicKeyPath` by itself (a host could self-sign an Enterprise license with its own keypair). Payloads and activation proofs must carry a `SigningKeyCertificate` (new on `LicensePayload` / `ActivationProof`) signed by the Muonroi license root key compiled into `Muonroi.Governance`; `PublicKeyPath` is accepted only when it holds that root key. Payload and proof may be signed by different (rotated) server keys. Requires a license server that certifies its signing keys (`LicenseServer:RootSigningKeyPath`); licenses activated against an older server must be re-activated.
- **Governance — activation proofs are machine-bound**: `LicenseVerifier` now requires `ActivationProof.MachineBoundSignature` (signed over the v1 proof data plus `MachineFingerprint`) and rejects a proof whose fingerprint differs from the runtime `ILicenseFingerprintProvider` value, so copying `activation_proof.json` to another machine no longer bypasses `MaxActivations`. The v1 `Signature` and its legacy fallback are no longer accepted on their own. `LicenseActivator` sends the runtime provider's fingerprint (was a tracking-only hash), and the Enterprise `FingerprintProvider` now honours `FingerprintScope`: use `ProjectOnly` to activate in CI and ship one proof to other machines. Re-activate against the updated license server.
- **Governance.Enterprise — `CodeIntegrityVerifier` fails closed**: Licensed/Enterprise tiers without an activation proof or with an empty approved assembly manifest now fail integrity verification (previously skipped). Release hashes are approved by `scripts/register-assembly-hashes.ps1` in `publish-all.yml` (needs `LICENSE_SERVER_URL` / `LICENSE_SERVER_ADMIN_KEY` secrets).
- **RuleEngine behaviour**: decision tables using `OutputOrder` or Collect aggregation policies now return all/aggregated matches (previously only the first row — a bug). Unknown `HitPolicy` values now throw instead of falling back to First. Orchestrator and decision-table executions are bounded by `RuleExecutionLimits.Default` (60s timeout, 100,000 steps, 10,000 facts, 16,384-char expressions) unless configured otherwise; raise or disable individual limits for legitimately larger workloads. No public API signatures were removed or changed incompatibly (new members/overloads/optional parameters only).
- `DiskBufferStore.ReadAndCleanupOrphanedBuffers` was removed (it deleted files before delivery); use `TryClaimNext` / `Ack` / `Release`.
- `DiskBufferStore.WriteBatch` returns `bool` instead of `void` (binary break).
- `LogBackgroundProcessor` has a new optional constructor parameter `IMLogRequiredSink? requiredSink`.
- `IMuonroiLogQueue` gained `TryReserve`, `Publish` and `CancelReservation`, with default implementations, so existing custom queues keep working after a rebuild.

## [1.9.1] - 2026-02-07
### Added
- **Tier 2 Security Enhancement**: Signed Policy System for Enterprise compliance.
- `LicensePolicy`: RSA-signed data structure defining enforcement rules, feature quotas, and rate limits.
- `PolicyVerifier`: Cryptographic verification of policy files using RSA-SHA256.
- `PolicyEnforcer`: Runtime enforcement of policy-defined rate limits and feature usage quotas.
- `PolicySigner` CLI Tool: Utility for generating and signing license policies for distribution.
- Support for `RequireSignedPolicy` in `LicenseConfigs` to mandate valid policies in production.

### Changed
- Integrated `PolicyEnforcer` into `LicenseGuard` to override configuration settings with signed policy rules.
- Enhanced `LicenseSaveChangesInterceptor` to respect policy-defined database enforcement rules.

## [1.9.0] - 2026-02-07
### Added
- **Tier 1 Security Enhancement**: Comprehensive client-side protection.
- `LicenseExecutionContext`: Prevents infinite recursion in database interceptors using `AsyncLocal`.
- `AntiTamperDetector`: Hardware breakpoint detection (DR0-DR7) and debugger sensing.
- `LicenseEnforcementMode`: Explicit control over security strictness (Free, Development, Production).
- Integrated `AntiTamperDetector` into `LicenseGuard` for hardened production checks.

### Fixed
- Fixed infinite recursion bug in `LicenseSaveChangesInterceptor` when recording actions during DB saves.
- Added missing `SavingChangesAsync` override in `LicenseSaveChangesInterceptor`.
- Improved tier-based enforcement: License tier is now the source of truth, reducing reliance on environment variables.

## [1.6.6] - 2025-08-17
### Added
- Rule Engine with DMN decision tables, complex event processing, feature flags, and governance capabilities.
- Multi-tenancy improvements including isolation, tenant-aware observability, and rate limiting.
- Authentication and authorization enhancements such as OIDC PKCE flow, WebAuthn MFA, DPoP token binding, and rule-driven login.
- OpenTelemetry instrumentation and ECS logging for MassTransit.

### Changed
- Refactored project structure and namespaces for clarity and maintainability.

### Fixed
- General bug fixes including improved null handling and error messages.

## [1.5.8] - 2025-02-11
### Added
- Logging enhancements and better token handling across services.
- Task management and file upload functionalities.

### Changed
- Updated repository interfaces and middleware behavior.
- Refactored serialization and repository layers.

### Fixed
- Resolved various issues in permission and authentication flows.
