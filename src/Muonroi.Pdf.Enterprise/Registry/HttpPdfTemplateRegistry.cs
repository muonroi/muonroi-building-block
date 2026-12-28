using System.Collections.Concurrent;

namespace Muonroi.Pdf.Enterprise.Registry;

#pragma warning disable MSTD0001 // Public contract exceptions (registry/gate) are caught by callers without a Governance dependency.

/// <summary>
/// HTTP/REST <see cref="IMPdfTemplateRegistry"/> client. This is the building-block side of the
/// building-block ↔ control-plane contract; the control-plane PDF-templates API conforms to it:
/// <list type="bullet">
///   <item><c>GET {base}/api/v1/pdf-templates/{templateId}</c> → 200 <see cref="TemplateDescriptorDto"/>, 404 → not found.</item>
///   <item><c>GET {base}/api/v1/pdf-templates/{templateId}/versions/{version}</c> → 200 <see cref="TemplateVersionDto"/> (content base64), 404 → not found.</item>
/// </list>
/// Every call is gated on the <c>pdf.registry</c> capability when a feature gate is supplied
/// (<c>AddPdfEnterprise</c> wires the license-backed gate). Resolved immutable versions are
/// cached in memory for <see cref="PdfTemplateRegistryOptions.CacheTtl"/>.
/// Push-based change notifications (<see cref="SubscribeAsync"/>) require the control-plane
/// hot-reload transport (SignalR/Redis), which is cross-repo; poll specific templates with
/// <see cref="PdfTemplateHotReload"/> over this registry instead.
/// </summary>
public sealed class HttpPdfTemplateRegistry(
    IHttpClientFactory httpClientFactory,
    PdfTemplateRegistryOptions? options = null,
    IMLog<HttpPdfTemplateRegistry>? logger = null,
    IFeatureGate? featureGate = null) : IMPdfTemplateRegistry
{
    private readonly PdfTemplateRegistryOptions _options = options ?? new PdfTemplateRegistryOptions();
    private readonly ConcurrentDictionary<string, (TemplateVersion Version, DateTimeOffset ExpiresAt)> _cache = new(StringComparer.Ordinal);

    /// <inheritdoc/>
    public async Task<TemplateDescriptor?> LookupAsync(string templateId, CancellationToken cancellationToken = default)
    {
        MGuard.NotEmpty(templateId);
        featureGate?.EnsureFeatureOrThrow(CapabilityKeys.PdfRegistry);

        using HttpResponseMessage response = await SendAsync(
            $"api/v1/pdf-templates/{Uri.EscapeDataString(templateId)}", cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;
        await EnsureSuccessAsync(response, templateId, null, cancellationToken);

        TemplateDescriptorDto? dto = await ReadJsonAsync<TemplateDescriptorDto>(response, templateId, null, cancellationToken);
        if (dto is null || string.IsNullOrWhiteSpace(dto.TemplateId) || string.IsNullOrWhiteSpace(dto.LatestVersion))
            throw new PdfTemplateRegistryException(
                $"[PdfRegistry] Template '{templateId}' descriptor payload is malformed (missing templateId/latestVersion).",
                response.StatusCode);

        return new TemplateDescriptor(dto.TemplateId, dto.Name ?? dto.TemplateId, dto.LatestVersion, dto.Tags ?? []);
    }

    /// <inheritdoc/>
    public async Task<TemplateVersion?> ResolveAsync(string templateId, string version, CancellationToken cancellationToken = default)
    {
        MGuard.NotEmpty(templateId);
        MGuard.NotEmpty(version);
        featureGate?.EnsureFeatureOrThrow(CapabilityKeys.PdfRegistry);

        bool cacheable = _options.CacheTtl > TimeSpan.Zero
            && !string.Equals(version, "latest", StringComparison.OrdinalIgnoreCase);
        string cacheKey = $"{templateId}@{version}";
        if (cacheable && _cache.TryGetValue(cacheKey, out var hit) && hit.ExpiresAt > DateTimeOffset.UtcNow)
            return hit.Version;

        using HttpResponseMessage response = await SendAsync(
            $"api/v1/pdf-templates/{Uri.EscapeDataString(templateId)}/versions/{Uri.EscapeDataString(version)}",
            cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;
        await EnsureSuccessAsync(response, templateId, version, cancellationToken);

        TemplateVersionDto? dto = await ReadJsonAsync<TemplateVersionDto>(response, templateId, version, cancellationToken);
        if (dto is null || string.IsNullOrWhiteSpace(dto.TemplateId) || string.IsNullOrWhiteSpace(dto.Version))
            throw new PdfTemplateRegistryException(
                $"[PdfRegistry] Template '{templateId}@{version}' payload is malformed (missing templateId/version).",
                response.StatusCode);
        if (string.IsNullOrWhiteSpace(dto.ContentBase64))
            throw new PdfTemplateRegistryException(
                $"[PdfRegistry] Template '{templateId}@{version}' returned empty content; refusing to render an empty template.",
                response.StatusCode);

        byte[] content;
        try
        {
            content = Convert.FromBase64String(dto.ContentBase64);
        }
        catch (FormatException ex)
        {
            throw new PdfTemplateRegistryException(
                $"[PdfRegistry] Template '{templateId}@{version}' returned invalid base64 content.",
                response.StatusCode, ex);
        }
        if (content.Length == 0 || content.Length > _options.MaxContentBytes)
            throw new PdfTemplateRegistryException(
                $"[PdfRegistry] Template '{templateId}@{version}' content size {content.Length} bytes is outside the allowed range (1..{_options.MaxContentBytes}).",
                response.StatusCode);

        var resolved = new TemplateVersion(
            dto.TemplateId, dto.Version, dto.ContentType ?? "text/html", content, dto.PublishedAt);
        if (cacheable)
            _cache[cacheKey] = (resolved, DateTimeOffset.UtcNow + _options.CacheTtl);
        return resolved;
    }

    /// <inheritdoc/>
    public Task<IAsyncDisposable> SubscribeAsync(IAsyncObserver<TemplateChange> observer, CancellationToken cancellationToken = default)
    {
        featureGate?.EnsureFeatureOrThrow(CapabilityKeys.PdfRegistry);
throw new NotSupportedException(
            "HttpPdfTemplateRegistry does not provide push change notifications. Poll specific templates " +
            "with PdfTemplateHotReload, or use the control-plane hot-reload transport for watch-all push.");
    }

    private async Task<HttpResponseMessage> SendAsync(string relativeUrl, CancellationToken cancellationToken)
    {
        HttpClient client = httpClientFactory.CreateClient(PdfTemplateRegistryOptions.HttpClientName);
        using var request = new HttpRequestMessage(HttpMethod.Get, relativeUrl);
        if (_options.AccessTokenFactory is not null)
        {
            string? token = await _options.AccessTokenFactory(cancellationToken);
            if (!string.IsNullOrWhiteSpace(token))
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }
        return await client.SendAsync(request, cancellationToken);
    }

    private async Task EnsureSuccessAsync(
        HttpResponseMessage response, string templateId, string? version, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
            return;
        string body = string.Empty;
        try { body = await response.Content.ReadAsStringAsync(cancellationToken); } catch { /* body is diagnostic only */ }
        if (body.Length > 512) body = body[..512];
        logger?.Error(null,
            "[PdfRegistry] Request for template {TemplateId}@{Version} failed: {Status} {Body}",
            templateId, version ?? "-", (int)response.StatusCode, body);
        throw new PdfTemplateRegistryException(
            $"[PdfRegistry] Request for template '{templateId}'{(version is null ? "" : $"@{version}")} failed with {(int)response.StatusCode} {response.StatusCode}.",
            response.StatusCode);
    }

    private static async Task<T?> ReadJsonAsync<T>(
        HttpResponseMessage response, string templateId, string? version, CancellationToken cancellationToken)
    {
        try
        {
            return await response.Content.ReadFromJsonAsync<T>(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new PdfTemplateRegistryException(
                $"[PdfRegistry] Template '{templateId}'{(version is null ? "" : $"@{version}")} returned unreadable JSON.",
                response.StatusCode, ex);
        }
    }

    /// <summary>Wire DTO for a template descriptor.</summary>
    public sealed record TemplateDescriptorDto(string TemplateId, string? Name, string LatestVersion, List<string>? Tags);

    /// <summary>Wire DTO for a resolved template version; content is base64-encoded.</summary>
    public sealed record TemplateVersionDto(string TemplateId, string Version, string? ContentType, string? ContentBase64, DateTimeOffset PublishedAt);
}
#pragma warning restore MSTD0001
