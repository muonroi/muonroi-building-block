// Public only as cross-package internal contract ([EditorBrowsable(Never)]).
#pragma warning disable CS1591
using System.Diagnostics;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;

namespace Muonroi.SecurityTesting.Simulation;

/// <summary>
/// Ambient per-probe correlation, W3C trace, endpoint, and persona context carried strictly within the originating
/// probe's asynchronous execution flow (<see cref="AsyncLocal{T}"/>).
/// <para>
/// Unlike host-wide or process-wide fallback fields, this context is automatically <see langword="null"/>
/// for background <c>IHostedService</c> pollers, timers, and startup code (which never traverse HTTP middleware
/// or run inside a probe's <see cref="ExecutionContext"/>), ensuring unrelated virtual HTTP/gRPC hits are never
/// attributed to an active probe and background outbound escapes are attributed strictly to <c>"background"</c>.
/// </para>
/// </summary>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public static class SecurityProbeCorrelationContext
{
    internal const string CorrelationHeaderName = "X-Correlation-Id";
    internal const string ProbeEndpointHeaderName = "X-Muonroi-Probe-Endpoint";
    internal const string ProbePersonaHeaderName = "X-Muonroi-Probe-Persona";

    private sealed record ProbeScopeState(
        string? CorrelationId,
        string? TraceId,
        string? EndpointId,
        string? Persona);

    private static readonly AsyncLocal<ProbeScopeState?> CurrentState = new();

    /// <summary>Gets the active probe's correlation ID in the current async flow, or <see langword="null"/>.</summary>
    public static string? CurrentProbeCorrelationId => CurrentState.Value?.CorrelationId;

    /// <summary>Gets the active probe's W3C trace ID in the current async flow, or <see langword="null"/>.</summary>
    public static string? CurrentProbeTraceId => CurrentState.Value?.TraceId;

    /// <summary>Gets the active probe's endpoint identifier (<c>METHOD /route</c>) in the current async flow, or <see langword="null"/>.</summary>
    public static string? CurrentProbeEndpointId => CurrentState.Value?.EndpointId;

    /// <summary>Gets the active probe's persona name in the current async flow, or <see langword="null"/>.</summary>
    internal static string? CurrentProbePersona => CurrentState.Value?.Persona;

    /// <summary>
    /// Opens an ambient correlation scope for the duration of a single probe's HTTP/gRPC execution,
    /// preserving outer scope fields when any parameter is <see langword="null"/>.
    /// </summary>
    public static IDisposable BeginScope(
        string? correlationId,
        string? traceId = null,
        string? endpointId = null,
        string? persona = null)
    {
        ProbeScopeState? previous = CurrentState.Value;
        string? normalizedCorr = !string.IsNullOrWhiteSpace(correlationId)
            ? correlationId.Trim()
            : previous?.CorrelationId;
        string? normalizedTrace = !string.IsNullOrWhiteSpace(traceId)
            ? traceId.Trim()
            : previous?.TraceId;
        string? normalizedEndpoint = !string.IsNullOrWhiteSpace(endpointId)
            ? endpointId.Trim()
            : previous?.EndpointId;
        string? normalizedPersona = !string.IsNullOrWhiteSpace(persona)
            ? persona.Trim()
            : previous?.Persona;

        if (normalizedCorr is null
            && normalizedTrace is null
            && normalizedEndpoint is null
            && normalizedPersona is null)
        {
            return NoopDisposable.Instance;
        }

        ProbeScopeState next = new(normalizedCorr, normalizedTrace, normalizedEndpoint, normalizedPersona);
        CurrentState.Value = next;
        return new RestoreScope(previous);
    }

    internal static string? TryExtractW3CTraceId(string? traceParent)
    {
        if (string.IsNullOrWhiteSpace(traceParent))
        {
            return null;
        }

        string[] parts = traceParent.Trim().Split('-', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 2 && parts[1].Length == 32 ? parts[1] : null;
    }

    private sealed class RestoreScope(ProbeScopeState? previous) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                CurrentState.Value = previous;
            }
        }
    }

    private sealed class NoopDisposable : IDisposable
    {
        public static readonly NoopDisposable Instance = new();
        public void Dispose() { }
    }
}

/// <summary>
/// ASP.NET Core <see cref="IStartupFilter"/> that propagates incoming probe <c>X-Correlation-Id</c>,
/// W3C <c>traceparent</c>, <c>X-Muonroi-Probe-Endpoint</c>, and <c>X-Muonroi-Probe-Persona</c> headers
/// into <see cref="SecurityProbeCorrelationContext"/> for the duration of that HTTP request.
/// <para>
/// Because <c>TestServer</c> resets <see cref="ExecutionContext"/> across the HTTP boundary by default,
/// this middleware ensures outbound HTTP/gRPC, raw socket, and SQL calls made by the request handler carry
/// the exact probe correlation/trace/endpoint metadata, while background <c>IHostedService</c> pollers
/// (which never traverse HTTP middleware) remain strictly unattributed (<see langword="null"/> -> <c>"background"</c>).
/// </para>
/// </summary>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public sealed class SecurityProbeCorrelationStartupFilter : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
    {
        return app =>
        {
            app.Use(async (httpContext, nextMiddleware) =>
            {
                string? correlationId = TryReadHeader(httpContext, "X-Correlation-Id")
                    ?? TryReadHeader(httpContext, "X-Request-Id");
                string? traceId = SecurityProbeCorrelationContext.TryExtractW3CTraceId(
                    TryReadHeader(httpContext, "traceparent"));
                if (string.IsNullOrWhiteSpace(traceId)
                    && Activity.Current is { TraceId: var tid } && tid != default)
                {
                    traceId = tid.ToString();
                }

                string? endpointId = TryReadHeader(httpContext, SecurityProbeCorrelationContext.ProbeEndpointHeaderName);
                if (string.IsNullOrWhiteSpace(endpointId)
                    && !string.IsNullOrWhiteSpace(httpContext.Request.Method))
                {
                    string path = httpContext.Request.Path.HasValue
                        ? (httpContext.Request.Path.Value ?? "/")
                        : "/";
                    endpointId = $"{httpContext.Request.Method.ToUpperInvariant()} {path}";
                }

                string? persona = TryReadHeader(httpContext, SecurityProbeCorrelationContext.ProbePersonaHeaderName);

                using (SecurityProbeCorrelationContext.BeginScope(correlationId, traceId, endpointId, persona))
                {
                    await nextMiddleware().ConfigureAwait(false);
                }
            });

            next(app);
        };
    }

    private static string? TryReadHeader(HttpContext context, string headerName)
    {
        if (context.Request.Headers.TryGetValue(headerName, out Microsoft.Extensions.Primitives.StringValues values))
        {
            string joined = values.ToString().Trim();
            if (!string.IsNullOrWhiteSpace(joined))
            {
                return joined;
            }
        }

        return null;
    }
}
