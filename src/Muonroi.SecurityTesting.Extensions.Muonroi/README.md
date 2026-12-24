# Muonroi.SecurityTesting.Extensions.Muonroi

Optional Apache-2.0 Muonroi ecosystem bridge for `Muonroi.SecurityTesting`.

## What It Provides

- `MuonroiSecurityHostCustomizer` implementing `ISecurityHostCustomizer`, automatically discovered by `MuonroiSecurityWebAppFactory<TEntryPoint>` when this package is referenced:
  - Ensures `ISystemExecutionContextAccessor` is registered and enforces synchronous `IMLog<T>` test logging (`useAsyncQueue: false`, removing async background queue services).
  - Replaces `IMessageRouter<TMessage>` registrations with `SandboxMessageRouterSpy<TMessage>` backed by the host's `SandboxMessageRouterSpy`.
  - Replaces `IBackgroundJobScheduler` registrations with `MuonroiSandboxBackgroundJobScheduler` backed by the host's `SandboxBackgroundJobSpy`.

## Usage

Reference this package in security test projects targeting applications built on `Muonroi.BuildingBlock`. Vanilla ASP.NET Core applications do not need this package and can depend solely on `Muonroi.SecurityTesting`.
