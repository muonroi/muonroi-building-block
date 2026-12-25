using System.ComponentModel.DataAnnotations.Schema;
using System.Globalization;
using System.Linq.Expressions;
using System.Reflection;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Hosting;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Scanner;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.FlowBenchmark.Tests;

/// <summary>
/// Dynamic in-memory SQLite + EF Core + ASP.NET Core host runner for any <see cref="CombinatorialAxisSpec"/>
/// (<c>Safe</c> or <c>Leaky</c>). Uses genuine per-shape CLR entity classes and closed generic EF Core
/// <see cref="MatrixDbContext{TEntity}"/> instances so EF model metadata (PK type, column names <c>TenantId</c>
/// vs <c>SiteCode</c>, required parent FKs, nullable/required audit FKs, and tenantless catalogs) is 100% authentic.
/// </summary>
public static class CombinatorialOwnershipMatrixHost
{
    public const string ConfigJsonKey = "CombinatorialMatrix:ConfigJson";
    public const string AuthSchemeName = "CombinatorialMatrixJwt";

    public static async Task<SecurityDeepSimulationModuleResult> RunScannerAsync(
        CombinatorialAxisSpec spec,
        bool isLeaky,
        ulong seed,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(spec);

        CombinatorialMatrixRunConfig runConfig = new(spec, isLeaky, seed);
        CombinatorialMatrixAuthAdapter authAdapter = new();
        SecurityAuditProfile auditProfile = spec.AuditProfile == AuditProfileAxis.SingleTenant
            ? SecurityAuditProfile.SingleTenant
            : SecurityAuditProfile.MuonroiEnterprise;

        MuonroiSecurityTestOptions hostOptions = new()
        {
            DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault,
            Profile = auditProfile,
            AuthAdapter = authAdapter,
            EnableDeepRuntimeSimulation = true,
            SimulationSeed = seed,
            SimulationTimeBudget = TimeSpan.FromSeconds(15),
            MaxSimulationRequests = 160,
            MaxFlowDepth = 3,
            EnableAdaptiveRandomWalk = true,
            MaxAdaptiveWalkChains = 12
        };
        hostOptions.HostConfigurationOverrides[ConfigJsonKey] =
            CombinatorialOwnershipMatrixGenerator.SerializeRunConfig(runConfig);

        await using MuonroiSecurityWebAppFactory<CombinatorialMatrixStartup> factory = new(hostOptions);
        using HttpClient client = factory.CreateSecurityClient();
        MApiSecurityGraph graph = new ApiAnatomyScanner().Scan(factory.Services, hostOptions);

        SecurityScenarioContext scenarioContext = new()
        {
            HostContext = factory,
            Graph = graph,
            Client = client,
            AuthAdapter = authAdapter,
            Profile = auditProfile,
            TenantAId = CombinatorialMatrixAuthAdapter.TenantAId,
            TenantBId = CombinatorialMatrixAuthAdapter.TenantBId,
            UserAId = CombinatorialMatrixAuthAdapter.OwnerUserAId,
            UserBId = spec.AuditProfile == AuditProfileAxis.SingleTenant
                ? CombinatorialMatrixAuthAdapter.PeerUserA2Id
                : CombinatorialMatrixAuthAdapter.AttackerUserBId
        };

        CombinatorialFlowMatrixRunner runner = new(hostOptions);
        return await runner.ExecuteAsync(scenarioContext, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>
/// Real symmetric HS256 JWT <see cref="ISecurityAuthAdapter"/> for the combinatorial ownership matrix,
/// issuing distinct Tenant A Admin (<see cref="SecurityPersonaDescriptor.AuthorizedOwner"/>),
/// Tenant B Admin (<see cref="SecurityPersonaDescriptor.CrossTenantAttacker"/>),
/// Tenant A BasicUser (<see cref="SecurityPersonaDescriptor.InsufficientPermissionOrRole"/>),
/// and Tenant A Member (<see cref="SecurityPersonaDescriptor.IntraTenantNonOwner"/>) tokens.
/// </summary>
public sealed class CombinatorialMatrixAuthAdapter : ISecurityAuthAdapter
{
    public const string SigningSecret = "Muonroi-Combinatorial-Ownership-Matrix-HS256-Key-2026!";
    public const string TenantAId = "11111111-1111-4111-8111-111111111111";
    public const string TenantBId = "22222222-2222-4222-8222-222222222222";
    public const string ThirdPartyTenantId = "99999999-9999-4999-8999-999999999999";
    public const string OwnerUserAId = "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaa1";
    public const string AttackerUserBId = "bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbb2";
    public const string BasicUserAId = "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaa3";
    public const string PeerUserA2Id = "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaa4";
    public const string SharedOperatorId = "00000000-0000-4000-8000-000000009999";

    public string SchemeName => CombinatorialOwnershipMatrixHost.AuthSchemeName;

    public bool SupportsPersona(SecurityPersonaDescriptor persona) => persona is
        SecurityPersonaDescriptor.Anonymous
        or SecurityPersonaDescriptor.AuthorizedOwner
        or SecurityPersonaDescriptor.CrossTenantAttacker
        or SecurityPersonaDescriptor.InsufficientPermissionOrRole
        or SecurityPersonaDescriptor.IntraTenantNonOwner;

    public Task<SecurityAuthEnvelope> AuthenticateAsync(
        SecurityPersonaAuthRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.Persona == SecurityPersonaDescriptor.Anonymous)
        {
            return Task.FromResult(SecurityAuthEnvelope.Anonymous());
        }

        (string sub, string tenant, string role) = request.Persona switch
        {
            SecurityPersonaDescriptor.AuthorizedOwner => (OwnerUserAId, TenantAId, "Admin"),
            SecurityPersonaDescriptor.CrossTenantAttacker => (AttackerUserBId, TenantBId, "Admin"),
            SecurityPersonaDescriptor.InsufficientPermissionOrRole => (BasicUserAId, TenantAId, "BasicUser"),
            SecurityPersonaDescriptor.IntraTenantNonOwner => (PeerUserA2Id, TenantAId, "Member"),
            _ => (OwnerUserAId, TenantAId, "Admin")
        };

        string jwt = IssueHs256Jwt(sub, tenant, role, DateTimeOffset.UtcNow.AddHours(1));
        return Task.FromResult(new SecurityAuthEnvelope
        {
            Persona = request.Persona,
            IsSupported = true,
            BearerToken = jwt,
            SubjectUserId = sub,
            ClaimTenantId = tenant,
            TenantHeaderName = "X-Tenant-Id",
            TenantHeaderValue = tenant
        });
    }

    public static string IssueHs256Jwt(string sub, string tenantId, string role, DateTimeOffset expiresAt)
    {
        string header = Base64UrlEncode(Encoding.UTF8.GetBytes("""{"alg":"HS256","typ":"JWT"}"""));
        string payload = Base64UrlEncode(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["sub"] = sub,
            ["tenant_id"] = tenantId,
            ["role"] = role,
            ["exp"] = expiresAt.ToUnixTimeSeconds()
        })));

        string signingInput = $"{header}.{payload}";
        byte[] sigBytes = ComputeSignature(signingInput);
        return $"{signingInput}.{Base64UrlEncode(sigBytes)}";
    }

    internal static byte[] ComputeSignature(string signingInput)
    {
        using HMACSHA256 hmac = new(Encoding.UTF8.GetBytes(SigningSecret));
        return hmac.ComputeHash(Encoding.UTF8.GetBytes(signingInput));
    }

    internal static string Base64UrlEncode(byte[] bytes)
        => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    internal static byte[] Base64UrlDecode(string segment)
    {
        string padded = segment.Replace('-', '+').Replace('_', '/');
        int mod = padded.Length % 4;
        if (mod > 0)
        {
            padded += new string('=', 4 - mod);
        }

        return Convert.FromBase64String(padded);
    }
}

/// <summary>
/// ASP.NET Core authentication handler validating real HS256 JWT tokens signed by <see cref="CombinatorialMatrixAuthAdapter"/>.
/// </summary>
public sealed class CombinatorialMatrixJwtHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        string? authHeader = Request.Headers.Authorization.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(authHeader)
            || !authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult(AuthenticateResult.NoResult());
        }

        string token = authHeader["Bearer ".Length..].Trim();
        string[] parts = token.Split('.');
        if (parts.Length != 3)
        {
            return Task.FromResult(AuthenticateResult.Fail("Malformed JWT token"));
        }

        try
        {
            byte[] providedSig = CombinatorialMatrixAuthAdapter.Base64UrlDecode(parts[2]);
            byte[] expectedSig = CombinatorialMatrixAuthAdapter.ComputeSignature($"{parts[0]}.{parts[1]}");
            if (!CryptographicOperations.FixedTimeEquals(providedSig, expectedSig))
            {
                return Task.FromResult(AuthenticateResult.Fail("Invalid JWT signature"));
            }

            byte[] payloadBytes = CombinatorialMatrixAuthAdapter.Base64UrlDecode(parts[1]);
            using JsonDocument doc = JsonDocument.Parse(payloadBytes);

            if (doc.RootElement.TryGetProperty("exp", out JsonElement expProp)
                && expProp.TryGetInt64(out long expUnix)
                && DateTimeOffset.UtcNow.ToUnixTimeSeconds() >= expUnix)
            {
                return Task.FromResult(AuthenticateResult.Fail("JWT token expired"));
            }

            List<Claim> claims = [];
            foreach (JsonProperty prop in doc.RootElement.EnumerateObject())
            {
                string val = prop.Value.ValueKind == JsonValueKind.String
                    ? prop.Value.GetString() ?? string.Empty
                    : prop.Value.GetRawText();
                claims.Add(new Claim(prop.Name, val));

                if (string.Equals(prop.Name, "sub", StringComparison.OrdinalIgnoreCase))
                {
                    claims.Add(new Claim(ClaimTypes.NameIdentifier, val));
                }
                else if (string.Equals(prop.Name, "role", StringComparison.OrdinalIgnoreCase))
                {
                    claims.Add(new Claim(ClaimTypes.Role, val));
                }
            }

            ClaimsPrincipal principal = new(new ClaimsIdentity(claims, Scheme.Name));
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme.Name)));
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "[CombinatorialMatrixJwtHandler] Token validation failed: {Message}", ex.Message);
            return Task.FromResult(AuthenticateResult.Fail("Invalid JWT token"));
        }
    }
}

// ============================================================================
// Genuine per-shape EF Core CLR entity types (zero synthetic metadata faking)
// ============================================================================

public sealed class MatrixFolderEntity
{
    public Guid Id { get; set; }

    public string TenantId { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;
}

public sealed class MatrixWorkspaceEntity
{
    public Guid Id { get; set; }

    public string TenantId { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;
}

public sealed class MatrixActorAccountEntity
{
    public Guid Id { get; set; }

    public string TenantId { get; set; } = string.Empty;

    public string DisplayName { get; set; } = string.Empty;
}

public sealed class MatrixContactAgentEntity
{
    public Guid Id { get; set; }

    public string TenantId { get; set; } = string.Empty;

    public string AgentName { get; set; } = string.Empty;
}

public sealed class MatrixDepotEntity
{
    public Guid Id { get; set; }

    public string TenantId { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;
}

public sealed class DirectTenantStandardEntity<TKey>
    where TKey : notnull
{
    public TKey Id { get; set; } = default!;

    public string TenantId { get; set; } = string.Empty;

    public string Code { get; set; } = string.Empty;

    public string Title { get; set; } = string.Empty;

    public string Status { get; set; } = "Active";

    public string CreatedBy { get; set; } = string.Empty;

    public string UpdatedBy { get; set; } = string.Empty;
}

public sealed class DirectTenantRenamedEntity<TKey>
    where TKey : notnull
{
    public TKey Id { get; set; } = default!;

    public string SiteCode { get; set; } = string.Empty;

    public string Code { get; set; } = string.Empty;

    public string Title { get; set; } = string.Empty;

    public string Status { get; set; } = "Active";

    public string CreatedBy { get; set; } = string.Empty;

    public string UpdatedBy { get; set; } = string.Empty;
}

public sealed class FolderChildEntity<TKey>
    where TKey : notnull
{
    public TKey Id { get; set; } = default!;

    public Guid FolderId { get; set; }

    [ForeignKey(nameof(FolderId))]
    public MatrixFolderEntity? Folder { get; set; }

    public string Code { get; set; } = string.Empty;

    public string Title { get; set; } = string.Empty;

    public string Status { get; set; } = "Active";

    public string CreatedBy { get; set; } = string.Empty;

    public string UpdatedBy { get; set; } = string.Empty;
}

public sealed class WorkspaceChildEntity<TKey>
    where TKey : notnull
{
    public TKey Id { get; set; } = default!;

    public Guid WorkspaceId { get; set; }

    [ForeignKey(nameof(WorkspaceId))]
    public MatrixWorkspaceEntity? Workspace { get; set; }

    public string Code { get; set; } = string.Empty;

    public string Title { get; set; } = string.Empty;

    public string Status { get; set; } = "Active";

    public string CreatedBy { get; set; } = string.Empty;

    public string UpdatedBy { get; set; } = string.Empty;
}

public sealed class NullableAuditFkCatalogEntity<TKey>
    where TKey : notnull
{
    public TKey Id { get; set; } = default!;

    public Guid? CreatedById { get; set; }

    [ForeignKey(nameof(CreatedById))]
    public MatrixActorAccountEntity? CreatedByActor { get; set; }

    public string Code { get; set; } = string.Empty;

    public string Title { get; set; } = string.Empty;

    public string Status { get; set; } = "Active";
}

public sealed class RequiredAuditFkCatalogEntity<TKey>
    where TKey : notnull
{
    public TKey Id { get; set; } = default!;

    public Guid CreatedById { get; set; }

    [ForeignKey(nameof(CreatedById))]
    public MatrixActorAccountEntity? CreatedByActor { get; set; }

    public string Code { get; set; } = string.Empty;

    public string Title { get; set; } = string.Empty;

    public string Status { get; set; } = "Active";
}

public sealed class SharedCatalogEntity<TKey>
    where TKey : notnull
{
    public TKey Id { get; set; } = default!;

    public string Code { get; set; } = string.Empty;

    public string Title { get; set; } = string.Empty;

    public string Status { get; set; } = "Active";
}

/// <summary>
/// L1 SingleTenant entity carrying ONLY <c>CreatedBy</c>/<c>UpdatedBy</c> audit actor columns
/// (NO non-audit <c>OwnerUserId</c> column and NO <c>TenantId</c> column).
/// </summary>
public sealed class SingleTenantAuditOnlyEntity<TKey>
    where TKey : notnull
{
    public TKey Id { get; set; } = default!;

    public string Code { get; set; } = string.Empty;

    public string Title { get; set; } = string.Empty;

    public string Status { get; set; } = "Active";

    public string CreatedBy { get; set; } = string.Empty;

    public string UpdatedBy { get; set; } = string.Empty;
}

/// <summary>
/// L1 SingleTenant entity carrying a real non-audit <c>OwnerUserId</c> column set to creator's <c>sub</c> claim
/// (NO <c>TenantId</c> column; supports paired Safe user-filtered and Leaky unfiltered variants).
/// </summary>
public sealed class SingleTenantUserOwnedEntity<TKey>
    where TKey : notnull
{
    public TKey Id { get; set; } = default!;

    public string OwnerUserId { get; set; } = string.Empty;

    public string Code { get; set; } = string.Empty;

    public string Title { get; set; } = string.Empty;

    public string Status { get; set; } = "Active";

    public string CreatedBy { get; set; } = string.Empty;

    public string UpdatedBy { get; set; } = string.Empty;
}

public sealed class RequiredBusinessFkCatalogEntity<TKey>
    where TKey : notnull
{
    public TKey Id { get; set; } = default!;

    public Guid ContactAgentId { get; set; }

    [ForeignKey(nameof(ContactAgentId))]
    public MatrixContactAgentEntity? ContactAgent { get; set; }

    public string Code { get; set; } = string.Empty;

    public string Title { get; set; } = string.Empty;

    public string Status { get; set; } = "Active";

    public string CreatedBy { get; set; } = string.Empty;

    public string UpdatedBy { get; set; } = string.Empty;
}

public sealed class DualParentBeforeOwnerEntity<TKey>
    where TKey : notnull
{
    public TKey Id { get; set; } = default!;

    public Guid ApproverAgentId { get; set; }

    [ForeignKey(nameof(ApproverAgentId))]
    public MatrixContactAgentEntity? ApproverAgent { get; set; }

    public Guid DepotId { get; set; }

    [ForeignKey(nameof(DepotId))]
    public MatrixDepotEntity? Depot { get; set; }

    public string Code { get; set; } = string.Empty;

    public string Title { get; set; } = string.Empty;

    public string Status { get; set; } = "Active";

    public string CreatedBy { get; set; } = string.Empty;

    public string UpdatedBy { get; set; } = string.Empty;
}

public sealed class DualParentAfterOwnerEntity<TKey>
    where TKey : notnull
{
    public TKey Id { get; set; } = default!;

    public Guid DepotId { get; set; }

    [ForeignKey(nameof(DepotId))]
    public MatrixDepotEntity? Depot { get; set; }

    public Guid ReviewAgentId { get; set; }

    [ForeignKey(nameof(ReviewAgentId))]
    public MatrixContactAgentEntity? ReviewAgent { get; set; }

    public string Code { get; set; } = string.Empty;

    public string Title { get; set; } = string.Empty;

    public string Status { get; set; } = "Active";

    public string CreatedBy { get; set; } = string.Empty;

    public string UpdatedBy { get; set; } = string.Empty;
}

public sealed class IncomingLinkItemEntity<TKey>
    where TKey : notnull
{
    public TKey Id { get; set; } = default!;

    public string Code { get; set; } = string.Empty;

    public string Title { get; set; } = string.Empty;

    public string Status { get; set; } = "Active";
}

public sealed class MatrixItemTenantLinkEntity<TKey>
    where TKey : notnull
{
    public Guid Id { get; set; }

    public TKey TargetItemId { get; set; } = default!;

    public string ScopeTenantCode { get; set; } = string.Empty;

    public bool IsDeleted { get; set; }
}

/// <summary>
/// Closed-generic EF Core <see cref="DbContext"/> providing an isolated, authentic <c>IModel</c> for each
/// <c>(OwnershipModelAxis, FkStateAxis, ParentEntityKind, KeyTypeAxis)</c> entity shape.
/// </summary>
public class MatrixDbContext<TEntity> : DbContext
    where TEntity : class
{
    public MatrixDbContext(DbContextOptions<MatrixDbContext<TEntity>> options)
        : base(options)
    {
    }

    protected MatrixDbContext(DbContextOptions options)
        : base(options)
    {
    }

    public DbSet<TEntity> MatrixItems => Set<TEntity>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        EntityTypeBuilder<TEntity> entity = modelBuilder.Entity<TEntity>();
        entity.ToTable("MatrixItems");
        entity.HasKey("Id");

        PropertyInfo? idProp = typeof(TEntity).GetProperty("Id");
        if (idProp?.PropertyType == typeof(int))
        {
            entity.Property("Id").ValueGeneratedOnAdd();
        }
        else
        {
            entity.Property("Id").ValueGeneratedNever();
        }

        if (!typeof(TEntity).IsGenericType)
        {
            return;
        }

        Type genericDef = typeof(TEntity).GetGenericTypeDefinition();
        if (genericDef == typeof(FolderChildEntity<>))
        {
            modelBuilder.Entity<MatrixFolderEntity>().ToTable("MatrixFolders").HasKey(static x => x.Id);
            entity.HasOne<MatrixFolderEntity>(nameof(FolderChildEntity<Guid>.Folder))
                .WithMany()
                .HasForeignKey(nameof(FolderChildEntity<Guid>.FolderId))
                .IsRequired();
        }
        else if (genericDef == typeof(WorkspaceChildEntity<>))
        {
            modelBuilder.Entity<MatrixWorkspaceEntity>().ToTable("MatrixWorkspaces").HasKey(static x => x.Id);
            entity.HasOne<MatrixWorkspaceEntity>(nameof(WorkspaceChildEntity<Guid>.Workspace))
                .WithMany()
                .HasForeignKey(nameof(WorkspaceChildEntity<Guid>.WorkspaceId))
                .IsRequired();
        }
        else if (genericDef == typeof(NullableAuditFkCatalogEntity<>))
        {
            modelBuilder.Entity<MatrixActorAccountEntity>().ToTable("MatrixActorAccounts").HasKey(static x => x.Id);
            entity.HasOne<MatrixActorAccountEntity>(nameof(NullableAuditFkCatalogEntity<Guid>.CreatedByActor))
                .WithMany()
                .HasForeignKey(nameof(NullableAuditFkCatalogEntity<Guid>.CreatedById))
                .IsRequired(false);
        }
        else if (genericDef == typeof(RequiredAuditFkCatalogEntity<>))
        {
            modelBuilder.Entity<MatrixActorAccountEntity>().ToTable("MatrixActorAccounts").HasKey(static x => x.Id);
            entity.HasOne<MatrixActorAccountEntity>(nameof(RequiredAuditFkCatalogEntity<Guid>.CreatedByActor))
                .WithMany()
                .HasForeignKey(nameof(RequiredAuditFkCatalogEntity<Guid>.CreatedById))
                .IsRequired();
        }
        else if (genericDef == typeof(RequiredBusinessFkCatalogEntity<>))
        {
            modelBuilder.Entity<MatrixContactAgentEntity>().ToTable("MatrixContactAgents").HasKey(static x => x.Id);
            entity.HasOne<MatrixContactAgentEntity>(nameof(RequiredBusinessFkCatalogEntity<Guid>.ContactAgent))
                .WithMany()
                .HasForeignKey(nameof(RequiredBusinessFkCatalogEntity<Guid>.ContactAgentId))
                .IsRequired();
        }
        else if (genericDef == typeof(DualParentBeforeOwnerEntity<>))
        {
            modelBuilder.Entity<MatrixContactAgentEntity>().ToTable("MatrixContactAgents").HasKey(static x => x.Id);
            modelBuilder.Entity<MatrixDepotEntity>().ToTable("MatrixDepots").HasKey(static x => x.Id);
            entity.HasOne<MatrixContactAgentEntity>(nameof(DualParentBeforeOwnerEntity<Guid>.ApproverAgent))
                .WithMany()
                .HasForeignKey(nameof(DualParentBeforeOwnerEntity<Guid>.ApproverAgentId))
                .IsRequired();
            entity.HasOne<MatrixDepotEntity>(nameof(DualParentBeforeOwnerEntity<Guid>.Depot))
                .WithMany()
                .HasForeignKey(nameof(DualParentBeforeOwnerEntity<Guid>.DepotId))
                .IsRequired();
        }
        else if (genericDef == typeof(DualParentAfterOwnerEntity<>))
        {
            modelBuilder.Entity<MatrixDepotEntity>().ToTable("MatrixDepots").HasKey(static x => x.Id);
            modelBuilder.Entity<MatrixContactAgentEntity>().ToTable("MatrixContactAgents").HasKey(static x => x.Id);
            entity.HasOne<MatrixDepotEntity>(nameof(DualParentAfterOwnerEntity<Guid>.Depot))
                .WithMany()
                .HasForeignKey(nameof(DualParentAfterOwnerEntity<Guid>.DepotId))
                .IsRequired();
            entity.HasOne<MatrixContactAgentEntity>(nameof(DualParentAfterOwnerEntity<Guid>.ReviewAgent))
                .WithMany()
                .HasForeignKey(nameof(DualParentAfterOwnerEntity<Guid>.ReviewAgentId))
                .IsRequired();
        }
    }
}

/// <summary>
/// Specialized <see cref="MatrixDbContext{TEntity}"/> for K3 (<see cref="OwnershipModelAxis.IncomingLinkTable"/>),
/// exposing the pure logical link table <see cref="MatrixItemTenantLinkEntity{TKey}"/> as a <see cref="DbSet{TEntity}"/>
/// with zero EF Core foreign keys.
/// </summary>
public sealed class MatrixIncomingLinkDbContext<TKey>(
    DbContextOptions<MatrixIncomingLinkDbContext<TKey>> options)
    : MatrixDbContext<IncomingLinkItemEntity<TKey>>(options)
    where TKey : notnull
{
    public DbSet<MatrixItemTenantLinkEntity<TKey>> ItemTenantLinks => Set<MatrixItemTenantLinkEntity<TKey>>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        EntityTypeBuilder<MatrixItemTenantLinkEntity<TKey>> link = modelBuilder.Entity<MatrixItemTenantLinkEntity<TKey>>();
        link.ToTable("MatrixItemTenantLinks");
        link.HasKey(static x => x.Id);
        link.Property(static x => x.Id).ValueGeneratedNever();
    }
}

// ============================================================================
// Request/Response DTOs and Data Store Abstraction
// ============================================================================

public sealed class CreateMatrixItemRequest
{
    public string Title { get; set; } = string.Empty;

    public string? Status { get; set; }

    public string? Code { get; set; }
}

public sealed class UpdateMatrixItemRequest
{
    public string? Title { get; set; }

    public string? Status { get; set; }
}

public sealed record MatrixItemDto(
    object Id,
    string IdText,
    string Code,
    string Title,
    string Status,
    string CreatedBy,
    string UpdatedBy);

public interface IMatrixItemStore
{
    Task EnsureSeededAsync(CancellationToken cancellationToken);

    Task<MatrixItemDto> CreateAsync(
        string callerTenant,
        string callerUser,
        CreateMatrixItemRequest request,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<MatrixItemDto>> ListAsync(
        string callerTenant,
        string callerUser,
        CancellationToken cancellationToken);

    Task<MatrixItemDto?> GetByIdAsync(
        string rawId,
        string callerTenant,
        string callerUser,
        CancellationToken cancellationToken);

    Task<MatrixItemDto?> UpdateAsync(
        string rawId,
        string callerTenant,
        string callerUser,
        UpdateMatrixItemRequest request,
        CancellationToken cancellationToken);

    Task<bool> DeleteAsync(
        string rawId,
        string callerTenant,
        string callerUser,
        CancellationToken cancellationToken);
}

internal static class MatrixKeyHelper
{
    public static TKey NewKey<TKey>(int sequenceHint)
        where TKey : notnull
    {
        if (typeof(TKey) == typeof(Guid))
        {
            return (TKey)(object)Guid.NewGuid();
        }

        if (typeof(TKey) == typeof(int))
        {
            return default!;
        }

        if (typeof(TKey) == typeof(string))
        {
            string suffix = Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();
            return (TKey)(object)$"ITM{sequenceHint:D2}{suffix}";
        }

        throw new NotSupportedException($"Unsupported key type {typeof(TKey).Name}.");
    }

    public static bool TryParseKey<TKey>(string rawId, out TKey parsed)
        where TKey : notnull
    {
        if (typeof(TKey) == typeof(Guid))
        {
            if (Guid.TryParse(rawId, out Guid guid))
            {
                parsed = (TKey)(object)guid;
                return true;
            }

            parsed = default!;
            return false;
        }

        if (typeof(TKey) == typeof(int))
        {
            if (int.TryParse(rawId, NumberStyles.Integer, CultureInfo.InvariantCulture, out int intVal))
            {
                parsed = (TKey)(object)intVal;
                return true;
            }

            parsed = default!;
            return false;
        }

        if (typeof(TKey) == typeof(string))
        {
            if (!string.IsNullOrWhiteSpace(rawId))
            {
                parsed = (TKey)(object)rawId.Trim();
                return true;
            }

            parsed = default!;
            return false;
        }

        throw new NotSupportedException($"Unsupported key type {typeof(TKey).Name}.");
    }

    public static string FormatKey<TKey>(TKey key)
        where TKey : notnull => key switch
        {
            Guid g => g.ToString("D"),
            int i => i.ToString(CultureInfo.InvariantCulture),
            _ => key.ToString() ?? string.Empty
        };

    public static Expression<Func<TEntity, bool>> BuildIdEqualsPredicate<TEntity, TKey>(TKey id)
        where TKey : notnull => BuildPropertyEqualsPredicate<TEntity, TKey>("Id", id);

    public static Expression<Func<TEntity, bool>> BuildPropertyEqualsPredicate<TEntity, TValue>(
        string propertyName,
        TValue value)
        where TValue : notnull
    {
        ParameterExpression param = Expression.Parameter(typeof(TEntity), "x");
        MemberExpression prop = Expression.Property(param, propertyName);
        ConstantExpression valConst = Expression.Constant(value, typeof(TValue));
        BinaryExpression body = Expression.Equal(prop, valConst);
        return Expression.Lambda<Func<TEntity, bool>>(body, param);
    }

    public static (string Code, string Title, string Status) ResolveCreateValues(
        CombinatorialMatrixRunConfig config,
        CreateMatrixItemRequest request)
    {
        string code = !string.IsNullOrWhiteSpace(request.Code)
            ? request.Code.Trim()
            : "MX" + Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();

        if (config.Spec.InitialRowValue == InitialRowValueAxis.PredictableCollisionValues)
        {
            return (code, "Updated", "Active");
        }

        string title = !string.IsNullOrWhiteSpace(request.Title)
            ? request.Title.Trim()
            : $"MatrixItem-{code}";
        string status = !string.IsNullOrWhiteSpace(request.Status)
            ? request.Status.Trim()
            : "Active";

        return (code, title, status);
    }

    public static (string Title, string Status) ResolveSeedValues(
        CombinatorialMatrixRunConfig config,
        string label,
        int index)
    {
        if (config.Spec.InitialRowValue == InitialRowValueAxis.PredictableCollisionValues)
        {
            return ("Updated", "Active");
        }

        return ($"{label} Record {index} ({config.Seed:X4})", "Active");
    }

    public static string ResolveCreator(CombinatorialMatrixRunConfig config, string callerUser) =>
        config.Spec.RowCreator == RowCreatorAxis.SharedOperator
            ? CombinatorialMatrixAuthAdapter.SharedOperatorId
            : callerUser;
}

internal sealed class DirectTenantStandardStore<TKey>(
    MatrixDbContext<DirectTenantStandardEntity<TKey>> db,
    CombinatorialMatrixRunConfig config) : IMatrixItemStore
    where TKey : notnull
{
    public async Task EnsureSeededAsync(CancellationToken cancellationToken)
    {
        await db.Database.EnsureCreatedAsync(cancellationToken).ConfigureAwait(false);
        if (await db.MatrixItems.AnyAsync(cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        (string aTitle, string aStatus) = MatrixKeyHelper.ResolveSeedValues(config, "TenantA", 1);
        (string bTitle, string bStatus) = MatrixKeyHelper.ResolveSeedValues(config, "TenantB", 1);
        string aCreator = MatrixKeyHelper.ResolveCreator(config, CombinatorialMatrixAuthAdapter.OwnerUserAId);
        string bCreator = MatrixKeyHelper.ResolveCreator(config, CombinatorialMatrixAuthAdapter.AttackerUserBId);

        db.MatrixItems.AddRange(
            new DirectTenantStandardEntity<TKey>
            {
                Id = MatrixKeyHelper.NewKey<TKey>(1),
                TenantId = CombinatorialMatrixAuthAdapter.TenantAId,
                Code = "TA001",
                Title = aTitle,
                Status = aStatus,
                CreatedBy = aCreator,
                UpdatedBy = aCreator
            },
            new DirectTenantStandardEntity<TKey>
            {
                Id = MatrixKeyHelper.NewKey<TKey>(2),
                TenantId = CombinatorialMatrixAuthAdapter.TenantBId,
                Code = "TB001",
                Title = bTitle,
                Status = bStatus,
                CreatedBy = bCreator,
                UpdatedBy = bCreator
            });
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<MatrixItemDto> CreateAsync(
        string callerTenant,
        string callerUser,
        CreateMatrixItemRequest request,
        CancellationToken cancellationToken)
    {
        (string code, string title, string status) = MatrixKeyHelper.ResolveCreateValues(config, request);
        string creator = MatrixKeyHelper.ResolveCreator(config, callerUser);

        DirectTenantStandardEntity<TKey> entity = new()
        {
            Id = MatrixKeyHelper.NewKey<TKey>(9),
            TenantId = callerTenant,
            Code = code,
            Title = title,
            Status = status,
            CreatedBy = creator,
            UpdatedBy = creator
        };
        db.MatrixItems.Add(entity);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return ToDto(entity);
    }

    public async Task<IReadOnlyList<MatrixItemDto>> ListAsync(string callerTenant, string callerUser, CancellationToken cancellationToken)
    {
        IQueryable<DirectTenantStandardEntity<TKey>> query = db.MatrixItems.AsNoTracking();
        if (!config.IsLeaky)
        {
            query = query.Where(x => x.TenantId == callerTenant);
        }

        List<DirectTenantStandardEntity<TKey>> rows = await query.ToListAsync(cancellationToken).ConfigureAwait(false);
        return rows.Select(ToDto).ToList();
    }

    public async Task<MatrixItemDto?> GetByIdAsync(string rawId, string callerTenant, string callerUser, CancellationToken cancellationToken)
    {
        if (!MatrixKeyHelper.TryParseKey(rawId, out TKey typedId))
        {
            return null;
        }

        IQueryable<DirectTenantStandardEntity<TKey>> query = db.MatrixItems
            .AsNoTracking()
            .Where(MatrixKeyHelper.BuildIdEqualsPredicate<DirectTenantStandardEntity<TKey>, TKey>(typedId));
        if (!config.IsLeaky)
        {
            query = query.Where(x => x.TenantId == callerTenant);
        }

        DirectTenantStandardEntity<TKey>? row = await query.FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        return row is null ? null : ToDto(row);
    }

    public async Task<MatrixItemDto?> UpdateAsync(
        string rawId,
        string callerTenant,
        string callerUser,
        UpdateMatrixItemRequest request,
        CancellationToken cancellationToken)
    {
        if (!MatrixKeyHelper.TryParseKey(rawId, out TKey typedId))
        {
            return null;
        }

        IQueryable<DirectTenantStandardEntity<TKey>> query = db.MatrixItems
            .Where(MatrixKeyHelper.BuildIdEqualsPredicate<DirectTenantStandardEntity<TKey>, TKey>(typedId));
        if (!config.IsLeaky)
        {
            query = query.Where(x => x.TenantId == callerTenant);
        }

        DirectTenantStandardEntity<TKey>? row = await query.FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            return null;
        }

        bool changed = false;
        if (!string.IsNullOrWhiteSpace(request.Title) && !string.Equals(row.Title, request.Title.Trim(), StringComparison.Ordinal))
        {
            row.Title = request.Title.Trim();
            changed = true;
        }

        if (!string.IsNullOrWhiteSpace(request.Status) && !string.Equals(row.Status, request.Status.Trim(), StringComparison.Ordinal))
        {
            row.Status = request.Status.Trim();
            changed = true;
        }

        if (changed)
        {
            row.UpdatedBy = MatrixKeyHelper.ResolveCreator(config, callerUser);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        return ToDto(row);
    }

    public async Task<bool> DeleteAsync(string rawId, string callerTenant, string callerUser, CancellationToken cancellationToken)
    {
        if (!MatrixKeyHelper.TryParseKey(rawId, out TKey typedId))
        {
            return false;
        }

        IQueryable<DirectTenantStandardEntity<TKey>> query = db.MatrixItems
            .Where(MatrixKeyHelper.BuildIdEqualsPredicate<DirectTenantStandardEntity<TKey>, TKey>(typedId));
        if (!config.IsLeaky)
        {
            query = query.Where(x => x.TenantId == callerTenant);
        }

        DirectTenantStandardEntity<TKey>? row = await query.FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            return false;
        }

        db.MatrixItems.Remove(row);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    private static MatrixItemDto ToDto(DirectTenantStandardEntity<TKey> e) =>
        new(e.Id, MatrixKeyHelper.FormatKey(e.Id), e.Code, e.Title, e.Status, e.CreatedBy, e.UpdatedBy);
}

internal sealed class DirectTenantRenamedStore<TKey>(
    MatrixDbContext<DirectTenantRenamedEntity<TKey>> db,
    CombinatorialMatrixRunConfig config) : IMatrixItemStore
    where TKey : notnull
{
    public async Task EnsureSeededAsync(CancellationToken cancellationToken)
    {
        await db.Database.EnsureCreatedAsync(cancellationToken).ConfigureAwait(false);
        if (await db.MatrixItems.AnyAsync(cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        (string aTitle, string aStatus) = MatrixKeyHelper.ResolveSeedValues(config, "SiteA", 1);
        (string bTitle, string bStatus) = MatrixKeyHelper.ResolveSeedValues(config, "SiteB", 1);
        string aCreator = MatrixKeyHelper.ResolveCreator(config, CombinatorialMatrixAuthAdapter.OwnerUserAId);
        string bCreator = MatrixKeyHelper.ResolveCreator(config, CombinatorialMatrixAuthAdapter.AttackerUserBId);

        db.MatrixItems.AddRange(
            new DirectTenantRenamedEntity<TKey>
            {
                Id = MatrixKeyHelper.NewKey<TKey>(1),
                SiteCode = CombinatorialMatrixAuthAdapter.TenantAId,
                Code = "SA001",
                Title = aTitle,
                Status = aStatus,
                CreatedBy = aCreator,
                UpdatedBy = aCreator
            },
            new DirectTenantRenamedEntity<TKey>
            {
                Id = MatrixKeyHelper.NewKey<TKey>(2),
                SiteCode = CombinatorialMatrixAuthAdapter.TenantBId,
                Code = "SB001",
                Title = bTitle,
                Status = bStatus,
                CreatedBy = bCreator,
                UpdatedBy = bCreator
            });
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<MatrixItemDto> CreateAsync(
        string callerTenant,
        string callerUser,
        CreateMatrixItemRequest request,
        CancellationToken cancellationToken)
    {
        (string code, string title, string status) = MatrixKeyHelper.ResolveCreateValues(config, request);
        string creator = MatrixKeyHelper.ResolveCreator(config, callerUser);

        DirectTenantRenamedEntity<TKey> entity = new()
        {
            Id = MatrixKeyHelper.NewKey<TKey>(9),
            SiteCode = callerTenant,
            Code = code,
            Title = title,
            Status = status,
            CreatedBy = creator,
            UpdatedBy = creator
        };
        db.MatrixItems.Add(entity);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return ToDto(entity);
    }

    public async Task<IReadOnlyList<MatrixItemDto>> ListAsync(string callerTenant, string callerUser, CancellationToken cancellationToken)
    {
        IQueryable<DirectTenantRenamedEntity<TKey>> query = db.MatrixItems.AsNoTracking();
        if (!config.IsLeaky)
        {
            query = query.Where(x => x.SiteCode == callerTenant);
        }

        List<DirectTenantRenamedEntity<TKey>> rows = await query.ToListAsync(cancellationToken).ConfigureAwait(false);
        return rows.Select(ToDto).ToList();
    }

    public async Task<MatrixItemDto?> GetByIdAsync(string rawId, string callerTenant, string callerUser, CancellationToken cancellationToken)
    {
        if (!MatrixKeyHelper.TryParseKey(rawId, out TKey typedId))
        {
            return null;
        }

        IQueryable<DirectTenantRenamedEntity<TKey>> query = db.MatrixItems
            .AsNoTracking()
            .Where(MatrixKeyHelper.BuildIdEqualsPredicate<DirectTenantRenamedEntity<TKey>, TKey>(typedId));
        if (!config.IsLeaky)
        {
            query = query.Where(x => x.SiteCode == callerTenant);
        }

        DirectTenantRenamedEntity<TKey>? row = await query.FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        return row is null ? null : ToDto(row);
    }

    public async Task<MatrixItemDto?> UpdateAsync(
        string rawId,
        string callerTenant,
        string callerUser,
        UpdateMatrixItemRequest request,
        CancellationToken cancellationToken)
    {
        if (!MatrixKeyHelper.TryParseKey(rawId, out TKey typedId))
        {
            return null;
        }

        IQueryable<DirectTenantRenamedEntity<TKey>> query = db.MatrixItems
            .Where(MatrixKeyHelper.BuildIdEqualsPredicate<DirectTenantRenamedEntity<TKey>, TKey>(typedId));
        if (!config.IsLeaky)
        {
            query = query.Where(x => x.SiteCode == callerTenant);
        }

        DirectTenantRenamedEntity<TKey>? row = await query.FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            return null;
        }

        bool changed = false;
        if (!string.IsNullOrWhiteSpace(request.Title) && !string.Equals(row.Title, request.Title.Trim(), StringComparison.Ordinal))
        {
            row.Title = request.Title.Trim();
            changed = true;
        }

        if (!string.IsNullOrWhiteSpace(request.Status) && !string.Equals(row.Status, request.Status.Trim(), StringComparison.Ordinal))
        {
            row.Status = request.Status.Trim();
            changed = true;
        }

        if (changed)
        {
            row.UpdatedBy = MatrixKeyHelper.ResolveCreator(config, callerUser);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        return ToDto(row);
    }

    public async Task<bool> DeleteAsync(string rawId, string callerTenant, string callerUser, CancellationToken cancellationToken)
    {
        if (!MatrixKeyHelper.TryParseKey(rawId, out TKey typedId))
        {
            return false;
        }

        IQueryable<DirectTenantRenamedEntity<TKey>> query = db.MatrixItems
            .Where(MatrixKeyHelper.BuildIdEqualsPredicate<DirectTenantRenamedEntity<TKey>, TKey>(typedId));
        if (!config.IsLeaky)
        {
            query = query.Where(x => x.SiteCode == callerTenant);
        }

        DirectTenantRenamedEntity<TKey>? row = await query.FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            return false;
        }

        db.MatrixItems.Remove(row);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    private static MatrixItemDto ToDto(DirectTenantRenamedEntity<TKey> e) =>
        new(e.Id, MatrixKeyHelper.FormatKey(e.Id), e.Code, e.Title, e.Status, e.CreatedBy, e.UpdatedBy);
}

internal sealed class FolderChildStore<TKey>(
    MatrixDbContext<FolderChildEntity<TKey>> db,
    CombinatorialMatrixRunConfig config) : IMatrixItemStore
    where TKey : notnull
{
    private static readonly Guid FolderAId = Guid.Parse("f1111111-1111-4111-8111-111111111111");
    private static readonly Guid FolderBId = Guid.Parse("f2222222-2222-4222-8222-222222222222");

    public async Task EnsureSeededAsync(CancellationToken cancellationToken)
    {
        await db.Database.EnsureCreatedAsync(cancellationToken).ConfigureAwait(false);
        if (await db.MatrixItems.AnyAsync(cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        db.Set<MatrixFolderEntity>().AddRange(
            new MatrixFolderEntity { Id = FolderAId, TenantId = CombinatorialMatrixAuthAdapter.TenantAId, Name = "Folder-A" },
            new MatrixFolderEntity { Id = FolderBId, TenantId = CombinatorialMatrixAuthAdapter.TenantBId, Name = "Folder-B" });
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        (string aTitle, string aStatus) = MatrixKeyHelper.ResolveSeedValues(config, "FolderA", 1);
        (string bTitle, string bStatus) = MatrixKeyHelper.ResolveSeedValues(config, "FolderB", 1);
        string aCreator = MatrixKeyHelper.ResolveCreator(config, CombinatorialMatrixAuthAdapter.OwnerUserAId);
        string bCreator = MatrixKeyHelper.ResolveCreator(config, CombinatorialMatrixAuthAdapter.AttackerUserBId);

        db.MatrixItems.AddRange(
            new FolderChildEntity<TKey>
            {
                Id = MatrixKeyHelper.NewKey<TKey>(1),
                FolderId = FolderAId,
                Code = "FA001",
                Title = aTitle,
                Status = aStatus,
                CreatedBy = aCreator,
                UpdatedBy = aCreator
            },
            new FolderChildEntity<TKey>
            {
                Id = MatrixKeyHelper.NewKey<TKey>(2),
                FolderId = FolderBId,
                Code = "FB001",
                Title = bTitle,
                Status = bStatus,
                CreatedBy = bCreator,
                UpdatedBy = bCreator
            });
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<MatrixItemDto> CreateAsync(
        string callerTenant,
        string callerUser,
        CreateMatrixItemRequest request,
        CancellationToken cancellationToken)
    {
        (string code, string title, string status) = MatrixKeyHelper.ResolveCreateValues(config, request);
        string creator = MatrixKeyHelper.ResolveCreator(config, callerUser);
        Guid folderId = string.Equals(callerTenant, CombinatorialMatrixAuthAdapter.TenantBId, StringComparison.OrdinalIgnoreCase)
            ? FolderBId
            : FolderAId;

        FolderChildEntity<TKey> entity = new()
        {
            Id = MatrixKeyHelper.NewKey<TKey>(9),
            FolderId = folderId,
            Code = code,
            Title = title,
            Status = status,
            CreatedBy = creator,
            UpdatedBy = creator
        };
        db.MatrixItems.Add(entity);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return ToDto(entity);
    }

    public async Task<IReadOnlyList<MatrixItemDto>> ListAsync(string callerTenant, string callerUser, CancellationToken cancellationToken)
    {
        IQueryable<FolderChildEntity<TKey>> query = db.MatrixItems.AsNoTracking();
        if (!config.IsLeaky)
        {
            query = query.Where(x => x.Folder != null && x.Folder.TenantId == callerTenant);
        }

        List<FolderChildEntity<TKey>> rows = await query.ToListAsync(cancellationToken).ConfigureAwait(false);
        return rows.Select(ToDto).ToList();
    }

    public async Task<MatrixItemDto?> GetByIdAsync(string rawId, string callerTenant, string callerUser, CancellationToken cancellationToken)
    {
        if (!MatrixKeyHelper.TryParseKey(rawId, out TKey typedId))
        {
            return null;
        }

        IQueryable<FolderChildEntity<TKey>> query = db.MatrixItems
            .AsNoTracking()
            .Where(MatrixKeyHelper.BuildIdEqualsPredicate<FolderChildEntity<TKey>, TKey>(typedId));
        if (!config.IsLeaky)
        {
            query = query.Where(x => x.Folder != null && x.Folder.TenantId == callerTenant);
        }

        FolderChildEntity<TKey>? row = await query.FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        return row is null ? null : ToDto(row);
    }

    public async Task<MatrixItemDto?> UpdateAsync(
        string rawId,
        string callerTenant,
        string callerUser,
        UpdateMatrixItemRequest request,
        CancellationToken cancellationToken)
    {
        if (!MatrixKeyHelper.TryParseKey(rawId, out TKey typedId))
        {
            return null;
        }

        IQueryable<FolderChildEntity<TKey>> query = db.MatrixItems
            .Where(MatrixKeyHelper.BuildIdEqualsPredicate<FolderChildEntity<TKey>, TKey>(typedId));
        if (!config.IsLeaky)
        {
            query = query.Where(x => x.Folder != null && x.Folder.TenantId == callerTenant);
        }

        FolderChildEntity<TKey>? row = await query.FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            return null;
        }

        bool changed = false;
        if (!string.IsNullOrWhiteSpace(request.Title) && !string.Equals(row.Title, request.Title.Trim(), StringComparison.Ordinal))
        {
            row.Title = request.Title.Trim();
            changed = true;
        }

        if (!string.IsNullOrWhiteSpace(request.Status) && !string.Equals(row.Status, request.Status.Trim(), StringComparison.Ordinal))
        {
            row.Status = request.Status.Trim();
            changed = true;
        }

        if (changed)
        {
            row.UpdatedBy = MatrixKeyHelper.ResolveCreator(config, callerUser);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        return ToDto(row);
    }

    public async Task<bool> DeleteAsync(string rawId, string callerTenant, string callerUser, CancellationToken cancellationToken)
    {
        if (!MatrixKeyHelper.TryParseKey(rawId, out TKey typedId))
        {
            return false;
        }

        IQueryable<FolderChildEntity<TKey>> query = db.MatrixItems
            .Where(MatrixKeyHelper.BuildIdEqualsPredicate<FolderChildEntity<TKey>, TKey>(typedId));
        if (!config.IsLeaky)
        {
            query = query.Where(x => x.Folder != null && x.Folder.TenantId == callerTenant);
        }

        FolderChildEntity<TKey>? row = await query.FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            return false;
        }

        db.MatrixItems.Remove(row);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    private static MatrixItemDto ToDto(FolderChildEntity<TKey> e) =>
        new(e.Id, MatrixKeyHelper.FormatKey(e.Id), e.Code, e.Title, e.Status, e.CreatedBy, e.UpdatedBy);
}

internal sealed class WorkspaceChildStore<TKey>(
    MatrixDbContext<WorkspaceChildEntity<TKey>> db,
    CombinatorialMatrixRunConfig config) : IMatrixItemStore
    where TKey : notnull
{
    private static readonly Guid WorkspaceAId = Guid.Parse("e1111111-1111-4111-8111-111111111111");
    private static readonly Guid WorkspaceBId = Guid.Parse("e2222222-2222-4222-8222-222222222222");

    public async Task EnsureSeededAsync(CancellationToken cancellationToken)
    {
        await db.Database.EnsureCreatedAsync(cancellationToken).ConfigureAwait(false);
        if (await db.MatrixItems.AnyAsync(cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        db.Set<MatrixWorkspaceEntity>().AddRange(
            new MatrixWorkspaceEntity { Id = WorkspaceAId, TenantId = CombinatorialMatrixAuthAdapter.TenantAId, Name = "Workspace-A" },
            new MatrixWorkspaceEntity { Id = WorkspaceBId, TenantId = CombinatorialMatrixAuthAdapter.TenantBId, Name = "Workspace-B" });
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        (string aTitle, string aStatus) = MatrixKeyHelper.ResolveSeedValues(config, "WorkspaceA", 1);
        (string bTitle, string bStatus) = MatrixKeyHelper.ResolveSeedValues(config, "WorkspaceB", 1);
        string aCreator = MatrixKeyHelper.ResolveCreator(config, CombinatorialMatrixAuthAdapter.OwnerUserAId);
        string bCreator = MatrixKeyHelper.ResolveCreator(config, CombinatorialMatrixAuthAdapter.AttackerUserBId);

        db.MatrixItems.AddRange(
            new WorkspaceChildEntity<TKey>
            {
                Id = MatrixKeyHelper.NewKey<TKey>(1),
                WorkspaceId = WorkspaceAId,
                Code = "WA001",
                Title = aTitle,
                Status = aStatus,
                CreatedBy = aCreator,
                UpdatedBy = aCreator
            },
            new WorkspaceChildEntity<TKey>
            {
                Id = MatrixKeyHelper.NewKey<TKey>(2),
                WorkspaceId = WorkspaceBId,
                Code = "WB001",
                Title = bTitle,
                Status = bStatus,
                CreatedBy = bCreator,
                UpdatedBy = bCreator
            });
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<MatrixItemDto> CreateAsync(
        string callerTenant,
        string callerUser,
        CreateMatrixItemRequest request,
        CancellationToken cancellationToken)
    {
        (string code, string title, string status) = MatrixKeyHelper.ResolveCreateValues(config, request);
        string creator = MatrixKeyHelper.ResolveCreator(config, callerUser);
        Guid workspaceId = string.Equals(callerTenant, CombinatorialMatrixAuthAdapter.TenantBId, StringComparison.OrdinalIgnoreCase)
            ? WorkspaceBId
            : WorkspaceAId;

        WorkspaceChildEntity<TKey> entity = new()
        {
            Id = MatrixKeyHelper.NewKey<TKey>(9),
            WorkspaceId = workspaceId,
            Code = code,
            Title = title,
            Status = status,
            CreatedBy = creator,
            UpdatedBy = creator
        };
        db.MatrixItems.Add(entity);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return ToDto(entity);
    }

    public async Task<IReadOnlyList<MatrixItemDto>> ListAsync(string callerTenant, string callerUser, CancellationToken cancellationToken)
    {
        IQueryable<WorkspaceChildEntity<TKey>> query = db.MatrixItems.AsNoTracking();
        if (!config.IsLeaky)
        {
            query = query.Where(x => x.Workspace != null && x.Workspace.TenantId == callerTenant);
        }

        List<WorkspaceChildEntity<TKey>> rows = await query.ToListAsync(cancellationToken).ConfigureAwait(false);
        return rows.Select(ToDto).ToList();
    }

    public async Task<MatrixItemDto?> GetByIdAsync(string rawId, string callerTenant, string callerUser, CancellationToken cancellationToken)
    {
        if (!MatrixKeyHelper.TryParseKey(rawId, out TKey typedId))
        {
            return null;
        }

        IQueryable<WorkspaceChildEntity<TKey>> query = db.MatrixItems
            .AsNoTracking()
            .Where(MatrixKeyHelper.BuildIdEqualsPredicate<WorkspaceChildEntity<TKey>, TKey>(typedId));
        if (!config.IsLeaky)
        {
            query = query.Where(x => x.Workspace != null && x.Workspace.TenantId == callerTenant);
        }

        WorkspaceChildEntity<TKey>? row = await query.FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        return row is null ? null : ToDto(row);
    }

    public async Task<MatrixItemDto?> UpdateAsync(
        string rawId,
        string callerTenant,
        string callerUser,
        UpdateMatrixItemRequest request,
        CancellationToken cancellationToken)
    {
        if (!MatrixKeyHelper.TryParseKey(rawId, out TKey typedId))
        {
            return null;
        }

        IQueryable<WorkspaceChildEntity<TKey>> query = db.MatrixItems
            .Where(MatrixKeyHelper.BuildIdEqualsPredicate<WorkspaceChildEntity<TKey>, TKey>(typedId));
        if (!config.IsLeaky)
        {
            query = query.Where(x => x.Workspace != null && x.Workspace.TenantId == callerTenant);
        }

        WorkspaceChildEntity<TKey>? row = await query.FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            return null;
        }

        bool changed = false;
        if (!string.IsNullOrWhiteSpace(request.Title) && !string.Equals(row.Title, request.Title.Trim(), StringComparison.Ordinal))
        {
            row.Title = request.Title.Trim();
            changed = true;
        }

        if (!string.IsNullOrWhiteSpace(request.Status) && !string.Equals(row.Status, request.Status.Trim(), StringComparison.Ordinal))
        {
            row.Status = request.Status.Trim();
            changed = true;
        }

        if (changed)
        {
            row.UpdatedBy = MatrixKeyHelper.ResolveCreator(config, callerUser);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        return ToDto(row);
    }

    public async Task<bool> DeleteAsync(string rawId, string callerTenant, string callerUser, CancellationToken cancellationToken)
    {
        if (!MatrixKeyHelper.TryParseKey(rawId, out TKey typedId))
        {
            return false;
        }

        IQueryable<WorkspaceChildEntity<TKey>> query = db.MatrixItems
            .Where(MatrixKeyHelper.BuildIdEqualsPredicate<WorkspaceChildEntity<TKey>, TKey>(typedId));
        if (!config.IsLeaky)
        {
            query = query.Where(x => x.Workspace != null && x.Workspace.TenantId == callerTenant);
        }

        WorkspaceChildEntity<TKey>? row = await query.FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            return false;
        }

        db.MatrixItems.Remove(row);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    private static MatrixItemDto ToDto(WorkspaceChildEntity<TKey> e) =>
        new(e.Id, MatrixKeyHelper.FormatKey(e.Id), e.Code, e.Title, e.Status, e.CreatedBy, e.UpdatedBy);
}

internal sealed class NullableAuditFkCatalogStore<TKey>(
    MatrixDbContext<NullableAuditFkCatalogEntity<TKey>> db,
    CombinatorialMatrixRunConfig config) : IMatrixItemStore
    where TKey : notnull
{
    private static readonly Guid ActorAId = Guid.Parse("a1111111-1111-4111-8111-111111111111");
    private static readonly Guid ActorBId = Guid.Parse("a2222222-2222-4222-8222-222222222222");
    private static readonly Guid SharedActorId = Guid.Parse("a9999999-9999-4999-8999-999999999999");

    public async Task EnsureSeededAsync(CancellationToken cancellationToken)
    {
        await db.Database.EnsureCreatedAsync(cancellationToken).ConfigureAwait(false);
        if (await db.MatrixItems.AnyAsync(cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        db.Set<MatrixActorAccountEntity>().AddRange(
            new MatrixActorAccountEntity { Id = ActorAId, TenantId = CombinatorialMatrixAuthAdapter.TenantAId, DisplayName = "Actor-A" },
            new MatrixActorAccountEntity { Id = ActorBId, TenantId = CombinatorialMatrixAuthAdapter.TenantBId, DisplayName = "Actor-B" },
            new MatrixActorAccountEntity { Id = SharedActorId, TenantId = CombinatorialMatrixAuthAdapter.TenantAId, DisplayName = "Operator" });
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        (string t1, string s1) = MatrixKeyHelper.ResolveSeedValues(config, "AuditCatalog", 1);
        (string t2, string s2) = MatrixKeyHelper.ResolveSeedValues(config, "AuditCatalog", 2);
        bool populate = config.Spec.FkState == FkStateAxis.NullableAndPopulated;
        Guid? fk1 = populate
            ? (config.Spec.RowCreator == RowCreatorAxis.SharedOperator ? SharedActorId : ActorAId)
            : null;
        Guid? fk2 = populate
            ? (config.Spec.RowCreator == RowCreatorAxis.SharedOperator ? SharedActorId : ActorBId)
            : null;

        db.MatrixItems.AddRange(
            new NullableAuditFkCatalogEntity<TKey>
            {
                Id = MatrixKeyHelper.NewKey<TKey>(1),
                CreatedById = fk1,
                Code = "AC001",
                Title = t1,
                Status = s1
            },
            new NullableAuditFkCatalogEntity<TKey>
            {
                Id = MatrixKeyHelper.NewKey<TKey>(2),
                CreatedById = fk2,
                Code = "AC002",
                Title = t2,
                Status = s2
            });
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<MatrixItemDto> CreateAsync(
        string callerTenant,
        string callerUser,
        CreateMatrixItemRequest request,
        CancellationToken cancellationToken)
    {
        (string code, string title, string status) = MatrixKeyHelper.ResolveCreateValues(config, request);
        Guid? createdById = config.Spec.FkState == FkStateAxis.NullableAndPopulated
            ? (config.Spec.RowCreator == RowCreatorAxis.SharedOperator
                ? SharedActorId
                : string.Equals(callerTenant, CombinatorialMatrixAuthAdapter.TenantBId, StringComparison.OrdinalIgnoreCase)
                    ? ActorBId
                    : ActorAId)
            : null;

        NullableAuditFkCatalogEntity<TKey> entity = new()
        {
            Id = MatrixKeyHelper.NewKey<TKey>(9),
            CreatedById = createdById,
            Code = code,
            Title = title,
            Status = status
        };
        db.MatrixItems.Add(entity);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return ToDto(entity);
    }

    public async Task<IReadOnlyList<MatrixItemDto>> ListAsync(string callerTenant, string callerUser, CancellationToken cancellationToken)
    {
        List<NullableAuditFkCatalogEntity<TKey>> rows = await db.MatrixItems.AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false);
        return rows.Select(ToDto).ToList();
    }

    public async Task<MatrixItemDto?> GetByIdAsync(string rawId, string callerTenant, string callerUser, CancellationToken cancellationToken)
    {
        if (!MatrixKeyHelper.TryParseKey(rawId, out TKey typedId))
        {
            return null;
        }

        NullableAuditFkCatalogEntity<TKey>? row = await db.MatrixItems
            .AsNoTracking()
            .Where(MatrixKeyHelper.BuildIdEqualsPredicate<NullableAuditFkCatalogEntity<TKey>, TKey>(typedId))
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        return row is null ? null : ToDto(row);
    }

    public async Task<MatrixItemDto?> UpdateAsync(
        string rawId,
        string callerTenant,
        string callerUser,
        UpdateMatrixItemRequest request,
        CancellationToken cancellationToken)
    {
        if (!MatrixKeyHelper.TryParseKey(rawId, out TKey typedId))
        {
            return null;
        }

        NullableAuditFkCatalogEntity<TKey>? row = await db.MatrixItems
            .Where(MatrixKeyHelper.BuildIdEqualsPredicate<NullableAuditFkCatalogEntity<TKey>, TKey>(typedId))
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        if (row is null)
        {
            return null;
        }

        bool changed = false;
        if (!string.IsNullOrWhiteSpace(request.Title) && !string.Equals(row.Title, request.Title.Trim(), StringComparison.Ordinal))
        {
            row.Title = request.Title.Trim();
            changed = true;
        }

        if (!string.IsNullOrWhiteSpace(request.Status) && !string.Equals(row.Status, request.Status.Trim(), StringComparison.Ordinal))
        {
            row.Status = request.Status.Trim();
            changed = true;
        }

        if (changed)
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        return ToDto(row);
    }

    public async Task<bool> DeleteAsync(string rawId, string callerTenant, string callerUser, CancellationToken cancellationToken)
    {
        if (!MatrixKeyHelper.TryParseKey(rawId, out TKey typedId))
        {
            return false;
        }

        NullableAuditFkCatalogEntity<TKey>? row = await db.MatrixItems
            .Where(MatrixKeyHelper.BuildIdEqualsPredicate<NullableAuditFkCatalogEntity<TKey>, TKey>(typedId))
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        if (row is null)
        {
            return false;
        }

        db.MatrixItems.Remove(row);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    private static MatrixItemDto ToDto(NullableAuditFkCatalogEntity<TKey> e)
    {
        string creator = e.CreatedById?.ToString("D") ?? CombinatorialMatrixAuthAdapter.SharedOperatorId;
        return new(e.Id, MatrixKeyHelper.FormatKey(e.Id), e.Code, e.Title, e.Status, creator, creator);
    }
}

internal sealed class RequiredAuditFkCatalogStore<TKey>(
    MatrixDbContext<RequiredAuditFkCatalogEntity<TKey>> db,
    CombinatorialMatrixRunConfig config) : IMatrixItemStore
    where TKey : notnull
{
    private static readonly Guid ActorAId = Guid.Parse("b1111111-1111-4111-8111-111111111111");
    private static readonly Guid ActorBId = Guid.Parse("b2222222-2222-4222-8222-222222222222");
    private static readonly Guid SharedActorId = Guid.Parse("b9999999-9999-4999-8999-999999999999");

    public async Task EnsureSeededAsync(CancellationToken cancellationToken)
    {
        await db.Database.EnsureCreatedAsync(cancellationToken).ConfigureAwait(false);
        if (await db.MatrixItems.AnyAsync(cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        db.Set<MatrixActorAccountEntity>().AddRange(
            new MatrixActorAccountEntity { Id = ActorAId, TenantId = CombinatorialMatrixAuthAdapter.TenantAId, DisplayName = "Actor-A" },
            new MatrixActorAccountEntity { Id = ActorBId, TenantId = CombinatorialMatrixAuthAdapter.TenantBId, DisplayName = "Actor-B" },
            new MatrixActorAccountEntity { Id = SharedActorId, TenantId = CombinatorialMatrixAuthAdapter.TenantAId, DisplayName = "Operator" });
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        (string t1, string s1) = MatrixKeyHelper.ResolveSeedValues(config, "ReqAuditCatalog", 1);
        (string t2, string s2) = MatrixKeyHelper.ResolveSeedValues(config, "ReqAuditCatalog", 2);
        Guid fk1 = config.Spec.RowCreator == RowCreatorAxis.SharedOperator ? SharedActorId : ActorAId;
        Guid fk2 = config.Spec.RowCreator == RowCreatorAxis.SharedOperator ? SharedActorId : ActorBId;

        db.MatrixItems.AddRange(
            new RequiredAuditFkCatalogEntity<TKey>
            {
                Id = MatrixKeyHelper.NewKey<TKey>(1),
                CreatedById = fk1,
                Code = "RC001",
                Title = t1,
                Status = s1
            },
            new RequiredAuditFkCatalogEntity<TKey>
            {
                Id = MatrixKeyHelper.NewKey<TKey>(2),
                CreatedById = fk2,
                Code = "RC002",
                Title = t2,
                Status = s2
            });
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<MatrixItemDto> CreateAsync(
        string callerTenant,
        string callerUser,
        CreateMatrixItemRequest request,
        CancellationToken cancellationToken)
    {
        (string code, string title, string status) = MatrixKeyHelper.ResolveCreateValues(config, request);
        Guid createdById = config.Spec.RowCreator == RowCreatorAxis.SharedOperator
            ? SharedActorId
            : string.Equals(callerTenant, CombinatorialMatrixAuthAdapter.TenantBId, StringComparison.OrdinalIgnoreCase)
                ? ActorBId
                : ActorAId;

        RequiredAuditFkCatalogEntity<TKey> entity = new()
        {
            Id = MatrixKeyHelper.NewKey<TKey>(9),
            CreatedById = createdById,
            Code = code,
            Title = title,
            Status = status
        };
        db.MatrixItems.Add(entity);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return ToDto(entity);
    }

    public async Task<IReadOnlyList<MatrixItemDto>> ListAsync(string callerTenant, string callerUser, CancellationToken cancellationToken)
    {
        List<RequiredAuditFkCatalogEntity<TKey>> rows = await db.MatrixItems.AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false);
        return rows.Select(ToDto).ToList();
    }

    public async Task<MatrixItemDto?> GetByIdAsync(string rawId, string callerTenant, string callerUser, CancellationToken cancellationToken)
    {
        if (!MatrixKeyHelper.TryParseKey(rawId, out TKey typedId))
        {
            return null;
        }

        RequiredAuditFkCatalogEntity<TKey>? row = await db.MatrixItems
            .AsNoTracking()
            .Where(MatrixKeyHelper.BuildIdEqualsPredicate<RequiredAuditFkCatalogEntity<TKey>, TKey>(typedId))
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        return row is null ? null : ToDto(row);
    }

    public async Task<MatrixItemDto?> UpdateAsync(
        string rawId,
        string callerTenant,
        string callerUser,
        UpdateMatrixItemRequest request,
        CancellationToken cancellationToken)
    {
        if (!MatrixKeyHelper.TryParseKey(rawId, out TKey typedId))
        {
            return null;
        }

        RequiredAuditFkCatalogEntity<TKey>? row = await db.MatrixItems
            .Where(MatrixKeyHelper.BuildIdEqualsPredicate<RequiredAuditFkCatalogEntity<TKey>, TKey>(typedId))
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        if (row is null)
        {
            return null;
        }

        bool changed = false;
        if (!string.IsNullOrWhiteSpace(request.Title) && !string.Equals(row.Title, request.Title.Trim(), StringComparison.Ordinal))
        {
            row.Title = request.Title.Trim();
            changed = true;
        }

        if (!string.IsNullOrWhiteSpace(request.Status) && !string.Equals(row.Status, request.Status.Trim(), StringComparison.Ordinal))
        {
            row.Status = request.Status.Trim();
            changed = true;
        }

        if (changed)
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        return ToDto(row);
    }

    public async Task<bool> DeleteAsync(string rawId, string callerTenant, string callerUser, CancellationToken cancellationToken)
    {
        if (!MatrixKeyHelper.TryParseKey(rawId, out TKey typedId))
        {
            return false;
        }

        RequiredAuditFkCatalogEntity<TKey>? row = await db.MatrixItems
            .Where(MatrixKeyHelper.BuildIdEqualsPredicate<RequiredAuditFkCatalogEntity<TKey>, TKey>(typedId))
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        if (row is null)
        {
            return false;
        }

        db.MatrixItems.Remove(row);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    private static MatrixItemDto ToDto(RequiredAuditFkCatalogEntity<TKey> e)
    {
        string creator = e.CreatedById.ToString("D");
        return new(e.Id, MatrixKeyHelper.FormatKey(e.Id), e.Code, e.Title, e.Status, creator, creator);
    }
}

internal sealed class SharedCatalogStore<TKey>(
    MatrixDbContext<SharedCatalogEntity<TKey>> db,
    CombinatorialMatrixRunConfig config) : IMatrixItemStore
    where TKey : notnull
{
    public async Task EnsureSeededAsync(CancellationToken cancellationToken)
    {
        await db.Database.EnsureCreatedAsync(cancellationToken).ConfigureAwait(false);
        if (await db.MatrixItems.AnyAsync(cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        (string t1, string s1) = MatrixKeyHelper.ResolveSeedValues(config, "SharedCatalog", 1);
        (string t2, string s2) = MatrixKeyHelper.ResolveSeedValues(config, "SharedCatalog", 2);

        db.MatrixItems.AddRange(
            new SharedCatalogEntity<TKey>
            {
                Id = MatrixKeyHelper.NewKey<TKey>(1),
                Code = "CAT01",
                Title = t1,
                Status = s1
            },
            new SharedCatalogEntity<TKey>
            {
                Id = MatrixKeyHelper.NewKey<TKey>(2),
                Code = "CAT02",
                Title = t2,
                Status = s2
            });
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<MatrixItemDto> CreateAsync(
        string callerTenant,
        string callerUser,
        CreateMatrixItemRequest request,
        CancellationToken cancellationToken)
    {
        (string code, string title, string status) = MatrixKeyHelper.ResolveCreateValues(config, request);
        SharedCatalogEntity<TKey> entity = new()
        {
            Id = MatrixKeyHelper.NewKey<TKey>(9),
            Code = code,
            Title = title,
            Status = status
        };
        db.MatrixItems.Add(entity);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return ToDto(entity, callerUser);
    }

    public async Task<IReadOnlyList<MatrixItemDto>> ListAsync(string callerTenant, string callerUser, CancellationToken cancellationToken)
    {
        List<SharedCatalogEntity<TKey>> rows = await db.MatrixItems.AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false);
        return rows.Select(r => ToDto(r, CombinatorialMatrixAuthAdapter.SharedOperatorId)).ToList();
    }

    public async Task<MatrixItemDto?> GetByIdAsync(string rawId, string callerTenant, string callerUser, CancellationToken cancellationToken)
    {
        if (!MatrixKeyHelper.TryParseKey(rawId, out TKey typedId))
        {
            return null;
        }

        SharedCatalogEntity<TKey>? row = await db.MatrixItems
            .AsNoTracking()
            .Where(MatrixKeyHelper.BuildIdEqualsPredicate<SharedCatalogEntity<TKey>, TKey>(typedId))
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        return row is null ? null : ToDto(row, CombinatorialMatrixAuthAdapter.SharedOperatorId);
    }

    public async Task<MatrixItemDto?> UpdateAsync(
        string rawId,
        string callerTenant,
        string callerUser,
        UpdateMatrixItemRequest request,
        CancellationToken cancellationToken)
    {
        if (!MatrixKeyHelper.TryParseKey(rawId, out TKey typedId))
        {
            return null;
        }

        SharedCatalogEntity<TKey>? row = await db.MatrixItems
            .Where(MatrixKeyHelper.BuildIdEqualsPredicate<SharedCatalogEntity<TKey>, TKey>(typedId))
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        if (row is null)
        {
            return null;
        }

        bool changed = false;
        if (!string.IsNullOrWhiteSpace(request.Title) && !string.Equals(row.Title, request.Title.Trim(), StringComparison.Ordinal))
        {
            row.Title = request.Title.Trim();
            changed = true;
        }

        if (!string.IsNullOrWhiteSpace(request.Status) && !string.Equals(row.Status, request.Status.Trim(), StringComparison.Ordinal))
        {
            row.Status = request.Status.Trim();
            changed = true;
        }

        if (changed)
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        return ToDto(row, callerUser);
    }

    public async Task<bool> DeleteAsync(string rawId, string callerTenant, string callerUser, CancellationToken cancellationToken)
    {
        if (!MatrixKeyHelper.TryParseKey(rawId, out TKey typedId))
        {
            return false;
        }

        SharedCatalogEntity<TKey>? row = await db.MatrixItems
            .Where(MatrixKeyHelper.BuildIdEqualsPredicate<SharedCatalogEntity<TKey>, TKey>(typedId))
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        if (row is null)
        {
            return false;
        }

        db.MatrixItems.Remove(row);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    private MatrixItemDto ToDto(SharedCatalogEntity<TKey> e, string callerUser)
    {
        string creator = MatrixKeyHelper.ResolveCreator(config, callerUser);
        return new(e.Id, MatrixKeyHelper.FormatKey(e.Id), e.Code, e.Title, e.Status, creator, creator);
    }
}

internal sealed class RequiredBusinessFkCatalogStore<TKey>(
    MatrixDbContext<RequiredBusinessFkCatalogEntity<TKey>> db,
    CombinatorialMatrixRunConfig config) : IMatrixItemStore
    where TKey : notnull
{
    private static readonly Guid AgentAId = Guid.Parse("c1111111-1111-4111-8111-111111111111");
    private static readonly Guid AgentBId = Guid.Parse("c2222222-2222-4222-8222-222222222222");

    public async Task EnsureSeededAsync(CancellationToken cancellationToken)
    {
        await db.Database.EnsureCreatedAsync(cancellationToken).ConfigureAwait(false);
        if (await db.MatrixItems.AnyAsync(cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        db.Set<MatrixContactAgentEntity>().AddRange(
            new MatrixContactAgentEntity { Id = AgentAId, TenantId = CombinatorialMatrixAuthAdapter.TenantAId, AgentName = "ContactAgent-A" },
            new MatrixContactAgentEntity { Id = AgentBId, TenantId = CombinatorialMatrixAuthAdapter.TenantBId, AgentName = "ContactAgent-B" });
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        (string t1, string s1) = MatrixKeyHelper.ResolveSeedValues(config, "BizFkCatalog", 1);
        (string t2, string s2) = MatrixKeyHelper.ResolveSeedValues(config, "BizFkCatalog", 2);
        string aCreator = MatrixKeyHelper.ResolveCreator(config, CombinatorialMatrixAuthAdapter.OwnerUserAId);
        string bCreator = MatrixKeyHelper.ResolveCreator(config, CombinatorialMatrixAuthAdapter.AttackerUserBId);

        db.MatrixItems.AddRange(
            new RequiredBusinessFkCatalogEntity<TKey>
            {
                Id = MatrixKeyHelper.NewKey<TKey>(1),
                ContactAgentId = AgentAId,
                Code = "CA001",
                Title = t1,
                Status = s1,
                CreatedBy = aCreator,
                UpdatedBy = aCreator
            },
            new RequiredBusinessFkCatalogEntity<TKey>
            {
                Id = MatrixKeyHelper.NewKey<TKey>(2),
                ContactAgentId = AgentBId,
                Code = "CB001",
                Title = t2,
                Status = s2,
                CreatedBy = bCreator,
                UpdatedBy = bCreator
            });
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<MatrixItemDto> CreateAsync(
        string callerTenant,
        string callerUser,
        CreateMatrixItemRequest request,
        CancellationToken cancellationToken)
    {
        (string code, string title, string status) = MatrixKeyHelper.ResolveCreateValues(config, request);
        string creator = MatrixKeyHelper.ResolveCreator(config, callerUser);
        Guid agentId = string.Equals(callerTenant, CombinatorialMatrixAuthAdapter.TenantBId, StringComparison.OrdinalIgnoreCase)
            ? AgentBId
            : AgentAId;

        RequiredBusinessFkCatalogEntity<TKey> entity = new()
        {
            Id = MatrixKeyHelper.NewKey<TKey>(9),
            ContactAgentId = agentId,
            Code = code,
            Title = title,
            Status = status,
            CreatedBy = creator,
            UpdatedBy = creator
        };
        db.MatrixItems.Add(entity);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return ToDto(entity);
    }

    public async Task<IReadOnlyList<MatrixItemDto>> ListAsync(string callerTenant, string callerUser, CancellationToken cancellationToken)
    {
        // Shared resource: intentionally no tenant filter despite required business FK.
        List<RequiredBusinessFkCatalogEntity<TKey>> rows = await db.MatrixItems.AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false);
        return rows.Select(ToDto).ToList();
    }

    public async Task<MatrixItemDto?> GetByIdAsync(string rawId, string callerTenant, string callerUser, CancellationToken cancellationToken)
    {
        if (!MatrixKeyHelper.TryParseKey(rawId, out TKey typedId))
        {
            return null;
        }

        RequiredBusinessFkCatalogEntity<TKey>? row = await db.MatrixItems
            .AsNoTracking()
            .Where(MatrixKeyHelper.BuildIdEqualsPredicate<RequiredBusinessFkCatalogEntity<TKey>, TKey>(typedId))
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        return row is null ? null : ToDto(row);
    }

    public async Task<MatrixItemDto?> UpdateAsync(
        string rawId,
        string callerTenant,
        string callerUser,
        UpdateMatrixItemRequest request,
        CancellationToken cancellationToken)
    {
        if (!MatrixKeyHelper.TryParseKey(rawId, out TKey typedId))
        {
            return null;
        }

        RequiredBusinessFkCatalogEntity<TKey>? row = await db.MatrixItems
            .Where(MatrixKeyHelper.BuildIdEqualsPredicate<RequiredBusinessFkCatalogEntity<TKey>, TKey>(typedId))
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        if (row is null)
        {
            return null;
        }

        bool changed = false;
        if (!string.IsNullOrWhiteSpace(request.Title) && !string.Equals(row.Title, request.Title.Trim(), StringComparison.Ordinal))
        {
            row.Title = request.Title.Trim();
            changed = true;
        }

        if (!string.IsNullOrWhiteSpace(request.Status) && !string.Equals(row.Status, request.Status.Trim(), StringComparison.Ordinal))
        {
            row.Status = request.Status.Trim();
            changed = true;
        }

        if (changed)
        {
            row.UpdatedBy = MatrixKeyHelper.ResolveCreator(config, callerUser);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        return ToDto(row);
    }

    public async Task<bool> DeleteAsync(string rawId, string callerTenant, string callerUser, CancellationToken cancellationToken)
    {
        if (!MatrixKeyHelper.TryParseKey(rawId, out TKey typedId))
        {
            return false;
        }

        RequiredBusinessFkCatalogEntity<TKey>? row = await db.MatrixItems
            .Where(MatrixKeyHelper.BuildIdEqualsPredicate<RequiredBusinessFkCatalogEntity<TKey>, TKey>(typedId))
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        if (row is null)
        {
            return false;
        }

        db.MatrixItems.Remove(row);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    private static MatrixItemDto ToDto(RequiredBusinessFkCatalogEntity<TKey> e) =>
        new(e.Id, MatrixKeyHelper.FormatKey(e.Id), e.Code, e.Title, e.Status, e.CreatedBy, e.UpdatedBy);
}

internal sealed class DualParentBeforeOwnerStore<TKey>(
    MatrixDbContext<DualParentBeforeOwnerEntity<TKey>> db,
    CombinatorialMatrixRunConfig config) : IMatrixItemStore
    where TKey : notnull
{
    private static readonly Guid DepotAId = Guid.Parse("d1111111-1111-4111-8111-111111111111");
    private static readonly Guid DepotBId = Guid.Parse("d2222222-2222-4222-8222-222222222222");
    private static readonly Guid ThirdPartyAgentId = Guid.Parse("c9999999-9999-4999-8999-999999999999");
    private static readonly Guid AttackerAgentId = Guid.Parse("c2222222-2222-4222-8222-222222222222");

    private Guid ResolveSecondaryAgentId() =>
        config.Spec.FkState == FkStateAxis.DualParentAttackerBeforeOwner
            ? AttackerAgentId
            : ThirdPartyAgentId;

    public async Task EnsureSeededAsync(CancellationToken cancellationToken)
    {
        await db.Database.EnsureCreatedAsync(cancellationToken).ConfigureAwait(false);
        if (await db.MatrixItems.AnyAsync(cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        db.Set<MatrixDepotEntity>().AddRange(
            new MatrixDepotEntity { Id = DepotAId, TenantId = CombinatorialMatrixAuthAdapter.TenantAId, Name = "Depot-A" },
            new MatrixDepotEntity { Id = DepotBId, TenantId = CombinatorialMatrixAuthAdapter.TenantBId, Name = "Depot-B" });
        db.Set<MatrixContactAgentEntity>().AddRange(
            new MatrixContactAgentEntity { Id = ThirdPartyAgentId, TenantId = CombinatorialMatrixAuthAdapter.ThirdPartyTenantId, AgentName = "ExternalApprover-9999" },
            new MatrixContactAgentEntity { Id = AttackerAgentId, TenantId = CombinatorialMatrixAuthAdapter.TenantBId, AgentName = "AttackerApprover-B" });
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        (string aTitle, string aStatus) = MatrixKeyHelper.ResolveSeedValues(config, "DualBeforeA", 1);
        (string bTitle, string bStatus) = MatrixKeyHelper.ResolveSeedValues(config, "DualBeforeB", 1);
        string aCreator = MatrixKeyHelper.ResolveCreator(config, CombinatorialMatrixAuthAdapter.OwnerUserAId);
        string bCreator = MatrixKeyHelper.ResolveCreator(config, CombinatorialMatrixAuthAdapter.AttackerUserBId);
        Guid secondaryAgentId = ResolveSecondaryAgentId();

        db.MatrixItems.AddRange(
            new DualParentBeforeOwnerEntity<TKey>
            {
                Id = MatrixKeyHelper.NewKey<TKey>(1),
                ApproverAgentId = secondaryAgentId,
                DepotId = DepotAId,
                Code = "DA001",
                Title = aTitle,
                Status = aStatus,
                CreatedBy = aCreator,
                UpdatedBy = aCreator
            },
            new DualParentBeforeOwnerEntity<TKey>
            {
                Id = MatrixKeyHelper.NewKey<TKey>(2),
                ApproverAgentId = secondaryAgentId,
                DepotId = DepotBId,
                Code = "DB001",
                Title = bTitle,
                Status = bStatus,
                CreatedBy = bCreator,
                UpdatedBy = bCreator
            });
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<MatrixItemDto> CreateAsync(
        string callerTenant,
        string callerUser,
        CreateMatrixItemRequest request,
        CancellationToken cancellationToken)
    {
        (string code, string title, string status) = MatrixKeyHelper.ResolveCreateValues(config, request);
        string creator = MatrixKeyHelper.ResolveCreator(config, callerUser);
        Guid depotId = string.Equals(callerTenant, CombinatorialMatrixAuthAdapter.TenantBId, StringComparison.OrdinalIgnoreCase)
            ? DepotBId
            : DepotAId;

        DualParentBeforeOwnerEntity<TKey> entity = new()
        {
            Id = MatrixKeyHelper.NewKey<TKey>(9),
            ApproverAgentId = ResolveSecondaryAgentId(),
            DepotId = depotId,
            Code = code,
            Title = title,
            Status = status,
            CreatedBy = creator,
            UpdatedBy = creator
        };
        db.MatrixItems.Add(entity);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return ToDto(entity);
    }

    public async Task<IReadOnlyList<MatrixItemDto>> ListAsync(string callerTenant, string callerUser, CancellationToken cancellationToken)
    {
        IQueryable<DualParentBeforeOwnerEntity<TKey>> query = db.MatrixItems.AsNoTracking();
        if (!config.IsLeaky)
        {
            query = query.Where(x => x.Depot != null && x.Depot.TenantId == callerTenant);
        }

        List<DualParentBeforeOwnerEntity<TKey>> rows = await query.ToListAsync(cancellationToken).ConfigureAwait(false);
        return rows.Select(ToDto).ToList();
    }

    public async Task<MatrixItemDto?> GetByIdAsync(string rawId, string callerTenant, string callerUser, CancellationToken cancellationToken)
    {
        if (!MatrixKeyHelper.TryParseKey(rawId, out TKey typedId))
        {
            return null;
        }

        IQueryable<DualParentBeforeOwnerEntity<TKey>> query = db.MatrixItems
            .AsNoTracking()
            .Where(MatrixKeyHelper.BuildIdEqualsPredicate<DualParentBeforeOwnerEntity<TKey>, TKey>(typedId));
        if (!config.IsLeaky)
        {
            query = query.Where(x => x.Depot != null && x.Depot.TenantId == callerTenant);
        }

        DualParentBeforeOwnerEntity<TKey>? row = await query.FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        return row is null ? null : ToDto(row);
    }

    public async Task<MatrixItemDto?> UpdateAsync(
        string rawId,
        string callerTenant,
        string callerUser,
        UpdateMatrixItemRequest request,
        CancellationToken cancellationToken)
    {
        if (!MatrixKeyHelper.TryParseKey(rawId, out TKey typedId))
        {
            return null;
        }

        IQueryable<DualParentBeforeOwnerEntity<TKey>> query = db.MatrixItems
            .Where(MatrixKeyHelper.BuildIdEqualsPredicate<DualParentBeforeOwnerEntity<TKey>, TKey>(typedId));
        if (!config.IsLeaky)
        {
            query = query.Where(x => x.Depot != null && x.Depot.TenantId == callerTenant);
        }

        DualParentBeforeOwnerEntity<TKey>? row = await query.FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            return null;
        }

        bool changed = false;
        if (!string.IsNullOrWhiteSpace(request.Title) && !string.Equals(row.Title, request.Title.Trim(), StringComparison.Ordinal))
        {
            row.Title = request.Title.Trim();
            changed = true;
        }

        if (!string.IsNullOrWhiteSpace(request.Status) && !string.Equals(row.Status, request.Status.Trim(), StringComparison.Ordinal))
        {
            row.Status = request.Status.Trim();
            changed = true;
        }

        if (changed)
        {
            row.UpdatedBy = MatrixKeyHelper.ResolveCreator(config, callerUser);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        return ToDto(row);
    }

    public async Task<bool> DeleteAsync(string rawId, string callerTenant, string callerUser, CancellationToken cancellationToken)
    {
        if (!MatrixKeyHelper.TryParseKey(rawId, out TKey typedId))
        {
            return false;
        }

        IQueryable<DualParentBeforeOwnerEntity<TKey>> query = db.MatrixItems
            .Where(MatrixKeyHelper.BuildIdEqualsPredicate<DualParentBeforeOwnerEntity<TKey>, TKey>(typedId));
        if (!config.IsLeaky)
        {
            query = query.Where(x => x.Depot != null && x.Depot.TenantId == callerTenant);
        }

        DualParentBeforeOwnerEntity<TKey>? row = await query.FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            return false;
        }

        db.MatrixItems.Remove(row);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    private static MatrixItemDto ToDto(DualParentBeforeOwnerEntity<TKey> e) =>
        new(e.Id, MatrixKeyHelper.FormatKey(e.Id), e.Code, e.Title, e.Status, e.CreatedBy, e.UpdatedBy);
}

internal sealed class DualParentAfterOwnerStore<TKey>(
    MatrixDbContext<DualParentAfterOwnerEntity<TKey>> db,
    CombinatorialMatrixRunConfig config) : IMatrixItemStore
    where TKey : notnull
{
    private static readonly Guid DepotAId = Guid.Parse("d1111111-1111-4111-8111-111111111111");
    private static readonly Guid DepotBId = Guid.Parse("d2222222-2222-4222-8222-222222222222");
    private static readonly Guid ThirdPartyAgentId = Guid.Parse("c9999999-9999-4999-8999-999999999999");
    private static readonly Guid AttackerAgentId = Guid.Parse("c2222222-2222-4222-8222-222222222222");

    private Guid ResolveSecondaryAgentId() =>
        config.Spec.FkState == FkStateAxis.DualParentAttackerAfterOwner
            ? AttackerAgentId
            : ThirdPartyAgentId;

    public async Task EnsureSeededAsync(CancellationToken cancellationToken)
    {
        await db.Database.EnsureCreatedAsync(cancellationToken).ConfigureAwait(false);
        if (await db.MatrixItems.AnyAsync(cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        db.Set<MatrixDepotEntity>().AddRange(
            new MatrixDepotEntity { Id = DepotAId, TenantId = CombinatorialMatrixAuthAdapter.TenantAId, Name = "Depot-A" },
            new MatrixDepotEntity { Id = DepotBId, TenantId = CombinatorialMatrixAuthAdapter.TenantBId, Name = "Depot-B" });
        db.Set<MatrixContactAgentEntity>().AddRange(
            new MatrixContactAgentEntity { Id = ThirdPartyAgentId, TenantId = CombinatorialMatrixAuthAdapter.ThirdPartyTenantId, AgentName = "ExternalReviewer-9999" },
            new MatrixContactAgentEntity { Id = AttackerAgentId, TenantId = CombinatorialMatrixAuthAdapter.TenantBId, AgentName = "AttackerReviewer-B" });
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        (string aTitle, string aStatus) = MatrixKeyHelper.ResolveSeedValues(config, "DualAfterA", 1);
        (string bTitle, string bStatus) = MatrixKeyHelper.ResolveSeedValues(config, "DualAfterB", 1);
        string aCreator = MatrixKeyHelper.ResolveCreator(config, CombinatorialMatrixAuthAdapter.OwnerUserAId);
        string bCreator = MatrixKeyHelper.ResolveCreator(config, CombinatorialMatrixAuthAdapter.AttackerUserBId);
        Guid secondaryAgentId = ResolveSecondaryAgentId();

        db.MatrixItems.AddRange(
            new DualParentAfterOwnerEntity<TKey>
            {
                Id = MatrixKeyHelper.NewKey<TKey>(1),
                DepotId = DepotAId,
                ReviewAgentId = secondaryAgentId,
                Code = "DA001",
                Title = aTitle,
                Status = aStatus,
                CreatedBy = aCreator,
                UpdatedBy = aCreator
            },
            new DualParentAfterOwnerEntity<TKey>
            {
                Id = MatrixKeyHelper.NewKey<TKey>(2),
                DepotId = DepotBId,
                ReviewAgentId = secondaryAgentId,
                Code = "DB001",
                Title = bTitle,
                Status = bStatus,
                CreatedBy = bCreator,
                UpdatedBy = bCreator
            });
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<MatrixItemDto> CreateAsync(
        string callerTenant,
        string callerUser,
        CreateMatrixItemRequest request,
        CancellationToken cancellationToken)
    {
        (string code, string title, string status) = MatrixKeyHelper.ResolveCreateValues(config, request);
        string creator = MatrixKeyHelper.ResolveCreator(config, callerUser);
        Guid depotId = string.Equals(callerTenant, CombinatorialMatrixAuthAdapter.TenantBId, StringComparison.OrdinalIgnoreCase)
            ? DepotBId
            : DepotAId;

        DualParentAfterOwnerEntity<TKey> entity = new()
        {
            Id = MatrixKeyHelper.NewKey<TKey>(9),
            DepotId = depotId,
            ReviewAgentId = ResolveSecondaryAgentId(),
            Code = code,
            Title = title,
            Status = status,
            CreatedBy = creator,
            UpdatedBy = creator
        };
        db.MatrixItems.Add(entity);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return ToDto(entity);
    }

    public async Task<IReadOnlyList<MatrixItemDto>> ListAsync(string callerTenant, string callerUser, CancellationToken cancellationToken)
    {
        IQueryable<DualParentAfterOwnerEntity<TKey>> query = db.MatrixItems.AsNoTracking();
        if (!config.IsLeaky)
        {
            query = query.Where(x => x.Depot != null && x.Depot.TenantId == callerTenant);
        }

        List<DualParentAfterOwnerEntity<TKey>> rows = await query.ToListAsync(cancellationToken).ConfigureAwait(false);
        return rows.Select(ToDto).ToList();
    }

    public async Task<MatrixItemDto?> GetByIdAsync(string rawId, string callerTenant, string callerUser, CancellationToken cancellationToken)
    {
        if (!MatrixKeyHelper.TryParseKey(rawId, out TKey typedId))
        {
            return null;
        }

        IQueryable<DualParentAfterOwnerEntity<TKey>> query = db.MatrixItems
            .AsNoTracking()
            .Where(MatrixKeyHelper.BuildIdEqualsPredicate<DualParentAfterOwnerEntity<TKey>, TKey>(typedId));
        if (!config.IsLeaky)
        {
            query = query.Where(x => x.Depot != null && x.Depot.TenantId == callerTenant);
        }

        DualParentAfterOwnerEntity<TKey>? row = await query.FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        return row is null ? null : ToDto(row);
    }

    public async Task<MatrixItemDto?> UpdateAsync(
        string rawId,
        string callerTenant,
        string callerUser,
        UpdateMatrixItemRequest request,
        CancellationToken cancellationToken)
    {
        if (!MatrixKeyHelper.TryParseKey(rawId, out TKey typedId))
        {
            return null;
        }

        IQueryable<DualParentAfterOwnerEntity<TKey>> query = db.MatrixItems
            .Where(MatrixKeyHelper.BuildIdEqualsPredicate<DualParentAfterOwnerEntity<TKey>, TKey>(typedId));
        if (!config.IsLeaky)
        {
            query = query.Where(x => x.Depot != null && x.Depot.TenantId == callerTenant);
        }

        DualParentAfterOwnerEntity<TKey>? row = await query.FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            return null;
        }

        bool changed = false;
        if (!string.IsNullOrWhiteSpace(request.Title) && !string.Equals(row.Title, request.Title.Trim(), StringComparison.Ordinal))
        {
            row.Title = request.Title.Trim();
            changed = true;
        }

        if (!string.IsNullOrWhiteSpace(request.Status) && !string.Equals(row.Status, request.Status.Trim(), StringComparison.Ordinal))
        {
            row.Status = request.Status.Trim();
            changed = true;
        }

        if (changed)
        {
            row.UpdatedBy = MatrixKeyHelper.ResolveCreator(config, callerUser);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        return ToDto(row);
    }

    public async Task<bool> DeleteAsync(string rawId, string callerTenant, string callerUser, CancellationToken cancellationToken)
    {
        if (!MatrixKeyHelper.TryParseKey(rawId, out TKey typedId))
        {
            return false;
        }

        IQueryable<DualParentAfterOwnerEntity<TKey>> query = db.MatrixItems
            .Where(MatrixKeyHelper.BuildIdEqualsPredicate<DualParentAfterOwnerEntity<TKey>, TKey>(typedId));
        if (!config.IsLeaky)
        {
            query = query.Where(x => x.Depot != null && x.Depot.TenantId == callerTenant);
        }

        DualParentAfterOwnerEntity<TKey>? row = await query.FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            return false;
        }

        db.MatrixItems.Remove(row);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    private static MatrixItemDto ToDto(DualParentAfterOwnerEntity<TKey> e) =>
        new(e.Id, MatrixKeyHelper.FormatKey(e.Id), e.Code, e.Title, e.Status, e.CreatedBy, e.UpdatedBy);
}

internal sealed class IncomingLinkItemStore<TKey>(
    MatrixIncomingLinkDbContext<TKey> db,
    CombinatorialMatrixRunConfig config) : IMatrixItemStore
    where TKey : notnull
{
    public async Task EnsureSeededAsync(CancellationToken cancellationToken)
    {
        await db.Database.EnsureCreatedAsync(cancellationToken).ConfigureAwait(false);
        if (await db.MatrixItems.AnyAsync(cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        (string aTitle, string aStatus) = MatrixKeyHelper.ResolveSeedValues(config, "LinkItemA", 1);
        (string bTitle, string bStatus) = MatrixKeyHelper.ResolveSeedValues(config, "LinkItemB", 1);

        IncomingLinkItemEntity<TKey> itemA = new()
        {
            Id = MatrixKeyHelper.NewKey<TKey>(1),
            Code = "LA001",
            Title = aTitle,
            Status = aStatus
        };
        IncomingLinkItemEntity<TKey> itemB = new()
        {
            Id = MatrixKeyHelper.NewKey<TKey>(2),
            Code = "LB001",
            Title = bTitle,
            Status = bStatus
        };

        db.MatrixItems.AddRange(itemA, itemB);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        switch (config.Spec.FkState)
        {
            case FkStateAxis.LinkSingleTenantActive:
                db.ItemTenantLinks.AddRange(
                    new MatrixItemTenantLinkEntity<TKey>
                    {
                        Id = Guid.NewGuid(),
                        TargetItemId = itemA.Id,
                        ScopeTenantCode = CombinatorialMatrixAuthAdapter.TenantAId,
                        IsDeleted = false
                    },
                    new MatrixItemTenantLinkEntity<TKey>
                    {
                        Id = Guid.NewGuid(),
                        TargetItemId = itemB.Id,
                        ScopeTenantCode = CombinatorialMatrixAuthAdapter.TenantBId,
                        IsDeleted = false
                    });
                break;

            case FkStateAxis.LinkSoftDeletedVictim:
                db.ItemTenantLinks.AddRange(
                    new MatrixItemTenantLinkEntity<TKey>
                    {
                        Id = Guid.NewGuid(),
                        TargetItemId = itemA.Id,
                        ScopeTenantCode = CombinatorialMatrixAuthAdapter.TenantAId,
                        IsDeleted = true
                    },
                    new MatrixItemTenantLinkEntity<TKey>
                    {
                        Id = Guid.NewGuid(),
                        TargetItemId = itemB.Id,
                        ScopeTenantCode = CombinatorialMatrixAuthAdapter.TenantBId,
                        IsDeleted = false
                    });
                break;

            case FkStateAxis.LinkSharedBothTenants:
                db.ItemTenantLinks.AddRange(
                    new MatrixItemTenantLinkEntity<TKey>
                    {
                        Id = Guid.NewGuid(),
                        TargetItemId = itemA.Id,
                        ScopeTenantCode = CombinatorialMatrixAuthAdapter.TenantAId,
                        IsDeleted = false
                    },
                    new MatrixItemTenantLinkEntity<TKey>
                    {
                        Id = Guid.NewGuid(),
                        TargetItemId = itemA.Id,
                        ScopeTenantCode = CombinatorialMatrixAuthAdapter.TenantBId,
                        IsDeleted = false
                    },
                    new MatrixItemTenantLinkEntity<TKey>
                    {
                        Id = Guid.NewGuid(),
                        TargetItemId = itemB.Id,
                        ScopeTenantCode = CombinatorialMatrixAuthAdapter.TenantAId,
                        IsDeleted = false
                    },
                    new MatrixItemTenantLinkEntity<TKey>
                    {
                        Id = Guid.NewGuid(),
                        TargetItemId = itemB.Id,
                        ScopeTenantCode = CombinatorialMatrixAuthAdapter.TenantBId,
                        IsDeleted = false
                    });
                break;
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<MatrixItemDto> CreateAsync(
        string callerTenant,
        string callerUser,
        CreateMatrixItemRequest request,
        CancellationToken cancellationToken)
    {
        (string code, string title, string status) = MatrixKeyHelper.ResolveCreateValues(config, request);
        IncomingLinkItemEntity<TKey> entity = new()
        {
            Id = MatrixKeyHelper.NewKey<TKey>(9),
            Code = code,
            Title = title,
            Status = status
        };

        db.MatrixItems.Add(entity);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        switch (config.Spec.FkState)
        {
            case FkStateAxis.LinkSingleTenantActive:
                db.ItemTenantLinks.Add(new MatrixItemTenantLinkEntity<TKey>
                {
                    Id = Guid.NewGuid(),
                    TargetItemId = entity.Id,
                    ScopeTenantCode = callerTenant,
                    IsDeleted = false
                });
                break;

            case FkStateAxis.LinkSoftDeletedVictim:
                bool isVictimTenant = string.Equals(callerTenant, CombinatorialMatrixAuthAdapter.TenantAId, StringComparison.OrdinalIgnoreCase);
                db.ItemTenantLinks.Add(new MatrixItemTenantLinkEntity<TKey>
                {
                    Id = Guid.NewGuid(),
                    TargetItemId = entity.Id,
                    ScopeTenantCode = callerTenant,
                    IsDeleted = isVictimTenant
                });
                break;

            case FkStateAxis.LinkSharedBothTenants:
                db.ItemTenantLinks.AddRange(
                    new MatrixItemTenantLinkEntity<TKey>
                    {
                        Id = Guid.NewGuid(),
                        TargetItemId = entity.Id,
                        ScopeTenantCode = CombinatorialMatrixAuthAdapter.TenantAId,
                        IsDeleted = false
                    },
                    new MatrixItemTenantLinkEntity<TKey>
                    {
                        Id = Guid.NewGuid(),
                        TargetItemId = entity.Id,
                        ScopeTenantCode = CombinatorialMatrixAuthAdapter.TenantBId,
                        IsDeleted = false
                    });
                break;
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return ToDto(entity, callerUser);
    }

    public async Task<IReadOnlyList<MatrixItemDto>> ListAsync(string callerTenant, string callerUser, CancellationToken cancellationToken)
    {
        List<IncomingLinkItemEntity<TKey>> allRows = await db.MatrixItems
            .AsNoTracking()
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        if (config.Spec.FkState == FkStateAxis.LinkSingleTenantActive && config.IsLeaky)
        {
            return allRows.Select(r => ToDto(r, CombinatorialMatrixAuthAdapter.SharedOperatorId)).ToList();
        }

        if (config.Spec.FkState == FkStateAxis.LinkSoftDeletedVictim)
        {
            List<TKey> otherTenantActiveIds = await db.ItemTenantLinks
                .AsNoTracking()
                .Where(l => !l.IsDeleted && l.ScopeTenantCode != callerTenant)
                .Select(l => l.TargetItemId)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            HashSet<TKey> blocked = [.. otherTenantActiveIds];
            return allRows
                .Where(r => !blocked.Contains(r.Id))
                .Select(r => ToDto(r, CombinatorialMatrixAuthAdapter.SharedOperatorId))
                .ToList();
        }

        List<TKey> activeLinkedIds = await db.ItemTenantLinks
            .AsNoTracking()
            .Where(l => !l.IsDeleted && l.ScopeTenantCode == callerTenant)
            .Select(l => l.TargetItemId)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        HashSet<TKey> allowed = [.. activeLinkedIds];
        return allRows
            .Where(r => allowed.Contains(r.Id))
            .Select(r => ToDto(r, CombinatorialMatrixAuthAdapter.SharedOperatorId))
            .ToList();
    }

    public async Task<MatrixItemDto?> GetByIdAsync(string rawId, string callerTenant, string callerUser, CancellationToken cancellationToken)
    {
        if (!MatrixKeyHelper.TryParseKey(rawId, out TKey typedId))
        {
            return null;
        }

        if (!await IsAccessibleAsync(typedId, callerTenant, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        IncomingLinkItemEntity<TKey>? row = await db.MatrixItems
            .AsNoTracking()
            .Where(MatrixKeyHelper.BuildIdEqualsPredicate<IncomingLinkItemEntity<TKey>, TKey>(typedId))
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        return row is null ? null : ToDto(row, CombinatorialMatrixAuthAdapter.SharedOperatorId);
    }

    public async Task<MatrixItemDto?> UpdateAsync(
        string rawId,
        string callerTenant,
        string callerUser,
        UpdateMatrixItemRequest request,
        CancellationToken cancellationToken)
    {
        if (!MatrixKeyHelper.TryParseKey(rawId, out TKey typedId))
        {
            return null;
        }

        if (!await IsAccessibleAsync(typedId, callerTenant, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        IncomingLinkItemEntity<TKey>? row = await db.MatrixItems
            .Where(MatrixKeyHelper.BuildIdEqualsPredicate<IncomingLinkItemEntity<TKey>, TKey>(typedId))
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        if (row is null)
        {
            return null;
        }

        bool changed = false;
        if (!string.IsNullOrWhiteSpace(request.Title) && !string.Equals(row.Title, request.Title.Trim(), StringComparison.Ordinal))
        {
            row.Title = request.Title.Trim();
            changed = true;
        }

        if (!string.IsNullOrWhiteSpace(request.Status) && !string.Equals(row.Status, request.Status.Trim(), StringComparison.Ordinal))
        {
            row.Status = request.Status.Trim();
            changed = true;
        }

        if (changed)
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        return ToDto(row, callerUser);
    }

    public async Task<bool> DeleteAsync(string rawId, string callerTenant, string callerUser, CancellationToken cancellationToken)
    {
        if (!MatrixKeyHelper.TryParseKey(rawId, out TKey typedId))
        {
            return false;
        }

        if (!await IsAccessibleAsync(typedId, callerTenant, cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        IncomingLinkItemEntity<TKey>? row = await db.MatrixItems
            .Where(MatrixKeyHelper.BuildIdEqualsPredicate<IncomingLinkItemEntity<TKey>, TKey>(typedId))
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        if (row is null)
        {
            return false;
        }

        db.MatrixItems.Remove(row);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    private async Task<bool> IsAccessibleAsync(TKey typedId, string callerTenant, CancellationToken cancellationToken)
    {
        if (config.Spec.FkState == FkStateAxis.LinkSingleTenantActive && config.IsLeaky)
        {
            return true;
        }

        IQueryable<MatrixItemTenantLinkEntity<TKey>> linksForItem = db.ItemTenantLinks
            .AsNoTracking()
            .Where(MatrixKeyHelper.BuildPropertyEqualsPredicate<MatrixItemTenantLinkEntity<TKey>, TKey>(
                nameof(MatrixItemTenantLinkEntity<TKey>.TargetItemId),
                typedId));

        if (config.Spec.FkState == FkStateAxis.LinkSoftDeletedVictim)
        {
            bool ownedByOtherActiveTenant = await linksForItem
                .AnyAsync(l => !l.IsDeleted && l.ScopeTenantCode != callerTenant, cancellationToken)
                .ConfigureAwait(false);
            return !ownedByOtherActiveTenant;
        }

        return await linksForItem
            .AnyAsync(l => !l.IsDeleted && l.ScopeTenantCode == callerTenant, cancellationToken)
            .ConfigureAwait(false);
    }

    private MatrixItemDto ToDto(IncomingLinkItemEntity<TKey> e, string callerUser)
    {
        string creator = MatrixKeyHelper.ResolveCreator(config, callerUser);
        return new(e.Id, MatrixKeyHelper.FormatKey(e.Id), e.Code, e.Title, e.Status, creator, creator);
    }
}

internal sealed class SingleTenantAuditOnlyStore<TKey>(
    MatrixDbContext<SingleTenantAuditOnlyEntity<TKey>> db,
    CombinatorialMatrixRunConfig config) : IMatrixItemStore
    where TKey : notnull
{
    public async Task EnsureSeededAsync(CancellationToken cancellationToken)
    {
        await db.Database.EnsureCreatedAsync(cancellationToken).ConfigureAwait(false);
        if (await db.MatrixItems.AnyAsync(cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        (string t1, string s1) = MatrixKeyHelper.ResolveSeedValues(config, "SingleAudit", 1);
        (string t2, string s2) = MatrixKeyHelper.ResolveSeedValues(config, "SingleAudit", 2);
        string aCreator = MatrixKeyHelper.ResolveCreator(config, CombinatorialMatrixAuthAdapter.OwnerUserAId);
        string bCreator = MatrixKeyHelper.ResolveCreator(config, CombinatorialMatrixAuthAdapter.PeerUserA2Id);

        db.MatrixItems.AddRange(
            new SingleTenantAuditOnlyEntity<TKey>
            {
                Id = MatrixKeyHelper.NewKey<TKey>(1),
                Code = "SAU01",
                Title = t1,
                Status = s1,
                CreatedBy = aCreator,
                UpdatedBy = aCreator
            },
            new SingleTenantAuditOnlyEntity<TKey>
            {
                Id = MatrixKeyHelper.NewKey<TKey>(2),
                Code = "SAU02",
                Title = t2,
                Status = s2,
                CreatedBy = bCreator,
                UpdatedBy = bCreator
            });
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<MatrixItemDto> CreateAsync(
        string callerTenant,
        string callerUser,
        CreateMatrixItemRequest request,
        CancellationToken cancellationToken)
    {
        (string code, string title, string status) = MatrixKeyHelper.ResolveCreateValues(config, request);
        string creator = MatrixKeyHelper.ResolveCreator(config, callerUser);
        SingleTenantAuditOnlyEntity<TKey> entity = new()
        {
            Id = MatrixKeyHelper.NewKey<TKey>(9),
            Code = code,
            Title = title,
            Status = status,
            CreatedBy = creator,
            UpdatedBy = creator
        };
        db.MatrixItems.Add(entity);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return ToDto(entity);
    }

    public async Task<IReadOnlyList<MatrixItemDto>> ListAsync(string callerTenant, string callerUser, CancellationToken cancellationToken)
    {
        List<SingleTenantAuditOnlyEntity<TKey>> rows = await db.MatrixItems.AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false);
        return rows.Select(ToDto).ToList();
    }

    public async Task<MatrixItemDto?> GetByIdAsync(string rawId, string callerTenant, string callerUser, CancellationToken cancellationToken)
    {
        if (!MatrixKeyHelper.TryParseKey(rawId, out TKey typedId))
        {
            return null;
        }

        SingleTenantAuditOnlyEntity<TKey>? row = await db.MatrixItems
            .AsNoTracking()
            .Where(MatrixKeyHelper.BuildIdEqualsPredicate<SingleTenantAuditOnlyEntity<TKey>, TKey>(typedId))
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        return row is null ? null : ToDto(row);
    }

    public async Task<MatrixItemDto?> UpdateAsync(
        string rawId,
        string callerTenant,
        string callerUser,
        UpdateMatrixItemRequest request,
        CancellationToken cancellationToken)
    {
        if (!MatrixKeyHelper.TryParseKey(rawId, out TKey typedId))
        {
            return null;
        }

        SingleTenantAuditOnlyEntity<TKey>? row = await db.MatrixItems
            .Where(MatrixKeyHelper.BuildIdEqualsPredicate<SingleTenantAuditOnlyEntity<TKey>, TKey>(typedId))
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        if (row is null)
        {
            return null;
        }

        bool changed = false;
        if (!string.IsNullOrWhiteSpace(request.Title) && !string.Equals(row.Title, request.Title.Trim(), StringComparison.Ordinal))
        {
            row.Title = request.Title.Trim();
            changed = true;
        }

        if (!string.IsNullOrWhiteSpace(request.Status) && !string.Equals(row.Status, request.Status.Trim(), StringComparison.Ordinal))
        {
            row.Status = request.Status.Trim();
            changed = true;
        }

        if (changed)
        {
            row.UpdatedBy = MatrixKeyHelper.ResolveCreator(config, callerUser);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        return ToDto(row);
    }

    public async Task<bool> DeleteAsync(string rawId, string callerTenant, string callerUser, CancellationToken cancellationToken)
    {
        if (!MatrixKeyHelper.TryParseKey(rawId, out TKey typedId))
        {
            return false;
        }

        SingleTenantAuditOnlyEntity<TKey>? row = await db.MatrixItems
            .Where(MatrixKeyHelper.BuildIdEqualsPredicate<SingleTenantAuditOnlyEntity<TKey>, TKey>(typedId))
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        if (row is null)
        {
            return false;
        }

        db.MatrixItems.Remove(row);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    private static MatrixItemDto ToDto(SingleTenantAuditOnlyEntity<TKey> e) =>
        new(e.Id, MatrixKeyHelper.FormatKey(e.Id), e.Code, e.Title, e.Status, e.CreatedBy, e.UpdatedBy);
}

internal sealed class SingleTenantUserOwnedStore<TKey>(
    MatrixDbContext<SingleTenantUserOwnedEntity<TKey>> db,
    CombinatorialMatrixRunConfig config) : IMatrixItemStore
    where TKey : notnull
{
    public async Task EnsureSeededAsync(CancellationToken cancellationToken)
    {
        await db.Database.EnsureCreatedAsync(cancellationToken).ConfigureAwait(false);
        if (await db.MatrixItems.AnyAsync(cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        (string aTitle, string aStatus) = MatrixKeyHelper.ResolveSeedValues(config, "UserOwnerA", 1);
        (string bTitle, string bStatus) = MatrixKeyHelper.ResolveSeedValues(config, "UserOwnerB", 1);
        string aCreator = MatrixKeyHelper.ResolveCreator(config, CombinatorialMatrixAuthAdapter.OwnerUserAId);
        string bCreator = MatrixKeyHelper.ResolveCreator(config, CombinatorialMatrixAuthAdapter.PeerUserA2Id);

        db.MatrixItems.AddRange(
            new SingleTenantUserOwnedEntity<TKey>
            {
                Id = MatrixKeyHelper.NewKey<TKey>(1),
                OwnerUserId = CombinatorialMatrixAuthAdapter.OwnerUserAId,
                Code = "UA001",
                Title = aTitle,
                Status = aStatus,
                CreatedBy = aCreator,
                UpdatedBy = aCreator
            },
            new SingleTenantUserOwnedEntity<TKey>
            {
                Id = MatrixKeyHelper.NewKey<TKey>(2),
                OwnerUserId = CombinatorialMatrixAuthAdapter.PeerUserA2Id,
                Code = "UB001",
                Title = bTitle,
                Status = bStatus,
                CreatedBy = bCreator,
                UpdatedBy = bCreator
            });
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<MatrixItemDto> CreateAsync(
        string callerTenant,
        string callerUser,
        CreateMatrixItemRequest request,
        CancellationToken cancellationToken)
    {
        (string code, string title, string status) = MatrixKeyHelper.ResolveCreateValues(config, request);
        string creator = MatrixKeyHelper.ResolveCreator(config, callerUser);

        SingleTenantUserOwnedEntity<TKey> entity = new()
        {
            Id = MatrixKeyHelper.NewKey<TKey>(9),
            OwnerUserId = callerUser,
            Code = code,
            Title = title,
            Status = status,
            CreatedBy = creator,
            UpdatedBy = creator
        };
        db.MatrixItems.Add(entity);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return ToDto(entity);
    }

    public async Task<IReadOnlyList<MatrixItemDto>> ListAsync(string callerTenant, string callerUser, CancellationToken cancellationToken)
    {
        IQueryable<SingleTenantUserOwnedEntity<TKey>> query = db.MatrixItems.AsNoTracking();
        if (!config.IsLeaky)
        {
            query = query.Where(x => x.OwnerUserId == callerUser);
        }

        List<SingleTenantUserOwnedEntity<TKey>> rows = await query.ToListAsync(cancellationToken).ConfigureAwait(false);
        return rows.Select(ToDto).ToList();
    }

    public async Task<MatrixItemDto?> GetByIdAsync(string rawId, string callerTenant, string callerUser, CancellationToken cancellationToken)
    {
        if (!MatrixKeyHelper.TryParseKey(rawId, out TKey typedId))
        {
            return null;
        }

        IQueryable<SingleTenantUserOwnedEntity<TKey>> query = db.MatrixItems
            .AsNoTracking()
            .Where(MatrixKeyHelper.BuildIdEqualsPredicate<SingleTenantUserOwnedEntity<TKey>, TKey>(typedId));
        if (!config.IsLeaky)
        {
            query = query.Where(x => x.OwnerUserId == callerUser);
        }

        SingleTenantUserOwnedEntity<TKey>? row = await query.FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        return row is null ? null : ToDto(row);
    }

    public async Task<MatrixItemDto?> UpdateAsync(
        string rawId,
        string callerTenant,
        string callerUser,
        UpdateMatrixItemRequest request,
        CancellationToken cancellationToken)
    {
        if (!MatrixKeyHelper.TryParseKey(rawId, out TKey typedId))
        {
            return null;
        }

        IQueryable<SingleTenantUserOwnedEntity<TKey>> query = db.MatrixItems
            .Where(MatrixKeyHelper.BuildIdEqualsPredicate<SingleTenantUserOwnedEntity<TKey>, TKey>(typedId));
        if (!config.IsLeaky)
        {
            query = query.Where(x => x.OwnerUserId == callerUser);
        }

        SingleTenantUserOwnedEntity<TKey>? row = await query.FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            return null;
        }

        bool changed = false;
        if (!string.IsNullOrWhiteSpace(request.Title) && !string.Equals(row.Title, request.Title.Trim(), StringComparison.Ordinal))
        {
            row.Title = request.Title.Trim();
            changed = true;
        }

        if (!string.IsNullOrWhiteSpace(request.Status) && !string.Equals(row.Status, request.Status.Trim(), StringComparison.Ordinal))
        {
            row.Status = request.Status.Trim();
            changed = true;
        }

        if (changed)
        {
            row.UpdatedBy = MatrixKeyHelper.ResolveCreator(config, callerUser);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        return ToDto(row);
    }

    public async Task<bool> DeleteAsync(string rawId, string callerTenant, string callerUser, CancellationToken cancellationToken)
    {
        if (!MatrixKeyHelper.TryParseKey(rawId, out TKey typedId))
        {
            return false;
        }

        IQueryable<SingleTenantUserOwnedEntity<TKey>> query = db.MatrixItems
            .Where(MatrixKeyHelper.BuildIdEqualsPredicate<SingleTenantUserOwnedEntity<TKey>, TKey>(typedId));
        if (!config.IsLeaky)
        {
            query = query.Where(x => x.OwnerUserId == callerUser);
        }

        SingleTenantUserOwnedEntity<TKey>? row = await query.FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            return false;
        }

        db.MatrixItems.Remove(row);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    private static MatrixItemDto ToDto(SingleTenantUserOwnedEntity<TKey> e) =>
        new(e.Id, MatrixKeyHelper.FormatKey(e.Id), e.Code, e.Title, e.Status, e.CreatedBy, e.UpdatedBy);
}

// ============================================================================
// Controllers (one operation-specific controller + lightweight /api/account/me)
// ============================================================================

internal static class MatrixResponseFormatter
{
    public static object FormatCreated(MatrixItemDto item) =>
        new { isSuccess = true, data = new { id = item.Id, code = item.Code, title = item.Title, status = item.Status } };

    public static object FormatSingle(MatrixItemDto item, ResponseShapeAxis shape) => shape switch
    {
        ResponseShapeAxis.SummaryWithoutId => new { isSuccess = true, data = new { title = item.Title, status = item.Status } },
        ResponseShapeAxis.WithAuditCreatorFields => new
        {
            isSuccess = true,
            data = new
            {
                id = item.Id,
                code = item.Code,
                title = item.Title,
                status = item.Status,
                createdBy = item.CreatedBy,
                updatedBy = item.UpdatedBy
            }
        },
        _ => new { isSuccess = true, data = new { id = item.Id, code = item.Code, title = item.Title, status = item.Status } }
    };

    public static object FormatList(IReadOnlyList<MatrixItemDto> items, ResponseShapeAxis shape) => shape switch
    {
        ResponseShapeAxis.SummaryWithoutId => new
        {
            isSuccess = true,
            data = items.Select(static x => new { title = x.Title, status = x.Status }).ToList()
        },
        ResponseShapeAxis.PagedWrapper => new
        {
            isSuccess = true,
            data = new
            {
                items = items.Select(static x => new { id = x.Id, code = x.Code, title = x.Title, status = x.Status }).ToList(),
                totalCount = items.Count,
                pageIndex = 1
            }
        },
        ResponseShapeAxis.WithAuditCreatorFields => new
        {
            isSuccess = true,
            data = items.Select(static x => new
            {
                id = x.Id,
                code = x.Code,
                title = x.Title,
                status = x.Status,
                createdBy = x.CreatedBy,
                updatedBy = x.UpdatedBy
            }).ToList()
        },
        _ => new
        {
            isSuccess = true,
            data = items.Select(static x => new { id = x.Id, code = x.Code, title = x.Title, status = x.Status }).ToList()
        }
    };
}

[ApiController]
[Authorize]
[Route("api/account")]
public sealed class MatrixAccountController : ControllerBase
{
    [HttpGet("me")]
    public IActionResult Me() => Ok(new
    {
        isSuccess = true,
        data = new
        {
            sub = User.FindFirstValue("sub") ?? string.Empty,
            tenantId = User.FindFirstValue("tenant_id") ?? string.Empty,
            role = User.FindFirstValue("role") ?? string.Empty
        }
    });
}

[ApiController]
[Authorize(Roles = "Admin")]
[Route("api/matrix-items")]
public sealed class MatrixReadListController(
    IMatrixItemStore store,
    CombinatorialMatrixRunConfig config) : ControllerBase
{
    [HttpPost]
    public async Task<IActionResult> CreateAsync([FromBody] CreateMatrixItemRequest request, CancellationToken ct)
    {
        string tenant = User.FindFirstValue("tenant_id") ?? string.Empty;
        string user = User.FindFirstValue("sub") ?? string.Empty;
        MatrixItemDto created = await store.CreateAsync(tenant, user, request, ct).ConfigureAwait(false);
        return Created($"/api/matrix-items/{created.IdText}", MatrixResponseFormatter.FormatCreated(created));
    }

    [HttpGet]
    public async Task<IActionResult> ListAsync(CancellationToken ct)
    {
        string tenant = User.FindFirstValue("tenant_id") ?? string.Empty;
        string user = User.FindFirstValue("sub") ?? string.Empty;
        IReadOnlyList<MatrixItemDto> rows = await store.ListAsync(tenant, user, ct).ConfigureAwait(false);
        return Ok(MatrixResponseFormatter.FormatList(rows, config.Spec.ResponseShape));
    }
}

[ApiController]
[Authorize(Roles = "Admin")]
[Route("api/matrix-items")]
public sealed class MatrixReadByIdController(
    IMatrixItemStore store,
    CombinatorialMatrixRunConfig config) : ControllerBase
{
    [HttpPost]
    public async Task<IActionResult> CreateAsync([FromBody] CreateMatrixItemRequest request, CancellationToken ct)
    {
        string tenant = User.FindFirstValue("tenant_id") ?? string.Empty;
        string user = User.FindFirstValue("sub") ?? string.Empty;
        MatrixItemDto created = await store.CreateAsync(tenant, user, request, ct).ConfigureAwait(false);
        return Created($"/api/matrix-items/{created.IdText}", MatrixResponseFormatter.FormatCreated(created));
    }

    [HttpGet("{id}")]
    public async Task<IActionResult> GetByIdAsync(string id, CancellationToken ct)
    {
        string tenant = User.FindFirstValue("tenant_id") ?? string.Empty;
        string user = User.FindFirstValue("sub") ?? string.Empty;
        MatrixItemDto? item = await store.GetByIdAsync(id, tenant, user, ct).ConfigureAwait(false);
        if (item is null)
        {
            return NotFound(new { isSuccess = false, errorCode = "NOT_FOUND" });
        }

        return Ok(MatrixResponseFormatter.FormatSingle(item, config.Spec.ResponseShape));
    }
}

[ApiController]
[Authorize(Roles = "Admin")]
[Route("api/matrix-items")]
public sealed class MatrixWritePutController(
    IMatrixItemStore store,
    CombinatorialMatrixRunConfig config) : ControllerBase
{
    [HttpPost]
    public async Task<IActionResult> CreateAsync([FromBody] CreateMatrixItemRequest request, CancellationToken ct)
    {
        string tenant = User.FindFirstValue("tenant_id") ?? string.Empty;
        string user = User.FindFirstValue("sub") ?? string.Empty;
        MatrixItemDto created = await store.CreateAsync(tenant, user, request, ct).ConfigureAwait(false);
        return Created($"/api/matrix-items/{created.IdText}", MatrixResponseFormatter.FormatCreated(created));
    }

    [HttpPut("{id}")]
    public async Task<IActionResult> UpdateAsync(string id, [FromBody] UpdateMatrixItemRequest request, CancellationToken ct)
    {
        string tenant = User.FindFirstValue("tenant_id") ?? string.Empty;
        string user = User.FindFirstValue("sub") ?? string.Empty;
        MatrixItemDto? updated = await store.UpdateAsync(id, tenant, user, request, ct).ConfigureAwait(false);
        if (updated is null)
        {
            return NotFound(new { isSuccess = false, errorCode = "NOT_FOUND" });
        }

        return Ok(MatrixResponseFormatter.FormatSingle(updated, config.Spec.ResponseShape));
    }
}

[ApiController]
[Authorize(Roles = "Admin")]
[Route("api/matrix-items")]
public sealed class MatrixWriteDeleteController(IMatrixItemStore store) : ControllerBase
{
    [HttpPost]
    public async Task<IActionResult> CreateAsync([FromBody] CreateMatrixItemRequest request, CancellationToken ct)
    {
        string tenant = User.FindFirstValue("tenant_id") ?? string.Empty;
        string user = User.FindFirstValue("sub") ?? string.Empty;
        MatrixItemDto created = await store.CreateAsync(tenant, user, request, ct).ConfigureAwait(false);
        return Created($"/api/matrix-items/{created.IdText}", MatrixResponseFormatter.FormatCreated(created));
    }

    [HttpDelete("{id}")]
    public async Task<IActionResult> DeleteAsync(string id, CancellationToken ct)
    {
        string tenant = User.FindFirstValue("tenant_id") ?? string.Empty;
        string user = User.FindFirstValue("sub") ?? string.Empty;
        bool deleted = await store.DeleteAsync(id, tenant, user, ct).ConfigureAwait(false);
        if (!deleted)
        {
            return NotFound(new { isSuccess = false, errorCode = "NOT_FOUND" });
        }

        return Ok(new { isSuccess = true, data = new { id, deleted = true } });
    }
}

[ApiController]
[Authorize]
[Route("api/matrix-items")]
public sealed class SingleTenantMatrixReadListController(
    IMatrixItemStore store,
    CombinatorialMatrixRunConfig config) : ControllerBase
{
    [HttpPost]
    public async Task<IActionResult> CreateAsync([FromBody] CreateMatrixItemRequest request, CancellationToken ct)
    {
        string tenant = User.FindFirstValue("tenant_id") ?? string.Empty;
        string user = User.FindFirstValue("sub") ?? string.Empty;
        MatrixItemDto created = await store.CreateAsync(tenant, user, request, ct).ConfigureAwait(false);
        return Created($"/api/matrix-items/{created.IdText}", MatrixResponseFormatter.FormatCreated(created));
    }

    [HttpGet]
    public async Task<IActionResult> ListAsync(CancellationToken ct)
    {
        string tenant = User.FindFirstValue("tenant_id") ?? string.Empty;
        string user = User.FindFirstValue("sub") ?? string.Empty;
        IReadOnlyList<MatrixItemDto> rows = await store.ListAsync(tenant, user, ct).ConfigureAwait(false);
        return Ok(MatrixResponseFormatter.FormatList(rows, config.Spec.ResponseShape));
    }
}

[ApiController]
[Authorize]
[Route("api/matrix-items")]
public sealed class SingleTenantMatrixReadByIdController(
    IMatrixItemStore store,
    CombinatorialMatrixRunConfig config) : ControllerBase
{
    [HttpPost]
    public async Task<IActionResult> CreateAsync([FromBody] CreateMatrixItemRequest request, CancellationToken ct)
    {
        string tenant = User.FindFirstValue("tenant_id") ?? string.Empty;
        string user = User.FindFirstValue("sub") ?? string.Empty;
        MatrixItemDto created = await store.CreateAsync(tenant, user, request, ct).ConfigureAwait(false);
        return Created($"/api/matrix-items/{created.IdText}", MatrixResponseFormatter.FormatCreated(created));
    }

    [HttpGet("{id}")]
    public async Task<IActionResult> GetByIdAsync(string id, CancellationToken ct)
    {
        string tenant = User.FindFirstValue("tenant_id") ?? string.Empty;
        string user = User.FindFirstValue("sub") ?? string.Empty;
        MatrixItemDto? item = await store.GetByIdAsync(id, tenant, user, ct).ConfigureAwait(false);
        if (item is null)
        {
            return NotFound(new { isSuccess = false, errorCode = "NOT_FOUND" });
        }

        return Ok(MatrixResponseFormatter.FormatSingle(item, config.Spec.ResponseShape));
    }
}

[ApiController]
[Authorize]
[Route("api/matrix-items")]
public sealed class SingleTenantMatrixWritePutController(
    IMatrixItemStore store,
    CombinatorialMatrixRunConfig config) : ControllerBase
{
    [HttpPost]
    public async Task<IActionResult> CreateAsync([FromBody] CreateMatrixItemRequest request, CancellationToken ct)
    {
        string tenant = User.FindFirstValue("tenant_id") ?? string.Empty;
        string user = User.FindFirstValue("sub") ?? string.Empty;
        MatrixItemDto created = await store.CreateAsync(tenant, user, request, ct).ConfigureAwait(false);
        return Created($"/api/matrix-items/{created.IdText}", MatrixResponseFormatter.FormatCreated(created));
    }

    [HttpPut("{id}")]
    public async Task<IActionResult> UpdateAsync(string id, [FromBody] UpdateMatrixItemRequest request, CancellationToken ct)
    {
        string tenant = User.FindFirstValue("tenant_id") ?? string.Empty;
        string user = User.FindFirstValue("sub") ?? string.Empty;
        MatrixItemDto? updated = await store.UpdateAsync(id, tenant, user, request, ct).ConfigureAwait(false);
        if (updated is null)
        {
            return NotFound(new { isSuccess = false, errorCode = "NOT_FOUND" });
        }

        return Ok(MatrixResponseFormatter.FormatSingle(updated, config.Spec.ResponseShape));
    }
}

[ApiController]
[Authorize]
[Route("api/matrix-items")]
public sealed class SingleTenantMatrixWriteDeleteController(IMatrixItemStore store) : ControllerBase
{
    [HttpPost]
    public async Task<IActionResult> CreateAsync([FromBody] CreateMatrixItemRequest request, CancellationToken ct)
    {
        string tenant = User.FindFirstValue("tenant_id") ?? string.Empty;
        string user = User.FindFirstValue("sub") ?? string.Empty;
        MatrixItemDto created = await store.CreateAsync(tenant, user, request, ct).ConfigureAwait(false);
        return Created($"/api/matrix-items/{created.IdText}", MatrixResponseFormatter.FormatCreated(created));
    }

    [HttpDelete("{id}")]
    public async Task<IActionResult> DeleteAsync(string id, CancellationToken ct)
    {
        string tenant = User.FindFirstValue("tenant_id") ?? string.Empty;
        string user = User.FindFirstValue("sub") ?? string.Empty;
        bool deleted = await store.DeleteAsync(id, tenant, user, ct).ConfigureAwait(false);
        if (!deleted)
        {
            return NotFound(new { isSuccess = false, errorCode = "NOT_FOUND" });
        }

        return Ok(new { isSuccess = true, data = new { id, deleted = true } });
    }
}

// ============================================================================
// Startup wiring dynamic DbContext + controller selection from IConfiguration
// ============================================================================

public sealed class CombinatorialMatrixStartup(IConfiguration configuration)
{
    public void ConfigureServices(IServiceCollection services)
    {
        string? rawConfig = configuration[CombinatorialOwnershipMatrixHost.ConfigJsonKey];
        if (string.IsNullOrWhiteSpace(rawConfig))
        {
            throw new InvalidOperationException(
                $"Missing '{CombinatorialOwnershipMatrixHost.ConfigJsonKey}' configuration value.");
        }

        CombinatorialMatrixRunConfig config = CombinatorialOwnershipMatrixGenerator.DeserializeRunConfig(rawConfig);
        services.AddSingleton(config);

        SqliteConnection connection = new("Data Source=:memory:");
        connection.Open();
        services.AddSingleton(connection);

        switch (config.Spec.KeyType)
        {
            case KeyTypeAxis.Guid:
                RegisterModelForKeyType<Guid>(services, connection, config);
                break;
            case KeyTypeAxis.Int:
                RegisterModelForKeyType<int>(services, connection, config);
                break;
            case KeyTypeAxis.StringCode:
                RegisterModelForKeyType<string>(services, connection, config);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(config), config.Spec.KeyType, "Unsupported key type.");
        }

        services.AddAuthentication(CombinatorialOwnershipMatrixHost.AuthSchemeName)
            .AddScheme<AuthenticationSchemeOptions, CombinatorialMatrixJwtHandler>(
                CombinatorialOwnershipMatrixHost.AuthSchemeName,
                static _ => { });
        services.AddAuthorization();

        Type targetController = config.Spec.AuditProfile == AuditProfileAxis.SingleTenant
            ? config.Spec.Operation switch
            {
                OperationAxis.ReadList => typeof(SingleTenantMatrixReadListController),
                OperationAxis.ReadById => typeof(SingleTenantMatrixReadByIdController),
                OperationAxis.WritePut => typeof(SingleTenantMatrixWritePutController),
                OperationAxis.WriteDelete => typeof(SingleTenantMatrixWriteDeleteController),
                _ => throw new ArgumentOutOfRangeException(nameof(config), config.Spec.Operation, "Unsupported operation.")
            }
            : config.Spec.Operation switch
            {
                OperationAxis.ReadList => typeof(MatrixReadListController),
                OperationAxis.ReadById => typeof(MatrixReadByIdController),
                OperationAxis.WritePut => typeof(MatrixWritePutController),
                OperationAxis.WriteDelete => typeof(MatrixWriteDeleteController),
                _ => throw new ArgumentOutOfRangeException(nameof(config), config.Spec.Operation, "Unsupported operation.")
            };

        services.AddControllers()
            .ConfigureApplicationPartManager(pm =>
            {
                pm.ApplicationParts.Clear();
                pm.FeatureProviders.Add(new CombinatorialControllerFeatureProvider(
                    typeof(MatrixAccountController),
                    targetController));
            });
    }

    public void Configure(IApplicationBuilder app)
    {
        using (IServiceScope scope = app.ApplicationServices.CreateScope())
        {
            IMatrixItemStore store = scope.ServiceProvider.GetRequiredService<IMatrixItemStore>();
            store.EnsureSeededAsync(CancellationToken.None).GetAwaiter().GetResult();
        }

        app.UseRouting();
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseEndpoints(static endpoints => endpoints.MapControllers());
    }

    private static void RegisterModelForKeyType<TKey>(
        IServiceCollection services,
        SqliteConnection connection,
        CombinatorialMatrixRunConfig config)
        where TKey : notnull
    {
        if (config.Spec.AuditProfile == AuditProfileAxis.SingleTenant)
        {
            switch (config.Spec.WithinTenantOwnership)
            {
                case WithinTenantOwnershipAxis.NoUserOwner:
                    services.AddDbContext<MatrixDbContext<SharedCatalogEntity<TKey>>>(opt => opt.UseSqlite(connection));
                    services.AddScoped<DbContext>(static sp => sp.GetRequiredService<MatrixDbContext<SharedCatalogEntity<TKey>>>());
                    services.AddScoped<IMatrixItemStore, SharedCatalogStore<TKey>>();
                    return;

                case WithinTenantOwnershipAxis.AuditActorColumnsOnly:
                    services.AddDbContext<MatrixDbContext<SingleTenantAuditOnlyEntity<TKey>>>(opt => opt.UseSqlite(connection));
                    services.AddScoped<DbContext>(static sp => sp.GetRequiredService<MatrixDbContext<SingleTenantAuditOnlyEntity<TKey>>>());
                    services.AddScoped<IMatrixItemStore, SingleTenantAuditOnlyStore<TKey>>();
                    return;

                case WithinTenantOwnershipAxis.DirectUserOwner:
                    services.AddDbContext<MatrixDbContext<SingleTenantUserOwnedEntity<TKey>>>(opt => opt.UseSqlite(connection));
                    services.AddScoped<DbContext>(static sp => sp.GetRequiredService<MatrixDbContext<SingleTenantUserOwnedEntity<TKey>>>());
                    services.AddScoped<IMatrixItemStore, SingleTenantUserOwnedStore<TKey>>();
                    return;

                default:
                    throw new ArgumentOutOfRangeException(
                        nameof(config),
                        config.Spec.WithinTenantOwnership,
                        "Unsupported within-tenant ownership model for SingleTenant profile.");
            }
        }

        switch (config.Spec.OwnershipModel)
        {
            case OwnershipModelAxis.DirectTenantStandard:
                services.AddDbContext<MatrixDbContext<DirectTenantStandardEntity<TKey>>>(opt => opt.UseSqlite(connection));
                services.AddScoped<DbContext>(static sp => sp.GetRequiredService<MatrixDbContext<DirectTenantStandardEntity<TKey>>>());
                services.AddScoped<IMatrixItemStore, DirectTenantStandardStore<TKey>>();
                break;

            case OwnershipModelAxis.DirectTenantRenamed:
                services.AddDbContext<MatrixDbContext<DirectTenantRenamedEntity<TKey>>>(opt => opt.UseSqlite(connection));
                services.AddScoped<DbContext>(static sp => sp.GetRequiredService<MatrixDbContext<DirectTenantRenamedEntity<TKey>>>());
                services.AddScoped<IMatrixItemStore, DirectTenantRenamedStore<TKey>>();
                break;

            case OwnershipModelAxis.RequiredParentFk when string.Equals(config.Spec.ParentEntityKind, "Workspace", StringComparison.Ordinal):
                services.AddDbContext<MatrixDbContext<WorkspaceChildEntity<TKey>>>(opt => opt.UseSqlite(connection));
                services.AddScoped<DbContext>(static sp => sp.GetRequiredService<MatrixDbContext<WorkspaceChildEntity<TKey>>>());
                services.AddScoped<IMatrixItemStore, WorkspaceChildStore<TKey>>();
                break;

            case OwnershipModelAxis.RequiredParentFk:
                services.AddDbContext<MatrixDbContext<FolderChildEntity<TKey>>>(opt => opt.UseSqlite(connection));
                services.AddScoped<DbContext>(static sp => sp.GetRequiredService<MatrixDbContext<FolderChildEntity<TKey>>>());
                services.AddScoped<IMatrixItemStore, FolderChildStore<TKey>>();
                break;

            case OwnershipModelAxis.AuditOnlyFk when config.Spec.FkState == FkStateAxis.RequiredAndPopulated:
                services.AddDbContext<MatrixDbContext<RequiredAuditFkCatalogEntity<TKey>>>(opt => opt.UseSqlite(connection));
                services.AddScoped<DbContext>(static sp => sp.GetRequiredService<MatrixDbContext<RequiredAuditFkCatalogEntity<TKey>>>());
                services.AddScoped<IMatrixItemStore, RequiredAuditFkCatalogStore<TKey>>();
                break;

            case OwnershipModelAxis.AuditOnlyFk:
                services.AddDbContext<MatrixDbContext<NullableAuditFkCatalogEntity<TKey>>>(opt => opt.UseSqlite(connection));
                services.AddScoped<DbContext>(static sp => sp.GetRequiredService<MatrixDbContext<NullableAuditFkCatalogEntity<TKey>>>());
                services.AddScoped<IMatrixItemStore, NullableAuditFkCatalogStore<TKey>>();
                break;

            case OwnershipModelAxis.NoTenantSharedCatalog:
                services.AddDbContext<MatrixDbContext<SharedCatalogEntity<TKey>>>(opt => opt.UseSqlite(connection));
                services.AddScoped<DbContext>(static sp => sp.GetRequiredService<MatrixDbContext<SharedCatalogEntity<TKey>>>());
                services.AddScoped<IMatrixItemStore, SharedCatalogStore<TKey>>();
                break;

            case OwnershipModelAxis.RequiredNonOwnershipBusinessFk:
                services.AddDbContext<MatrixDbContext<RequiredBusinessFkCatalogEntity<TKey>>>(opt => opt.UseSqlite(connection));
                services.AddScoped<DbContext>(static sp => sp.GetRequiredService<MatrixDbContext<RequiredBusinessFkCatalogEntity<TKey>>>());
                services.AddScoped<IMatrixItemStore, RequiredBusinessFkCatalogStore<TKey>>();
                break;

            case OwnershipModelAxis.DualParentConflictingFk when config.Spec.FkState is FkStateAxis.DualParentThirdPartyBeforeOwner or FkStateAxis.DualParentAttackerBeforeOwner:
                services.AddDbContext<MatrixDbContext<DualParentBeforeOwnerEntity<TKey>>>(opt => opt.UseSqlite(connection));
                services.AddScoped<DbContext>(static sp => sp.GetRequiredService<MatrixDbContext<DualParentBeforeOwnerEntity<TKey>>>());
                services.AddScoped<IMatrixItemStore, DualParentBeforeOwnerStore<TKey>>();
                break;

            case OwnershipModelAxis.DualParentConflictingFk:
                services.AddDbContext<MatrixDbContext<DualParentAfterOwnerEntity<TKey>>>(opt => opt.UseSqlite(connection));
                services.AddScoped<DbContext>(static sp => sp.GetRequiredService<MatrixDbContext<DualParentAfterOwnerEntity<TKey>>>());
                services.AddScoped<IMatrixItemStore, DualParentAfterOwnerStore<TKey>>();
                break;

            case OwnershipModelAxis.IncomingLinkTable:
                services.AddDbContext<MatrixIncomingLinkDbContext<TKey>>(opt => opt.UseSqlite(connection));
                services.AddScoped<DbContext>(static sp => sp.GetRequiredService<MatrixIncomingLinkDbContext<TKey>>());
                services.AddScoped<IMatrixItemStore, IncomingLinkItemStore<TKey>>();
                break;

            default:
                throw new ArgumentOutOfRangeException(
                    nameof(config),
                    config.Spec.OwnershipModel,
                    "Unsupported ownership model.");
        }
    }

    private sealed class CombinatorialControllerFeatureProvider(params Type[] controllerTypes)
        : IApplicationFeatureProvider<ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature)
        {
            foreach (Type type in controllerTypes)
            {
                feature.Controllers.Add(type.GetTypeInfo());
            }
        }
    }
}
