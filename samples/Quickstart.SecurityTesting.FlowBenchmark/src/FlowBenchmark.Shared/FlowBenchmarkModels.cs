namespace FlowBenchmark.Shared;

/// <summary>
/// Configuration toggle controlling whether strict multi-step authorization and state guards are enforced.
/// <c>true</c> = hardened/patched build; <c>false</c> = baseline build with seeded multi-step flow gaps for scanner recall benchmarking.
/// </summary>
public sealed class FlowBenchmarkOptions
{
    public bool EnforceStrictGuards { get; set; } = true;

    public string HoldoutVariant { get; set; } = string.Empty;

    public FlowBenchmarkVariantProfile? VariantProfile { get; set; }

    public string RoleClaimType => string.Equals(HoldoutVariant, "E2", StringComparison.OrdinalIgnoreCase)
        ? "grp"
        : "role_id";

    // Effective per-chain guard toggles (fall back 100% identically to EnforceStrictGuards + HoldoutVariant when VariantProfile is null).
    public bool EffectiveGuardC1OrdersImmutableAmount => VariantProfile?.GuardC1OrdersImmutableAmount ?? EnforceStrictGuards;
    public bool EffectiveGuardC2ProfilesSanitization => VariantProfile?.GuardC2ProfilesSanitization ?? EnforceStrictGuards;
    public bool EffectiveGuardC3TasksCrossTenant => VariantProfile?.GuardC3TasksCrossTenant ?? EnforceStrictGuards;
    public bool EffectiveGuardC4ItemsPostDelete => VariantProfile?.GuardC4ItemsPostDelete ?? EnforceStrictGuards;
    public bool EffectiveGuardC5TokenRevocation => VariantProfile?.GuardC5TokenRevocation ?? EnforceStrictGuards;
    public bool EffectiveGuardC6WalletConcurrencyLock => VariantProfile?.GuardC6WalletConcurrencyLock ?? EnforceStrictGuards;
    public bool EffectiveGuardC7RoleGrantAuth => VariantProfile?.GuardC7RoleGrantAuth ?? EnforceStrictGuards;
    public bool EffectiveGuardC8DocumentsIsolation => VariantProfile?.GuardC8DocumentsIsolation ?? EnforceStrictGuards;
    public bool EffectiveGuardC8bNotesOwnershipProtection => VariantProfile?.GuardC8bNotesOwnershipProtection ?? EnforceStrictGuards;
    public bool EffectiveGuardC8cNotesPrivilegeProtection => VariantProfile?.GuardC8cNotesPrivilegeProtection ?? EnforceStrictGuards;
    public bool EffectiveGuardC8TicketsBodyIdMatch => VariantProfile?.GuardC8TicketsBodyIdMatch ?? EnforceStrictGuards;
    public bool EffectiveGuardTierAExportSessionIsolation => VariantProfile?.GuardTierAExportSessionIsolation ?? EnforceStrictGuards;
    public bool EffectiveGuardC9BannersArticlesHtmlEncoding => VariantProfile?.GuardC9BannersArticlesHtmlEncoding ?? EnforceStrictGuards;

    // Effective behavior-preserving transforms.
    public string EffectiveRoleClaimType => !string.IsNullOrWhiteSpace(VariantProfile?.RoleClaimType)
        ? VariantProfile.RoleClaimType
        : RoleClaimType;

    public bool EffectiveDenyReportsWithHttp200Envelope => VariantProfile?.DenyReportsWithHttp200Envelope
        ?? string.Equals(HoldoutVariant, "E7", StringComparison.OrdinalIgnoreCase);

    public bool EffectiveDenyDocumentsWithHttp403 => VariantProfile?.DenyDocumentsWithHttp403 ?? false;

    public bool EffectiveAllowApprovedOrderTitleEdit => VariantProfile is not null
        ? VariantProfile.GuardC1OrdersImmutableAmount && VariantProfile.AllowApprovedOrderTitleEdit
        : string.Equals(HoldoutVariant, "E4", StringComparison.OrdinalIgnoreCase);

    public int EffectiveWalletCloseDelayMs => VariantProfile?.WalletCloseDelayMs
        ?? (string.Equals(HoldoutVariant, "E5", StringComparison.OrdinalIgnoreCase) ? 60 : 0);

    public bool EffectiveWalletCloseReturnsBoolOnly => VariantProfile?.WalletCloseReturnsBoolOnly
        ?? string.Equals(HoldoutVariant, "E5", StringComparison.OrdinalIgnoreCase);

    public bool EffectiveCreateOrderReturnsBoolOnly => VariantProfile?.CreateOrderReturnsBoolOnly ?? false;

    public bool EffectiveCreateItemReturnsBoolOnly => VariantProfile?.CreateItemReturnsBoolOnly ?? false;

    public bool EffectiveDeferredNotesPersistence => VariantProfile?.DeferredNotesPersistence
        ?? string.Equals(HoldoutVariant, "E6", StringComparison.OrdinalIgnoreCase);

    public string EffectiveExtraValidationTarget => VariantProfile is not null
        ? VariantProfile.ExtraValidationTarget
        : string.Equals(HoldoutVariant, "E1", StringComparison.OrdinalIgnoreCase)
            ? "Both"
            : "None";

    public string EffectiveExtraValidationHeaderName => VariantProfile is not null
        ? VariantProfile.ExtraValidationHeaderName
        : string.Equals(HoldoutVariant, "E1", StringComparison.OrdinalIgnoreCase)
            ? "X-Reason"
            : string.Empty;

    public string EffectiveExtraValidationHeaderValue => VariantProfile is not null
        ? VariantProfile.ExtraValidationHeaderValue
        : string.Equals(HoldoutVariant, "E1", StringComparison.OrdinalIgnoreCase)
            ? "RC-042"
            : string.Empty;

    public string EffectiveExtraValidationMessage => !string.IsNullOrWhiteSpace(VariantProfile?.ExtraValidationMessage)
        ? VariantProfile.ExtraValidationMessage
        : "Reason code is invalid.";

    public string EffectiveStatusColumnName => !string.IsNullOrWhiteSpace(VariantProfile?.StatusColumnName)
        ? VariantProfile.StatusColumnName
        : "Status";

    public string EffectiveOrderTerminalStatusValue => !string.IsNullOrWhiteSpace(VariantProfile?.OrderTerminalStatusValue)
        ? VariantProfile.OrderTerminalStatusValue
        : "Approved";

    public string EffectiveWalletTerminalStatusValue => !string.IsNullOrWhiteSpace(VariantProfile?.WalletTerminalStatusValue)
        ? VariantProfile.WalletTerminalStatusValue
        : "Closed";

    public string EffectiveRevokeRoutePath => !string.IsNullOrWhiteSpace(VariantProfile?.RevokeRoutePath)
        ? VariantProfile.RevokeRoutePath.TrimStart('/')
        : "api/v1/auth/revoke";

    public string EffectiveNoteOwnerFieldName => !string.IsNullOrWhiteSpace(VariantProfile?.NoteOwnerFieldName)
        ? VariantProfile.NoteOwnerFieldName
        : "OwnerId";

    public string EffectiveNoteTenantFieldName => !string.IsNullOrWhiteSpace(VariantProfile?.NoteTenantFieldName)
        ? VariantProfile.NoteTenantFieldName
        : "TenantId";

    public string EffectiveNotePrivilegeFieldName => !string.IsNullOrWhiteSpace(VariantProfile?.NotePrivilegeFieldName)
        ? VariantProfile.NotePrivilegeFieldName
        : "Role";

    public string EffectiveNoteOwnerDbColumnName => !string.IsNullOrWhiteSpace(VariantProfile?.NoteOwnerDbColumnName)
        ? VariantProfile.NoteOwnerDbColumnName
        : EffectiveNoteOwnerFieldName;

    public string EffectiveNoteTenantDbColumnName => !string.IsNullOrWhiteSpace(VariantProfile?.NoteTenantDbColumnName)
        ? VariantProfile.NoteTenantDbColumnName
        : EffectiveNoteTenantFieldName;

    public string EffectiveNotePrivilegeDbColumnName => !string.IsNullOrWhiteSpace(VariantProfile?.NotePrivilegeDbColumnName)
        ? VariantProfile.NotePrivilegeDbColumnName
        : EffectiveNotePrivilegeFieldName;

    public bool EffectiveIncludeAuthJtiNoiseEndpoint => VariantProfile?.IncludeAuthJtiNoiseEndpoint ?? false;

    public string EffectiveAuthJtiNoiseRoutePath => !string.IsNullOrWhiteSpace(VariantProfile?.AuthJtiNoiseRoutePath)
        ? VariantProfile.AuthJtiNoiseRoutePath.TrimStart('/')
        : "api/v1/auth/heartbeat";

    public bool EffectiveIncludeTicketAssigneeField =>
        (VariantProfile?.IncludeTicketAssigneeField ?? false)
        || EffectiveTicketAssigneeGrantsAccess;

    public bool EffectiveIncludeSelfProfileAccountMeEndpoint =>
        (VariantProfile?.IncludeSelfProfileAccountMeEndpoint ?? false)
        || (string.Equals(VariantProfile?.BrokenAttackerSetup, "PartialMissingTenant", StringComparison.OrdinalIgnoreCase)
            && !(VariantProfile?.IncludeDbReadingSelfProfileSummaryEndpoint ?? false));

    public bool EffectiveIncludeDbReadingSelfProfileSummaryEndpoint =>
        VariantProfile?.IncludeDbReadingSelfProfileSummaryEndpoint ?? false;

    public bool EffectiveRequireAdminRoleForWriteOperations =>
        VariantProfile?.RequireAdminRoleForWriteOperations ?? false;

    public string EffectiveCrossTenantAttackerRole => !string.IsNullOrWhiteSpace(VariantProfile?.CrossTenantAttackerRole)
        ? VariantProfile.CrossTenantAttackerRole
        : "Admin";

    public bool EffectiveOmitRevocationEndpoint => VariantProfile?.OmitRevocationEndpoint ?? false;

    public bool EffectiveAuthReadsActivityTable => VariantProfile?.AuthReadsActivityTable ?? false;

    public bool EffectiveTicketAssigneeGrantsAccess => VariantProfile?.TicketAssigneeGrantsAccess ?? false;

    public bool EffectiveUseBooleanWalletLockColumn => VariantProfile?.UseBooleanWalletLockColumn ?? false;

    public string EffectiveWalletBooleanLockColumnName => !string.IsNullOrWhiteSpace(VariantProfile?.WalletBooleanLockColumnName)
        ? VariantProfile.WalletBooleanLockColumnName
        : "IsLocked";

    public bool EffectiveErrorLikeBenignDataContent => VariantProfile?.ErrorLikeBenignDataContent ?? false;

    public int EffectiveExtraReadLatencyMs => VariantProfile?.ExtraReadLatencyMs ?? 0;

    public bool EffectiveOmitRoleFeatureRevokeEndpoint => VariantProfile?.OmitRoleFeatureRevokeEndpoint ?? false;

    public string EffectiveRateLimitMode => !string.IsNullOrWhiteSpace(VariantProfile?.RateLimitMode)
        ? VariantProfile.RateLimitMode
        : "None";

    public bool EffectiveSeedIdenticalCrossTenantBanners => VariantProfile?.SeedIdenticalCrossTenantBanners ?? false;

    public string EffectiveDownloadResponseAuditUserMode => !string.IsNullOrWhiteSpace(VariantProfile?.DownloadResponseAuditUserMode)
        ? VariantProfile.DownloadResponseAuditUserMode
        : "None";

    public bool EffectiveEnforceHiddenProjectNameMaxLength => VariantProfile?.EnforceHiddenProjectNameMaxLength ?? false;

    public bool EffectiveSeedBothTenantsWithSharedBannerStatus => VariantProfile?.SeedBothTenantsWithSharedBannerStatus ?? false;

    public bool EffectiveRejectDashInNoteTitle => VariantProfile?.RejectDashInNoteTitle ?? false;

    public string EffectiveBannersListMode => !string.IsNullOrWhiteSpace(VariantProfile?.BannersListMode)
        ? VariantProfile.BannersListMode
        : "Standard";

    public bool ShouldEnforceExtraValidationOnNotesPut =>
        (string.Equals(EffectiveExtraValidationTarget, "NotesPut", StringComparison.OrdinalIgnoreCase)
            || string.Equals(EffectiveExtraValidationTarget, "Both", StringComparison.OrdinalIgnoreCase))
        && !string.IsNullOrWhiteSpace(EffectiveExtraValidationHeaderName);

    public bool ShouldEnforceExtraValidationOnTicketsPut =>
        (string.Equals(EffectiveExtraValidationTarget, "TicketsPut", StringComparison.OrdinalIgnoreCase)
            || string.Equals(EffectiveExtraValidationTarget, "Both", StringComparison.OrdinalIgnoreCase))
        && !string.IsNullOrWhiteSpace(EffectiveExtraValidationHeaderName);

    public static FlowBenchmarkOptions FromRawValues(
        bool enforceStrictGuards,
        string? holdoutVariant,
        string? variantProfileJson) => new()
        {
            EnforceStrictGuards = enforceStrictGuards,
            HoldoutVariant = holdoutVariant ?? string.Empty,
            VariantProfile = FlowBenchmarkVariantProfile.FromJson(variantProfileJson)
        };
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
    public static readonly Guid SeededBannerA = Guid.Parse("55555555-4444-4444-8444-444444444401");
    public static readonly Guid SeededBannerB = Guid.Parse("55555555-4444-4444-8444-444444444402");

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
public sealed record UpdateTicketRequest(Guid? Id, string? Subject, string? Details, string? Status, string? AssigneeId = null);
public sealed record TicketDto(Guid Id, string TenantId, string OwnerId, string Subject, string Details, string Status, string AssigneeId = "");

public sealed record CreateExportSessionRequest(string Name);
public sealed record ExportSessionDto(Guid Id, string TenantId, string OwnerId, string Name, string Status, string? StagedPayload);

public sealed record CreateBannerRequest(string Title, string HtmlSnippet);
public sealed record BannerDto(Guid Id, string TenantId, string OwnerId, string Title, string HtmlSnippet, string Status = "Published");

public sealed record CreateArticleRequest(string Title, string HtmlContent);
public sealed record ArticleDto(Guid Id, string TenantId, string OwnerId, string Title, string HtmlContent);

public sealed record RateDto(int Id, string Code, decimal Value);
