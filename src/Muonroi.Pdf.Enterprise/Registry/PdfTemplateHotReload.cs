namespace Muonroi.Pdf.Enterprise.Registry;

#pragma warning disable MSTD0001 // Public contract exceptions (registry/gate) are caught by callers without a Governance dependency.

/// <summary>Configuration for <see cref="PdfTemplateHotReload"/>.</summary>
public sealed class PdfTemplateHotReloadOptions
{
    /// <summary>How often to re-check tracked templates for a version change.</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>The template identifiers to watch. Empty → the subscriber idles until cancelled.</summary>
    public IReadOnlyList<string> TemplateIds { get; set; } = [];
}

/// <summary>
/// Transport-agnostic <see cref="IMPdfTemplateHotReload"/> that polls a set of tracked templates via
/// <see cref="IMPdfTemplateRegistry.LookupAsync"/> and forwards a <see cref="TemplateChange"/> to the
/// supplied observer whenever a template's latest version changes (or it disappears). Works against
/// ANY registry implementation, so hot-reload needs no control-plane push transport. A host wraps
/// <see cref="StartAsync"/> in a background task / hosted service.
/// </summary>
public sealed class PdfTemplateHotReload(
    IMPdfTemplateRegistry registry,
    IAsyncObserver<TemplateChange> observer,
    PdfTemplateHotReloadOptions options,
    IMLog<PdfTemplateHotReload>? logger = null,
    IFeatureGate? featureGate = null) : IMPdfTemplateHotReload
{
    private readonly IMPdfTemplateRegistry _registry = MGuard.NotNull(registry);
    private readonly IAsyncObserver<TemplateChange> _observer = MGuard.NotNull(observer);
    private readonly PdfTemplateHotReloadOptions _options = ValidateOptions(options);

    private static PdfTemplateHotReloadOptions ValidateOptions(PdfTemplateHotReloadOptions options)
    {
        MGuard.NotNull(options);
        if (options.PollInterval <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(
                nameof(options), options.PollInterval, "PollInterval must be positive.");
        return options;
    }

    /// <inheritdoc/>
    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        featureGate?.EnsureFeatureOrThrow(CapabilityKeys.PdfRegistry);

        // templateId → last observed latest-version (null = template absent).
        var lastVersion = new Dictionary<string, string?>(StringComparer.Ordinal);
        int consecutiveFailures = 0;

        while (!cancellationToken.IsCancellationRequested)
        {
            foreach (string templateId in _options.TemplateIds)
            {
                if (cancellationToken.IsCancellationRequested)
                    break;

                string? current;
                try
                {
                    TemplateDescriptor? descriptor = await _registry.LookupAsync(templateId, cancellationToken);
                    current = descriptor?.LatestVersion;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    // Transient lookup failure — log and keep polling; the baseline is unchanged.
                    consecutiveFailures++;
                    logger?.Warn("[PdfHotReload] Lookup failed for template {TemplateId}: {Error}", templateId, ex.Message);
                    continue;
                }
                consecutiveFailures = 0;

                bool hadBaseline = lastVersion.TryGetValue(templateId, out string? previous);
                if (!hadBaseline)
                {
                    lastVersion[templateId] = current;
                    continue; // first observation seeds the baseline; emit no event
                }

                if (string.Equals(previous, current, StringComparison.Ordinal))
                    continue;

                TemplateChange change = current is null
                    ? new TemplateChange(templateId, null, TemplateChangeKind.Deleted)
                    : new TemplateChange(templateId, current, TemplateChangeKind.Updated);

                try
                {
                    await _observer.OnNextAsync(change, cancellationToken);
                    // Advance the baseline only after successful delivery, so a
                    // throwing observer gets the same change re-delivered next poll
                    // instead of the cache staying stale until the next version bump.
                    lastVersion[templateId] = current;
                }
                catch (Exception ex)
                {
                    logger?.Error(ex, "[PdfHotReload] Observer threw handling change for template {TemplateId}.", templateId);
                }
            }

            // Capped exponential backoff while lookups keep failing.
            TimeSpan delay = _options.PollInterval;
            if (consecutiveFailures > 0)
            {
                double factor = Math.Pow(2, Math.Min(consecutiveFailures, 3));
                delay = TimeSpan.FromMilliseconds(_options.PollInterval.TotalMilliseconds * factor);
            }
            try
            {
                await Task.Delay(delay, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        try
        {
            await _observer.OnCompletedAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger?.Error(ex, "[PdfHotReload] Observer threw on completion.");
        }
    }
}
#pragma warning restore MSTD0001
