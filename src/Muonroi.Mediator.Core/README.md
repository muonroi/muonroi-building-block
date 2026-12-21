# Muonroi.Mediator.Core

> Zero-dependency, NativeAOT-compatible CQRS mediator core for .NET 8+.

[![License](https://img.shields.io/badge/license-Apache%202.0-green.svg)](../../LICENSE-APACHE)

## Overview

`Muonroi.Mediator.Core` provides the standalone CQRS mediator engine (`IMediator`, `MMediator`, requests, void commands, notifications with sequential/parallel strategies, `IAsyncEnumerable<T>` streaming, pipeline behaviors, pre/post processors, exception handlers, and scoped `IRequestContextBag`) with **zero third-party dependencies** and **zero non-Mediator Muonroi dependencies** — depending only on `Microsoft.Extensions.DependencyInjection.Abstractions` and `Microsoft.Extensions.Logging.Abstractions`.

Pair it with `Muonroi.Mediator.SourceGenerators` for **100% NativeAOT-compatible, zero-reflection compile-time handler registration and dispatch** via `IMediatorDispatcher`.

## Quick Start (Standalone)

```csharp
using Muonroi.Mediator.Mediator;
using Muonroi.Mediator.Mediator.Interfaces;

builder.Services.AddMediatorCore(options =>
{
    options.Assemblies = [typeof(Program).Assembly];
    options.AddBehavior(typeof(MPreProcessorBehavior<,>));
    options.AddBehavior(typeof(MPostProcessorBehavior<,>));
    options.AddBehavior(typeof(MExceptionHandlerBehavior<,>));
});
```

## NativeAOT Compile-Time Dispatch

Add the `Muonroi.Mediator.SourceGenerators` analyzer package and call `AddGeneratedMediator()` (generated in `Muonroi.Mediator.Generated`):

```csharp
using Muonroi.Mediator.Generated;

builder.Services.AddGeneratedMediator();
```

`AddGeneratedMediator()` registers all discovered request, notification, stream, pre-processor, post-processor, and exception handlers explicitly at compile time and wires a generated `IMediatorDispatcher` so `MMediator.Send`, `Publish`, and `CreateStream` execute with zero `Type.MakeGenericType` reflection.

## Full Muonroi Ecosystem Layer

If you also want FluentValidation, multi-tenancy (`MTenantValidationBehavior`), authorization (`MAuthorizationBehavior`), diagnostics (`MDiagnosticsBehavior`), and rule-engine (`MRuleEngineBehavior`) integrations, install `Muonroi.Mediator` (which builds directly on `Muonroi.Mediator.Core` with the exact same namespaces).

## License

Apache 2.0 — see [LICENSE-APACHE](../../LICENSE-APACHE).
