#pragma warning disable CS1591 // Designer/lifecycle API documented at type level
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Muonroi.Pdf.Enterprise.Registry;

/// <summary>Lifecycle status of a template version.</summary>
public enum PdfTemplateVersionStatus { Draft, Published, Archived }

/// <summary>Managed template version (server-side lifecycle record).</summary>
public sealed record PdfManagedTemplateVersion(
    string TenantId, string TemplateId, string Version, string Name, string DocumentType,
    string Html, PdfTemplateVersionStatus Status, string Author, string? ChangeNote,
    DateTimeOffset CreatedAt, DateTimeOffset? PublishedAt, string Checksum,
    IReadOnlyDictionary<string, object?>? SampleFacts);

/// <summary>Audit entry for template lifecycle actions.</summary>
public sealed record PdfTemplateAuditEntry(
    string TenantId, string TemplateId, string Version, string Action, string Actor,
    DateTimeOffset At, string? Note, double? CanaryScore);

/// <summary>Storage abstraction for managed templates (in-memory / file shipped; DB by host).</summary>
public interface IPdfTemplateStore
{
    Task SaveAsync(PdfManagedTemplateVersion version, CancellationToken ct = default);
    Task<PdfManagedTemplateVersion?> GetAsync(string tenantId, string templateId, string version, CancellationToken ct = default);
    Task<IReadOnlyList<PdfManagedTemplateVersion>> ListAsync(string tenantId, string templateId, CancellationToken ct = default);
    Task AppendAuditAsync(PdfTemplateAuditEntry entry, CancellationToken ct = default);
    Task<IReadOnlyList<PdfTemplateAuditEntry>> AuditAsync(string tenantId, string templateId, CancellationToken ct = default);
}

/// <summary>Thread-safe in-memory store (dev/tests/single-node).</summary>
public sealed class InMemoryPdfTemplateStore : IPdfTemplateStore
{
    private readonly ConcurrentDictionary<string, PdfManagedTemplateVersion> _v = new();
    private readonly ConcurrentBag<PdfTemplateAuditEntry> _audit = [];
    private static string Key(string t, string id, string v) => $"{t}\n{id}\n{v}";
    public Task SaveAsync(PdfManagedTemplateVersion version, CancellationToken ct = default)
    { _v[Key(version.TenantId, version.TemplateId, version.Version)] = version; return Task.CompletedTask; }
    public Task<PdfManagedTemplateVersion?> GetAsync(string tenantId, string templateId, string version, CancellationToken ct = default)
        => Task.FromResult(_v.TryGetValue(Key(tenantId, templateId, version), out var v) ? v : null);
    public Task<IReadOnlyList<PdfManagedTemplateVersion>> ListAsync(string tenantId, string templateId, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<PdfManagedTemplateVersion>>(_v.Values
            .Where(v => v.TenantId == tenantId && v.TemplateId == templateId)
            .OrderBy(v => v.CreatedAt).ToList());
    public Task AppendAuditAsync(PdfTemplateAuditEntry entry, CancellationToken ct = default)
    { _audit.Add(entry); return Task.CompletedTask; }
    public Task<IReadOnlyList<PdfTemplateAuditEntry>> AuditAsync(string tenantId, string templateId, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<PdfTemplateAuditEntry>>(_audit
            .Where(a => a.TenantId == tenantId && a.TemplateId == templateId)
            .OrderBy(a => a.At).ToList());
}

/// <summary>JSON-file store: one file per version under root/{tenant}/{template}/{version}.json.</summary>
public sealed class FilePdfTemplateStore(string rootDirectory) : IPdfTemplateStore
{
    private string Dir(string tenant, string id) =>
        Path.Combine(rootDirectory, Sanitize(tenant), Sanitize(id));
    private static string Sanitize(string s) =>
        string.Concat(s.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '_'));

    public async Task SaveAsync(PdfManagedTemplateVersion version, CancellationToken ct = default)
    {
        string dir = Dir(version.TenantId, version.TemplateId);
        Directory.CreateDirectory(dir);
        await File.WriteAllTextAsync(
            Path.Combine(dir, Sanitize(version.Version) + ".json"),
            JsonSerializer.Serialize(version), ct);
    }
    public async Task<PdfManagedTemplateVersion?> GetAsync(string tenantId, string templateId, string version, CancellationToken ct = default)
    {
        string path = Path.Combine(Dir(tenantId, templateId), Sanitize(version) + ".json");
        if (!File.Exists(path)) return null;
        return JsonSerializer.Deserialize<PdfManagedTemplateVersion>(
            await File.ReadAllTextAsync(path, ct));
    }
    public async Task<IReadOnlyList<PdfManagedTemplateVersion>> ListAsync(string tenantId, string templateId, CancellationToken ct = default)
    {
        string dir = Dir(tenantId, templateId);
        if (!Directory.Exists(dir)) return [];
        var list = new List<PdfManagedTemplateVersion>();
        foreach (string f in Directory.EnumerateFiles(dir, "*.json"))
        {
            if (Path.GetFileName(f) == "audit.json") continue;
            var v = JsonSerializer.Deserialize<PdfManagedTemplateVersion>(
                await File.ReadAllTextAsync(f, ct));
            if (v is not null) list.Add(v);
        }
        return list.OrderBy(v => v.CreatedAt).ToList();
    }
    public async Task AppendAuditAsync(PdfTemplateAuditEntry entry, CancellationToken ct = default)
    {
        var all = (await AuditAsync(entry.TenantId, entry.TemplateId, ct)).ToList();
        all.Add(entry);
        string dir = Dir(entry.TenantId, entry.TemplateId);
        Directory.CreateDirectory(dir);
        await File.WriteAllTextAsync(Path.Combine(dir, "audit.json"),
            JsonSerializer.Serialize(all), ct);
    }
    public async Task<IReadOnlyList<PdfTemplateAuditEntry>> AuditAsync(string tenantId, string templateId, CancellationToken ct = default)
    {
        string path = Path.Combine(Dir(tenantId, templateId), "audit.json");
        if (!File.Exists(path)) return [];
        return JsonSerializer.Deserialize<List<PdfTemplateAuditEntry>>(
            await File.ReadAllTextAsync(path, ct)) ?? [];
    }
}

/// <summary>
/// Template lifecycle manager (gate <c>pdf.registry</c> for management ops):
/// draft -> publish (optional canary gate) -> rollback by re-publishing an old
/// version; consumers pin a version or follow latest published.
/// </summary>
public interface IPdfTemplateLifecycle
{
    Task<PdfManagedTemplateVersion> SaveDraftAsync(
        string tenantId, string templateId, string version, string name, string documentType,
        string html, string author, string? changeNote = null,
        IReadOnlyDictionary<string, object?>? sampleFacts = null, CancellationToken ct = default);
    Task<PdfManagedTemplateVersion> PublishAsync(
        string tenantId, string templateId, string version, string actor,
        bool approvedDespiteCanary = false, CancellationToken ct = default);
    Task<PdfManagedTemplateVersion> RollbackAsync(
        string tenantId, string templateId, string version, string actor, CancellationToken ct = default);
    Task<PdfManagedTemplateVersion?> ResolveAsync(
        string tenantId, string templateId, string version = "latest", CancellationToken ct = default);
    Task<IReadOnlyList<PdfTemplateAuditEntry>> AuditAsync(string tenantId, string templateId, CancellationToken ct = default);
}

[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Lifecycle validation.")]
public sealed class PdfTemplateLifecycle(
    IPdfTemplateStore store, IFeatureGate gate,
    Quality.IPdfCanaryPublishGate? canary = null) : IPdfTemplateLifecycle
{
    public async Task<PdfManagedTemplateVersion> SaveDraftAsync(
        string tenantId, string templateId, string version, string name, string documentType,
        string html, string author, string? changeNote = null,
        IReadOnlyDictionary<string, object?>? sampleFacts = null, CancellationToken ct = default)
    {
        gate.EnsureFeatureOrThrow(CapabilityKeys.PdfRegistry);
        var record = new PdfManagedTemplateVersion(
            tenantId, templateId, version, name, documentType, html,
            PdfTemplateVersionStatus.Draft, author, changeNote,
            DateTimeOffset.UtcNow, null, Checksum(html), sampleFacts);
        await store.SaveAsync(record, ct);
        await store.AppendAuditAsync(new(tenantId, templateId, version, "draft", author,
            DateTimeOffset.UtcNow, changeNote, null), ct);
        return record;
    }

    public async Task<PdfManagedTemplateVersion> PublishAsync(
        string tenantId, string templateId, string version, string actor,
        bool approvedDespiteCanary = false, CancellationToken ct = default)
    {
        gate.EnsureFeatureOrThrow(CapabilityKeys.PdfRegistry);
        PdfManagedTemplateVersion draft = await store.GetAsync(tenantId, templateId, version, ct)
            ?? throw new InvalidOperationException($"Template {templateId}@{version} not found.");
        PdfManagedTemplateVersion? current = await ResolveAsync(tenantId, templateId, "latest", ct);

        double? score = null;
        if (canary is not null && current is not null && current.Version != version)
        {
            Quality.PdfCanaryReport report = await canary.EvaluateAsync(current, draft, ct);
            score = report.Score;
            if (!report.Passed && !approvedDespiteCanary)
            {
                await store.AppendAuditAsync(new(tenantId, templateId, version, "canary-blocked",
                    actor, DateTimeOffset.UtcNow, report.Summary, score), ct);
                throw new Quality.PdfCanaryBlockedException(report);
            }
        }
        // Archive previously published, publish this one.
        foreach (var v in await store.ListAsync(tenantId, templateId, ct))
            if (v.Status == PdfTemplateVersionStatus.Published && v.Version != version)
                await store.SaveAsync(v with { Status = PdfTemplateVersionStatus.Archived }, ct);
        PdfManagedTemplateVersion published = draft with
        {
            Status = PdfTemplateVersionStatus.Published,
            PublishedAt = DateTimeOffset.UtcNow,
        };
        await store.SaveAsync(published, ct);
        await store.AppendAuditAsync(new(tenantId, templateId, version, "publish", actor,
            DateTimeOffset.UtcNow, approvedDespiteCanary ? "approved despite canary" : null, score), ct);
        return published;
    }

    public Task<PdfManagedTemplateVersion> RollbackAsync(
        string tenantId, string templateId, string version, string actor, CancellationToken ct = default)
        => PublishAsync(tenantId, templateId, version, actor, approvedDespiteCanary: true, ct);

    public async Task<PdfManagedTemplateVersion?> ResolveAsync(
        string tenantId, string templateId, string version = "latest", CancellationToken ct = default)
    {
        if (version != "latest")
            return await store.GetAsync(tenantId, templateId, version, ct);
        var all = await store.ListAsync(tenantId, templateId, ct);
        return all.Where(v => v.Status == PdfTemplateVersionStatus.Published)
            .OrderByDescending(v => v.PublishedAt).FirstOrDefault();
    }

    public Task<IReadOnlyList<PdfTemplateAuditEntry>> AuditAsync(
        string tenantId, string templateId, CancellationToken ct = default)
        => store.AuditAsync(tenantId, templateId, ct);

    internal static string Checksum(string html) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(html))).ToLowerInvariant();
}

/// <summary>
/// Adapts the managed store to the existing <see cref="IMPdfTemplateRegistry"/> client
/// contract (Lookup/Resolve), so hot-reload polling works against local lifecycle data.
/// Tenant is fixed per adapter instance (host resolves tenant from context).
/// </summary>
public sealed class ManagedPdfTemplateRegistry(
    IPdfTemplateStore store, string tenantId, IFeatureGate? gate = null) : IMPdfTemplateRegistry
{
    public async Task<TemplateDescriptor?> LookupAsync(string templateId, CancellationToken cancellationToken = default)
    {
        gate?.EnsureFeatureOrThrow(CapabilityKeys.PdfRegistry);
        var all = await store.ListAsync(tenantId, templateId, cancellationToken);
        var published = all.Where(v => v.Status == PdfTemplateVersionStatus.Published)
            .OrderByDescending(v => v.PublishedAt).FirstOrDefault();
        return published is null ? null
            : new TemplateDescriptor(templateId, published.Name, published.Version, [published.DocumentType]);
    }

    public async Task<TemplateVersion?> ResolveAsync(string templateId, string version, CancellationToken cancellationToken = default)
    {
        gate?.EnsureFeatureOrThrow(CapabilityKeys.PdfRegistry);
        var all = await store.ListAsync(tenantId, templateId, cancellationToken);
        var v = version == "latest"
            ? all.Where(x => x.Status == PdfTemplateVersionStatus.Published)
                 .OrderByDescending(x => x.PublishedAt).FirstOrDefault()
            : all.FirstOrDefault(x => x.Version == version);
        return v is null ? null : new TemplateVersion(
            templateId, v.Version, "text/html",
            Encoding.UTF8.GetBytes(v.Html), v.PublishedAt ?? v.CreatedAt);
    }

    public Task<IAsyncDisposable> SubscribeAsync(
        IAsyncObserver<TemplateChange> observer, CancellationToken cancellationToken = default)
        => Task.FromResult<IAsyncDisposable>(new NoopDisposable());

    private sealed class NoopDisposable : IAsyncDisposable
    { public ValueTask DisposeAsync() => ValueTask.CompletedTask; }
}
