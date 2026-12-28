namespace Muonroi.Pdf.Enterprise.Metering;

/// <summary>
/// <see cref="IMPdfService"/> decorator that records per-tenant quota usage
/// via <see cref="ITenantQuotaTracker.IncrementUsageAsync"/> after each render.
/// Usage is recorded in <b>pages</b> against <see cref="QuotaType.PdfRendersPerDay"/>
/// (a 50-page render records 50 units), so quota presets should be sized per page.
/// <para>
/// Never blocks or throws on metering failure (record-only). A throwing or missing
/// tracker is caught, logged, and swallowed so the render result is always returned.
/// </para>
/// </summary>
public sealed class EnterprisePdfServiceWrapper : IMPdfService
{
    private readonly IMPdfService _inner;
    private readonly ITenantQuotaTracker? _quotaTracker;
    private readonly IServiceScopeFactory? _scopeFactory;
    private readonly ISystemExecutionContextAccessor? _executionContextAccessor;
    private readonly IMLog<EnterprisePdfServiceWrapper>? _logger;

    /// <summary>
    /// Preferred constructor: resolves the (scoped) quota tracker per metering call
    /// inside a fresh scope, so this wrapper can safely be a singleton.
    /// </summary>
    public EnterprisePdfServiceWrapper(
        IMPdfService inner,
        IServiceScopeFactory scopeFactory,
        ISystemExecutionContextAccessor? executionContextAccessor = null,
        IMLog<EnterprisePdfServiceWrapper>? logger = null)
    {
        _inner = MGuard.NotNull(inner);
        _scopeFactory = MGuard.NotNull(scopeFactory);
        _executionContextAccessor = executionContextAccessor;
        _logger = logger;
    }

    /// <summary>Compatibility constructor taking a tracker instance directly.</summary>
    public EnterprisePdfServiceWrapper(
        IMPdfService inner,
        ITenantQuotaTracker quotaTracker,
        ISystemExecutionContextAccessor? executionContextAccessor = null,
        IMLog<EnterprisePdfServiceWrapper>? logger = null)
    {
        _inner = MGuard.NotNull(inner);
        _quotaTracker = MGuard.NotNull(quotaTracker);
        _executionContextAccessor = executionContextAccessor;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<PdfRenderResult> RenderAsync(
        string html, Stream destination, PdfRenderOptions options,
        CancellationToken cancellationToken = default)
    {
        PdfRenderResult result = await _inner.RenderAsync(html, destination, options, cancellationToken);
        await RecordMeteringAsync(result.PageCount);
        return result;
    }

    /// <inheritdoc />
    public async Task<PdfRenderResult> RenderMultiPageAsync(
        IReadOnlyList<string> htmlPages, Stream destination, PdfRenderOptions options,
        CancellationToken cancellationToken = default)
    {
        PdfRenderResult result = await _inner.RenderMultiPageAsync(htmlPages, destination, options, cancellationToken);
        await RecordMeteringAsync(result.PageCount);
        return result;
    }

    /// <inheritdoc />
    public async Task<(byte[] Bytes, PdfRenderResult Metadata)> RenderToBytesAsync(
        string html, PdfRenderOptions options, CancellationToken cancellationToken = default)
    {
        (byte[] bytes, PdfRenderResult metadata) =
            await _inner.RenderToBytesAsync(html, options, cancellationToken);
        await RecordMeteringAsync(metadata.PageCount);
        return (bytes, metadata);
    }

    private async Task RecordMeteringAsync(int pageCount)
    {
        string? tenantId = _executionContextAccessor?.Get()?.TenantId;
        if (string.IsNullOrWhiteSpace(tenantId))
            tenantId = TenantContext.CurrentTenantId;
        if (string.IsNullOrWhiteSpace(tenantId))
            return;

        try
        {
            // Metering must not be lost when the caller disconnects after a
            // successful render: use a short independent timeout, not the
            // caller's (possibly already-cancelled) token.
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            if (_quotaTracker is not null)
            {
                await _quotaTracker.IncrementUsageAsync(
                    tenantId, QuotaType.PdfRendersPerDay, pageCount, timeout.Token);
            }
            else if (_scopeFactory is not null)
            {
                using IServiceScope scope = _scopeFactory.CreateScope();
                ITenantQuotaTracker? tracker =
                    scope.ServiceProvider.GetService<ITenantQuotaTracker>();
                if (tracker is null)
                {
                    _logger?.Warn(
                        "[PDF] Metering skipped: ITenantQuotaTracker is not registered. " +
                        "Call AddTenantQuotaManagement() to record PDF usage.");
                    return;
                }
                await tracker.IncrementUsageAsync(
                    tenantId, QuotaType.PdfRendersPerDay, pageCount, timeout.Token);
            }
        }
        catch (Exception ex)
        {
            _logger?.Error(ex, "[PDF] Metering record failed (non-blocking): {Message}", ex.Message);
        }
    }
}
