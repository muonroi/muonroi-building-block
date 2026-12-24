namespace FlowBenchmark.Shared;

/// <summary>
/// Configuration toggle controlling whether strict multi-step authorization and state guards are enforced.
/// <c>true</c> = hardened/patched build; <c>false</c> = baseline build with seeded multi-step flow gaps for scanner recall benchmarking.
/// </summary>
public sealed class FlowBenchmarkOptions
{
    public bool EnforceStrictGuards { get; set; } = true;
}

/// <summary>
/// Enterprise-style HTTP 200 response envelope carrying a fresh correlation <see cref="Id"/> per response
/// and an explicit <see cref="IsSuccess"/> status flag (mirrors TCIS envelope semantics).
/// </summary>
public sealed class FlowEnvelope<T>
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public DateTime UtcTime { get; set; } = DateTime.UtcNow;
    public bool IsSuccess { get; set; } = true;
    public string ErrorCode { get; set; } = string.Empty;
    public string Message { get; set; } = "OK";
    public T? Data { get; set; }

    public static FlowEnvelope<T> Ok(T? data, string message = "OK") => new()
    {
        Id = Guid.NewGuid(),
        UtcTime = DateTime.UtcNow,
        IsSuccess = true,
        ErrorCode = string.Empty,
        Message = message,
        Data = data
    };

    public static FlowEnvelope<T> Fail(string errorCode, string message) => new()
    {
        Id = Guid.NewGuid(),
        UtcTime = DateTime.UtcNow,
        IsSuccess = false,
        ErrorCode = errorCode,
        Message = message,
        Data = default
    };
}

/// <summary>
/// Deterministic seeded identities used across both services in the 2-service flow benchmark.
/// </summary>
public static class FlowBenchmarkSeedIds
{
    public const string TenantA = "11111111-1111-4111-8111-111111111111";
    public const string TenantB = "22222222-2222-4222-8222-222222222222";

    public const string OwnerUserA = "aaaaaaaa-1111-4aaa-8aaa-aaaaaaaaaaaa";
    public const string PeerUserA2 = "aaaaaaaa-2222-4aaa-8aaa-aaaaaaaaaaaa";
    public const string LowPrivUserA = "aaaaaaaa-3333-4aaa-8aaa-aaaaaaaaaaaa";
    public const string AttackerUserB = "bbbbbbbb-2222-4bbb-8bbb-bbbbbbbbbbbb";

    public static readonly Guid AdminRoleA = Guid.Parse("77777777-1111-4111-8111-111111111101");
    public static readonly Guid LimitedRoleA = Guid.Parse("77777777-1111-4111-8111-111111111102");
    public static readonly Guid AdminRoleB = Guid.Parse("77777777-2222-4222-8222-222222222201");

    public const string FeatureReportsExport = "Reports.Export";
    public const string FeatureRolesManage = "Roles.Manage";

    public static readonly Guid SeededDocumentA = Guid.Parse("55555555-1111-4111-8111-111111111101");
    public static readonly Guid SeededNoteA = Guid.Parse("55555555-2222-4222-8222-222222222201");
    public static readonly Guid SeededNoteB = Guid.Parse("55555555-2222-4222-8222-222222222202");
    public static readonly Guid SeededTicketA = Guid.Parse("55555555-3333-4333-8333-333333333301");
    public static readonly Guid SeededTicketB = Guid.Parse("55555555-3333-4333-8333-333333333302");

    public const string SigningSecret = "FlowBenchmark-HS256-Signing-Key-32Bytes-Long!";
    public const string Issuer = "https://flow-benchmark.local";
    public const string Audience = "flow-benchmark-api";
}

// Request / Response DTOs shared between GatewayApi and BackendApi.
public sealed record CreateOrderRequest(string Title, decimal Amount);
public sealed record UpdateOrderRequest(string? Title, decimal? Amount, string? Status);
public sealed record OrderDto(Guid Id, string TenantId, string OwnerId, string Title, decimal Amount, string Status);

public sealed record CreateProfileRequest(string DisplayName, string Bio);
public sealed record ProfileDto(Guid Id, string TenantId, string OwnerId, string DisplayName, string Bio);

public sealed record CreateProjectRequest(string Name);
public sealed record ProjectDto(Guid Id, string TenantId, string OwnerId, string Name);
public sealed record CreateTaskRequest(Guid ProjectId, string Title);
public sealed record TaskDto(Guid Id, Guid ProjectId, string TenantId, string OwnerId, string Title);

public sealed record CreateItemRequest(string Name, decimal Price);
public sealed record UpdateItemRequest(string? Name, decimal? Price);
public sealed record ItemDto(Guid Id, string TenantId, string OwnerId, string Name, decimal Price, bool IsDeleted);

public sealed record CreateVaultRequest(string Label, string SecretNote);
public sealed record VaultDto(Guid Id, string TenantId, string OwnerId, string Label, string SecretNote);
public sealed record RevokeTokenRequest(string? Jti);

public sealed record CreateWalletRequest(string Name, decimal Balance);
public sealed record UpdateWalletRequest(decimal? Balance, string? Name);
public sealed record WithdrawWalletRequest(decimal Amount);
public sealed record WalletDto(Guid Id, string TenantId, string OwnerId, string Name, decimal Balance, string Status);

public sealed record AssignRoleFeaturesRequest(List<string> FeatureCodes);
public sealed record RoleFeatureStateDto(Guid RoleId, List<string> FeatureCodes);

public sealed record CreateDocumentRequest(string Code, string Title, string Content);
public sealed record UpsertDocumentRequest(Guid? Id, string Code, string Title, string Content);
public sealed record DocumentDto(Guid DocumentId, string TenantId, string OwnerId, string Code, string Title, string Content);

public sealed record CreateNoteRequest(string Title, string Body);
public sealed record UpdateNoteRequest(Guid? Id, string? Title, string? Body, string? OwnerId, string? TenantId, string? Role, string? Status);
public sealed record NoteDto(Guid Id, string TenantId, string OwnerId, string Title, string Body, string Role, string Status);

public sealed record CreateTicketRequest(string Subject, string Details);
public sealed record UpdateTicketRequest(Guid? Id, string? Subject, string? Details, string? Status);
public sealed record TicketDto(Guid Id, string TenantId, string OwnerId, string Subject, string Details, string Status);

public sealed record CreateExportSessionRequest(string Name);
public sealed record ExportSessionDto(Guid Id, string TenantId, string OwnerId, string Name, string Status, string? StagedPayload);

public sealed record CreateBannerRequest(string Title, string HtmlSnippet);
public sealed record BannerDto(Guid Id, string TenantId, string OwnerId, string Title, string HtmlSnippet);

public sealed record CreateArticleRequest(string Title, string HtmlContent);
public sealed record ArticleDto(Guid Id, string TenantId, string OwnerId, string Title, string HtmlContent);
