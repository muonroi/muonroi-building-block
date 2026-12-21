using Microsoft.Extensions.DependencyInjection;
using Muonroi.Core.Abstractions.Context;
using Muonroi.Core.Abstractions.Guards;
using Muonroi.Pdf.Abstractions;
using Muonroi.Tenancy.Abstractions;

namespace Muonroi.Pdf.Extensions.Muonroi;

/// <summary>
/// Bridges Muonroi ambient tenancy (<see cref="ITenantContext"/> and
/// <see cref="ISystemExecutionContextAccessor"/>) into <see cref="IPdfTenantResolver"/>
/// for PDF telemetry tagging without coupling the standalone <c>Muonroi.Pdf</c> core.
/// </summary>
public sealed class MuonroiPdfTenantResolver(
    IServiceProvider serviceProvider,
    ISystemExecutionContextAccessor? executionContextAccessor = null) : IPdfTenantResolver
{
    private readonly IServiceProvider _serviceProvider = MGuard.NotNull(serviceProvider);
    private readonly ISystemExecutionContextAccessor? _executionContextAccessor = executionContextAccessor;

    /// <inheritdoc />
    public string? GetTenantId() =>
        _serviceProvider.GetService<ITenantContext>()?.TenantId
        ?? _executionContextAccessor?.Get()?.TenantId;
}
