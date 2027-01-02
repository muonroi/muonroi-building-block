# Muonroi.SecurityTesting.Enterprise 1.0.2 — Release Notes

Patch fix: side-effect spy wiring no longer depends on host assembly load
order, so message/job leaks before a 401/403 (`MSEC101`/`MSEC102`) are
detected deterministically.

[![Muonroi Studio live demo](assets/demo-1.0.0.png)](https://demo.muonroi.com/?lang=en)

*Live showcase: [demo.muonroi.com](https://demo.muonroi.com) (English: [demo.muonroi.com/?lang=en](https://demo.muonroi.com/?lang=en)) — pricing rules, Studio workflows and governed PDF generation.*

## Highlights

- **Deterministic message/job spy registration.** `IMessageRouter<T>`,
  `IEventOutboxStore`, and `IBackgroundJobScheduler` spies were only wired
  when the host had already loaded `Muonroi.Messaging.Abstractions` /
  `Muonroi.BackgroundJobs.Abstractions` before
  `AddMuonroiSecurityTestingEnterprise` ran. Assembly loading is lazy, so
  registration depended on host/test execution order. When the
  background-job spy was missing, an endpoint injecting
  `IBackgroundJobScheduler` was inferred by Minimal APIs as a JSON body
  parameter and threw before the handler ran — silently hiding exactly
  the publish/enqueue-before-403 leak `MSEC102` exists to report. The
  bridge now loads the known sink assembly by simple name when it is not
  loaded yet; that resolves through the host app's own dependency graph,
  so the app's pinned version is used and the scanner still never lifts
  it (GAP 132-1). Apps that do not reference the sink assembly are
  unaffected: the load fails and wiring is skipped as before.

## Breaking changes

- None. No public API was removed or changed. Behavior change is limited
  to the scanner registering its side-effect spies reliably in hosts that
  reference the messaging/background-jobs abstractions.

## Deprecated (Obsolete) APIs

- None.

## Known limits (honest)

- Only the three side-effect sink interfaces get the load-by-name
  fallback. Log/trace leak spies (`IInterceptedLogWriter`,
  `ITraceSessionStore`) still wire only when their assemblies are already
  loaded, because registering those proxies unconditionally would change
  host logging/tracing behavior.

## Verification

- `EnterpriseRuntimeAuditEndToEndTests.Bfla_MissingPermissionCheckOrLeakingMessageAndJobBefore403_EmitsMSEC102`
  now passes in isolation (fresh process, repeated), where it previously
  failed deterministically with only the missing-permission finding.
- `PackedConsumerClosureTests.Gap132_1_...` passes: the packed older-pin
  consumer still serves 2xx and reports zero fidelity violations.

## Upgrading

`dotnet add package Muonroi.SecurityTesting.Enterprise --version 1.0.2`.
No code changes required.
