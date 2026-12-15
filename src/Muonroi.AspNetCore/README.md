# Muonroi.AspNetCore
> Core primitives for Muonroi.AspNetCore in the Muonroi ecosystem.

[![NuGet](https://img.shields.io/nuget/v/Muonroi.AspNetCore.svg)](https://www.nuget.org/packages/Muonroi.AspNetCore/)
[![License](https://img.shields.io/badge/license-Apache%202.0-green.svg)](../../LICENSE-APACHE)

## Overview

Muonroi.AspNetCore provides core ASP.NET Core integrations for the ecosystem. It includes foundational controllers like `MControllerBase`, security attributes such as `AuthorizePermissionAttribute`, and essential middleware like `QuotaEnforcementMiddleware` and `JwtMiddleware`.

## Features

- **Controllers & Attributes**: Base implementations via `MControllerBase` and declarative security using `AuthorizePermissionAttribute` and `GenericCrudPermissionAttribute`.
- **Middleware**: Built-in request pipeline components such as `QuotaEnforcementMiddleware`, `JwtMiddleware`, and `MCookieAuthMiddleware`.
- **Diagnostic Filters**: Telemetry and state filters including `FeatureFlagFilter` and `RequestLoggingFilter`.
- **Extensions**: Registration helpers via `ServiceCollectionExtensions`.

## Quick Start

```csharp
using Muonroi.AspNetCore;

builder.Services.AddMuonroiAspNetCore();
```

## Installation

```bash
dotnet add package Muonroi.AspNetCore
```

## Exception responses and logging

`MExceptionMiddleware`, the MVC `GlobalExceptionFilter` and the `UseExceptionHandler` handler share one mapping:

| Exception | Status | `errorCode` |
|---|---|---|
| `MException` | its own `HttpStatusCode` (`MConflictException` 409, ...) | its `ErrorCode` |
| `MValidationException`, FluentValidation `ValidationException` | 400, with field errors | `VALIDATION_FAILED` |
| `UnauthorizedAccessException` / `KeyNotFoundException` / `ArgumentException` | 401 / 404 / 400 | `UNAUTHORIZED` / `NOT_FOUND` / `INVALID_ARGUMENT` |
| anything else (including `InvalidOperationException`) | 500 | `UNHANDLED_EXCEPTION` |

- **Controllers:** the filter answers with `ProblemDetails`. `Status` comes from the table above, and `errorCode`, `traceId` and `errors` are in `Extensions`.
- **Middleware:** it answers with `MErrorResponse`.
- **Each request is one logging boundary.** A failure is logged once, at the level of the exception policy (see the `Muonroi.Logging` README): validation and domain failures at Warning, everything else at Error. If an inner layer (handler, mediator behavior) already logged it, the middleware does not log it again.
- **Client abort:** when the client closes the request (`RequestAborted`) and the failure is a cancellation or an `IOException` on the connection, the response is **499** with no body and the log record is Information. This holds for controllers (filter) and for the middleware.
- **Response already started** (streaming): the middleware logs the failure and rethrows, because it can no longer write a body.

**Pipeline order:** `UseDefaultMiddleware` adds ASP.NET Core's exception handler first (`UseMuonroiExceptionHandler`, added once; `ConfigureEndpoints` does not add it again), so it sits **outside** `MExceptionMiddleware`. Exceptions from MVC controllers and minimal-API endpoints alike reach the Muonroi middleware: one record at the policy level and the mapping above. The outer handler only answers failures of the middleware registered before `MExceptionMiddleware` (tenant, quota, license), with the same mapping. An app that calls `ConfigureEndpoints` without `UseDefaultMiddleware` still gets the handler there.

`RequestLoggingFilter`'s completion entry keeps `LogType` and `ErrorCode` but no longer repeats the stack trace (`LogTrace` is null); the stack is in the exception record.

## Ecosystem Combinations

Combine with `Muonroi.Auth` to enable complete token validation and claims transformation natively within the ASP.NET Core pipeline, allowing controllers inheriting from `MControllerBase` to automatically enforce multi-tenant quotas.

## Samples

Check out the `../../samples/` directory for full working examples of the Muonroi.AspNetCore components.
