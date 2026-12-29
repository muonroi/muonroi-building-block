# Muonroi.Pdf.Enterprise

Commercial enterprise layer for [Muonroi.Pdf](../Muonroi.Pdf/README.md): license-gated
capabilities, per-tenant usage metering, an HTTP template registry with polling
hot-reload, and a visual-regression (SSIM) canary gate. Pure managed, no native deps.

## Capabilities

| Key | Feature |
|---|---|
| `pdf.registry` | Template registry lookup/resolve + hot-reload polling |
| `pdf.canary` | SSIM visual quality gate (`SsimScorer` + `PngDecoder`) |
| `pdf.designer` | Reserved for the template designer |

Capabilities are checked through `IFeatureGate` against the Muonroi license
(`LicenseConfigs`); unlicensed use throws `FeatureNotLicensedException`.

## Quick start

```csharp
// 1. Community PDF engine
builder.Services.AddPdf(builder.Configuration);

// 2. Enterprise governance + license (LicenseConfigs in appsettings.json)
builder.Services.AddMEnterpriseGovernance(builder.Configuration);

// 3. Optional: per-tenant quota store used by metering
builder.Services.AddTenantQuotaManagement();

// 4. Enterprise PDF: gate + metering wrapper + template registry
builder.Services.AddPdfEnterprise(options =>
{
    options.Registry.BaseAddress = new Uri("https://control-plane.example.com/");
    // options.Registry.AccessTokenFactory = ct => GetTokenAsync(ct);
});
```

Order matters: `AddPdfEnterprise()` decorates the `IMPdfService` registered by
`AddPdf()` and fails fast if it is missing. Calling it twice is a no-op.

Render as usual — metering records rendered **pages** per tenant:

```csharp
var pdf = sp.GetRequiredService<IMPdfService>();
var (bytes, meta) = await pdf.RenderToBytesAsync(html, new PdfRenderOptions());
```

## Template registry

```csharp
var registry = sp.GetRequiredService<IMPdfTemplateRegistry>();
TemplateDescriptor? info = await registry.LookupAsync("invoice");
TemplateVersion? tpl = await registry.ResolveAsync("invoice", "latest");
string html = Encoding.UTF8.GetString(tpl!.Content.Span);
```

Resolved immutable versions are cached in memory (`Registry.CacheTtl`, default
10 min); content is size-capped (`Registry.MaxContentBytes`, default 10 MiB).
Registry errors throw `PdfTemplateRegistryException`; unknown templates return null.

Hot-reload polling (no push transport required):

```csharp
var hotReload = new PdfTemplateHotReload(
    registry, observer,
    new PdfTemplateHotReloadOptions { TemplateIds = ["invoice"], PollInterval = TimeSpan.FromSeconds(30) },
    logger, sp.GetRequiredService<IFeatureGate>());
await hotReload.StartAsync(cancellationToken);
```

## SSIM canary gate

```csharp
var (rgbA, w, h) = PngDecoder.DecodeRgb(referencePng);   // 8-bit RGB, non-interlaced
var (rgbB, _, _) = PngDecoder.DecodeRgb(candidatePng);
double score = SsimScorer.Compare(rgbA, rgbB, w, h);     // 1.0 = identical
```

## License

Commercial package — requires a Muonroi license including the capability keys above.
Activation (online or offline) is handled by Muonroi.Governance.Enterprise.

## Designer (pdf.designer / pdf.registry / pdf.canary)

Governed document generation from rule-engine facts: rule computes numbers,
template only presents them.

- `IPdfTemplateRenderer.RenderAsync(templateHtml, facts, options)` binds
  `{{fact}}`, `{{total | money}}`, `{{#each items}}`, `{{#if tier == 'vip'}}`
  (HTML-escaped by default, `{{{raw}}}` explicit), renders under strict policy,
  stamps template/workflow/trace metadata, optionally embeds trace JSON (PDF/A-3).
  `ExtractSchema(template)` lists required facts for Studio binding picker.
- `IPdfTemplateLifecycle`: draft -> publish -> rollback, pin version or latest,
  tenant-scoped, audit log; `InMemoryPdfTemplateStore` / `FilePdfTemplateStore`,
  `ManagedPdfTemplateRegistry` adapts the store to `IMPdfTemplateRegistry`.
- `IPdfCanaryPublishGate`: on publish, renders golden samples old vs new;
  SSIM when host supplies `IPdfPageRasterizer`, otherwise structural
  (page count + extracted-text similarity); below threshold blocks publish
  unless approved. All three registered by `AddPdfEnterprise()`.
