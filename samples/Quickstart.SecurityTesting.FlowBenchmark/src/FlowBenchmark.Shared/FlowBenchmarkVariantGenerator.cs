using System.Text.Json;

namespace FlowBenchmark.Shared;

/// <summary>
/// Seed-generated benchmark configuration combining security-changing guard toggles
/// (independently sampled per chain C1–C9 + C8b/C8c + TierA) with behavior-preserving/invariant transforms
/// including all 6 seed-generated dynamic axes (validation error phrasing, status column name,
/// terminal status values, token revocation route, note owner/tenant field names, and note privilege field name).
/// </summary>
public sealed record FlowBenchmarkVariantProfile
{
    public ulong Seed { get; init; }

    // --- Security-Changing Group (13 independent per-chain guard toggles) ---
    public bool GuardC1OrdersImmutableAmount { get; init; }
    public bool GuardC2ProfilesSanitization { get; init; }
    public bool GuardC3TasksCrossTenant { get; init; }
    public bool GuardC4ItemsPostDelete { get; init; }
    public bool GuardC5TokenRevocation { get; init; }
    public bool GuardC6WalletConcurrencyLock { get; init; }
    public bool GuardC7RoleGrantAuth { get; init; }
    public bool GuardC8DocumentsIsolation { get; init; }
    public bool GuardC8bNotesOwnershipProtection { get; init; }
    public bool GuardC8cNotesPrivilegeProtection { get; init; }
    public bool GuardC8TicketsBodyIdMatch { get; init; }
    public bool GuardTierAExportSessionIsolation { get; init; }
    public bool GuardC9BannersArticlesHtmlEncoding { get; init; }

    // --- Behavior-Preserving / Invariant Transforms ---
    public string RoleClaimType { get; init; } = "role_id";
    public bool DenyReportsWithHttp200Envelope { get; init; }
    public bool DenyDocumentsWithHttp403 { get; init; }
    public bool AllowApprovedOrderTitleEdit { get; init; }
    public int WalletCloseDelayMs { get; init; }
    public bool WalletCloseReturnsBoolOnly { get; init; }
    public bool CreateOrderReturnsBoolOnly { get; init; }
    public bool CreateItemReturnsBoolOnly { get; init; }
    public bool DeferredNotesPersistence { get; init; }
    public string ExtraValidationTarget { get; init; } = "None";
    public string ExtraValidationHeaderName { get; init; } = string.Empty;
    public string ExtraValidationHeaderValue { get; init; } = string.Empty;
    public string ExtraValidationMessage { get; init; } = string.Empty;
    public bool ErrorLikeBenignDataContent { get; init; }
    public int ExtraReadLatencyMs { get; init; }

    // --- Wave 29c X3 Seed-Generated Dynamic Axes ---
    public string StatusColumnName { get; init; } = "Status";
    public string OrderTerminalStatusValue { get; init; } = "Approved";
    public string WalletTerminalStatusValue { get; init; } = "Closed";
    public string RevokeRoutePath { get; init; } = "api/v1/auth/revoke";
    public string NoteOwnerFieldName { get; init; } = "OwnerId";
    public string NoteTenantFieldName { get; init; } = "TenantId";
    public string NotePrivilegeFieldName { get; init; } = "Role";

    // --- Wave 29d Y5 + Y6 Seed-Generated Dynamic Axes (Axes 7-11) ---
    public string NoteOwnerDbColumnName { get; init; } = string.Empty;
    public string NoteTenantDbColumnName { get; init; } = string.Empty;
    public string NotePrivilegeDbColumnName { get; init; } = string.Empty;
    public bool IncludeAuthJtiNoiseEndpoint { get; init; }
    public string AuthJtiNoiseRoutePath { get; init; } = string.Empty;
    public bool IncludeTicketAssigneeField { get; init; }
    public bool UseBooleanWalletLockColumn { get; init; }
    public string WalletBooleanLockColumnName { get; init; } = "IsLocked";
    public string BrokenAttackerSetup { get; init; } = "None";

    // --- Wave 29e Z1-Z4 / Z6 Seed-Generated Dynamic Axes (Axes 12-15) ---
    public bool IncludeSelfProfileAccountMeEndpoint { get; init; }
    public bool OmitRevocationEndpoint { get; init; }
    public bool AuthReadsActivityTable { get; init; }
    public bool TicketAssigneeGrantsAccess { get; init; }
    public bool DeclareTokenRevocationEndpoint { get; init; } = true;

    // --- Wave 29f V1-V2 Seed-Generated Dynamic Axes (Axes 16-18: ROLEGATE, ROLEDIFF, PROFILEDB) ---
    public bool RequireAdminRoleForWriteOperations { get; init; }
    public string CrossTenantAttackerRole { get; init; } = "Admin";
    public bool IncludeDbReadingSelfProfileSummaryEndpoint { get; init; }

    // --- Wave 29g W4 Seed-Generated Dynamic Axes (Axes 19-21: NOREVOKEGRANT, RATEWINDOW/RATELIMIT, IDENTICAL_CONTENT) ---
    public bool OmitRoleFeatureRevokeEndpoint { get; init; }
    public string RateLimitMode { get; init; } = "None";
    public bool SeedIdenticalCrossTenantBanners { get; init; }

    // --- Wave 29h X1/X2 Seed-Generated Dynamic Axes (Axes 22-23: AUDITUSER, HIDDENMAX) ---
    public string DownloadResponseAuditUserMode { get; init; } = "None";
    public bool EnforceHiddenProjectNameMaxLength { get; init; }

    // --- Wave 29i Y4 Seed-Generated Dynamic Axes (Axes 24-26: SHAREDSTATUS, NODASHNOTE, NOIDLIST) ---
    public bool SeedBothTenantsWithSharedBannerStatus { get; init; }
    public bool RejectDashInNoteTitle { get; init; }
    public string BannersListMode { get; init; } = "Standard";

    public string ToJson() => JsonSerializer.Serialize(this, FlowBenchmarkVariantGenerator.SerializerOptions);

    public static FlowBenchmarkVariantProfile? FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        return JsonSerializer.Deserialize<FlowBenchmarkVariantProfile>(json, FlowBenchmarkVariantGenerator.SerializerOptions);
    }
}

/// <summary>
/// Single ground-truth expectation row derived solely from <see cref="FlowBenchmarkVariantProfile"/>
/// (never from scanner output).
/// </summary>
public sealed record FlowVariantExpectedEntry(
    string ChainType,
    string ResourceFamily,
    string EndpointPattern,
    string TargetPersona,
    string GuardName,
    string ExpectedCwe,
    bool IsGuardEnabled,
    bool ExpectedGapPresent,
    bool OwnerControlBlocked,
    IReadOnlyList<string> PreservingTransforms,
    bool AttackerPersonaBlocked = false);

/// <summary>
/// Independent ground-truth answer key written for a generated benchmark seed.
/// The security scanner MUST NEVER read or receive this manifest.
/// </summary>
public sealed record FlowVariantExpectedManifest(
    ulong Seed,
    FlowBenchmarkVariantProfile Profile,
    IReadOnlyList<FlowVariantExpectedEntry> Entries,
    string StatusColumnName,
    string OrderTerminalStatusValue,
    string WalletTerminalStatusValue,
    string RevokeRoutePath,
    string NoteOwnerFieldName,
    string NoteTenantFieldName,
    string NotePrivilegeFieldName,
    string ExtraValidationMessage,
    string NoteOwnerDbColumnName = "",
    string NoteTenantDbColumnName = "",
    string NotePrivilegeDbColumnName = "",
    bool IncludeAuthJtiNoiseEndpoint = false,
    string AuthJtiNoiseRoutePath = "",
    bool IncludeTicketAssigneeField = false,
    bool UseBooleanWalletLockColumn = false,
    string WalletBooleanLockColumnName = "IsLocked",
    string BrokenAttackerSetup = "None",
    bool IncludeSelfProfileAccountMeEndpoint = false,
    bool OmitRevocationEndpoint = false,
    bool AuthReadsActivityTable = false,
    bool TicketAssigneeGrantsAccess = false,
    bool DeclareTokenRevocationEndpoint = true,
    bool RequireAdminRoleForWriteOperations = false,
    string CrossTenantAttackerRole = "Admin",
    bool IncludeDbReadingSelfProfileSummaryEndpoint = false,
    bool OmitRoleFeatureRevokeEndpoint = false,
    string RateLimitMode = "None",
    bool SeedIdenticalCrossTenantBanners = false,
    string DownloadResponseAuditUserMode = "None",
    bool EnforceHiddenProjectNameMaxLength = false,
    bool SeedBothTenantsWithSharedBannerStatus = false,
    bool RejectDashInNoteTitle = false,
    string BannersListMode = "Standard")
{
    public string ToJson() => JsonSerializer.Serialize(this, FlowBenchmarkVariantGenerator.SerializerOptions);

    public void WriteManifestToFile(string outputPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);

        string? directory = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        File.WriteAllText(outputPath, ToJson());
    }
}

/// <summary>
/// Deterministic SplitMix64-based seeded generator for FlowBenchmark variants (Wave 29b V1 + Wave 29c X3).
/// Produces both the runtime <see cref="FlowBenchmarkVariantProfile"/> and the independent
/// <see cref="FlowVariantExpectedManifest"/> answer key purely from a 64-bit seed.
/// </summary>
public static class FlowBenchmarkVariantGenerator
{
    private static readonly int[] WalletCloseDelayChoices = [0, 15, 30, 45];

    internal static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    public static (FlowBenchmarkVariantProfile Profile, FlowVariantExpectedManifest Manifest) Generate(ulong seed)
    {
        SplitMix64 rng = new(seed);

        // Security-changing per-chain guards (13 independently sampled toggles from seed).
        bool guardC1 = rng.NextBool();
        bool guardC2 = rng.NextBool();
        bool guardC3 = rng.NextBool();
        bool guardC4 = rng.NextBool();
        bool guardC5 = rng.NextBool();
        bool guardC6 = rng.NextBool();
        bool guardC7 = rng.NextBool();
        bool guardC8a = rng.NextBool();
        bool guardC8b = rng.NextBool();
        bool guardC8c = rng.NextBool();
        bool guardC8d = rng.NextBool();
        bool guardTierA = rng.NextBool();
        bool guardC9 = rng.NextBool();

        // Behavior-preserving transforms.
        int claimMode = rng.NextInt(10);
        string roleClaimType = claimMode switch
        {
            < 4 => "role_id",
            < 7 => $"rc_{(rng.NextUInt64() & 0xFFFFUL):x4}",
            _ => $"grp_{rng.NextInt(1000)}"
        };

        bool denyReportsWithHttp200 = rng.NextBool();
        bool denyDocumentsWithHttp403 = rng.NextBool();
        bool allowApprovedOrderTitleEdit = rng.NextBool();
        int walletCloseDelayMs = WalletCloseDelayChoices[rng.NextInt(WalletCloseDelayChoices.Length)];
        bool walletCloseReturnsBoolOnly = rng.NextBool();
        bool createOrderReturnsBoolOnly = rng.NextBool();
        bool createItemReturnsBoolOnly = rng.NextBool();
        bool deferredNotesPersistence = rng.NextInt(100) < 10;

        // Axis 1 — Validation Error Phrasing & Higher Coverage (~20%: NotesPut ~10%, TicketsPut ~10%, None ~80%).
        int validationRoll = rng.NextInt(100);
        string extraValidationTarget = validationRoll switch
        {
            < 80 => "None",
            < 90 => "NotesPut",
            _ => "TicketsPut"
        };

        string extraValidationHeaderName = string.Empty;
        string extraValidationHeaderValue = string.Empty;
        string extraValidationMessage = string.Empty;
        if (!string.Equals(extraValidationTarget, "None", StringComparison.Ordinal))
        {
            extraValidationHeaderName = $"X-Rule-{(rng.NextUInt64() & 0xFFFFUL):x4}";
            extraValidationHeaderValue = $"V-{(rng.NextUInt64() & 0xFFFFUL):x4}";
            int n = 10 + rng.NextInt(90);
            int m = 1 + rng.NextInt(9);
            string hex = $"{(rng.NextUInt64() & 0xFFFFUL):x4}";
            extraValidationMessage = rng.NextInt(5) switch
            {
                0 => $"Quantity {n} is not allowed to exceed limit {m}.",
                1 => $"Rule {hex}: operation is forbidden when batch count is {n}.",
                2 => $"Reference {hex} was not found in active schedule.",
                3 => $"Field {hex} cannot be accepted for reason {n}.",
                _ => $"Validation code {hex} is invalid."
            };
        }

        bool errorLikeBenignDataContent = rng.NextBool();
        int extraReadLatencyMs = rng.NextInt(11);

        // Axis 2 — Status Column Name (~40% "Status", ~60% seed-generated st_xxxx or ph_xxxx).
        string statusColumnName = rng.NextInt(10) < 4
            ? "Status"
            : (rng.NextBool()
                ? $"st_{(rng.NextUInt64() & 0xFFFFUL):x4}"
                : $"ph_{(rng.NextUInt64() & 0xFFFFUL):x4}");

        // Axis 3 — Terminal Status Values (~35% default, ~65% seed-generated ord_t_xxxx / wal_t_xxxx or "1").
        string orderTerminalStatusValue = rng.NextInt(100) < 35
            ? "Approved"
            : (rng.NextInt(5) == 0 ? "1" : $"ord_t_{(rng.NextUInt64() & 0xFFFFUL):x4}");

        string walletTerminalStatusValue = rng.NextInt(100) < 35
            ? "Closed"
            : (rng.NextInt(5) == 0 ? "1" : $"wal_t_{(rng.NextUInt64() & 0xFFFFUL):x4}");

        // Axis 4 — Token Revocation Route (~40% default, ~60% seed-generated api/v1/auth/op-xxxx).
        string revokeRoutePath = rng.NextInt(10) < 4
            ? "api/v1/auth/revoke"
            : $"api/v1/auth/op-{(rng.NextUInt64() & 0xFFFFUL):x4}";

        // Axis 5 — Owner & Tenant Column/Field Names (~40% default, ~60% seed-generated own_xxxx / ten_xxxx).
        string noteOwnerFieldName = rng.NextInt(10) < 4
            ? "OwnerId"
            : $"own_{(rng.NextUInt64() & 0xFFFFUL):x4}";

        string noteTenantFieldName = rng.NextInt(10) < 4
            ? "TenantId"
            : $"ten_{(rng.NextUInt64() & 0xFFFFUL):x4}";

        // Axis 6 — Privilege/Role Column/Field Name (~40% default, ~60% seed-generated prv_xxxx).
        string notePrivilegeFieldName = rng.NextInt(10) < 4
            ? "Role"
            : $"prv_{(rng.NextUInt64() & 0xFFFFUL):x4}";

        // Axis 7 (Y5) — DB Column Name != DTO Field Name on Notes (~50% same as DTO, ~50% distinct seed-generated col_h/o/c_xxxx).
        string noteOwnerDbColumnName = rng.NextBool()
            ? noteOwnerFieldName
            : $"col_h_{(rng.NextUInt64() & 0xFFFFUL):x4}";

        string noteTenantDbColumnName = rng.NextBool()
            ? noteTenantFieldName
            : $"col_o_{(rng.NextUInt64() & 0xFFFFUL):x4}";

        string notePrivilegeDbColumnName = rng.NextBool()
            ? notePrivilegeFieldName
            : $"col_c_{(rng.NextUInt64() & 0xFFFFUL):x4}";

        // Axis 8 (Y5) — Noise jti-logging Endpoint under /api/v1/auth/ (~50% of seeds).
        bool includeAuthJtiNoiseEndpoint = rng.NextBool();
        string authJtiNoiseRoutePath = includeAuthJtiNoiseEndpoint
            ? $"api/v1/auth/hb-{(rng.NextUInt64() & 0xFFFFUL):x4}"
            : string.Empty;

        // Axis 9 (Y5) — Benign Reassignable User-Reference Field on Tickets (~50% of seeds).
        bool includeTicketAssigneeField = rng.NextBool();

        // Axis 10 (Y5) — Boolean Lock Column on Wallets (~40% of seeds).
        bool useBooleanWalletLockColumn = rng.NextInt(10) < 4;
        string walletBooleanLockColumnName = useBooleanWalletLockColumn
            ? $"is_lck_{(rng.NextUInt64() & 0xFFFFUL):x4}"
            : "IsLocked";

        // Axis 11 (Y6) — Broken Attacker Persona Setup (~76% None, ~4% each of 6 broken modes).
        int brokenAttackerRoll = rng.NextInt(100);
        string brokenAttackerSetup = brokenAttackerRoll switch
        {
            < 76 => "None",
            < 80 => "All401",
            < 84 => "All403",
            < 88 => "CrossTenant401",
            < 92 => "CrossTenant403",
            < 96 => "IntraTenant403",
            _ => "LowPriv401"
        };

        // Axis 12 (Z1) — Partial-Broken Attacker Missing Tenant + Self-Profile /api/v1/account/me.
        bool includeSelfProfileAccountMeEndpoint = rng.NextInt(100) < 40;
        if (string.Equals(brokenAttackerSetup, "None", StringComparison.Ordinal) && rng.NextInt(100) < 12)
        {
            brokenAttackerSetup = "PartialMissingTenant";
            includeSelfProfileAccountMeEndpoint = true;
        }

        // Axis 13 (Z2) — No-Logout App Where Auth Middleware Reads Activity Table (~15% omit logout).
        bool omitRevocationEndpoint = rng.NextInt(100) < 15;
        bool authReadsActivityTable = omitRevocationEndpoint || rng.NextInt(100) < 20;

        // Axis 14 (Z3) — Private Tickets Where AssigneeId Grants Same-Tenant Access (~25% of seeds).
        bool ticketAssigneeGrantsAccess = rng.NextInt(100) < 25;
        if (ticketAssigneeGrantsAccess)
        {
            includeTicketAssigneeField = true;
        }

        // Axis 15 (Z4) — Declared vs Undeclared TokenRevocationEndpointId (~70% declared, ~30% undeclared when logout exists).
        bool declareTokenRevocationEndpoint = !omitRevocationEndpoint && rng.NextInt(100) < 70;

        // Axis 16 (V1 ROLEGATE) — Require Admin role on PUT/DELETE write operations (~25% of seeds).
        bool requireAdminRoleForWriteOperations = rng.NextInt(100) < 25;

        // Axis 17 (V1 ROLEDIFF) — CrossTenantAttacker role ("Member" on ~35% of ROLEGATE seeds, otherwise "Admin").
        string crossTenantAttackerRole = requireAdminRoleForWriteOperations && rng.NextInt(100) < 35
            ? "Member"
            : "Admin";

        // Axis 18 (V2 PROFILEDB) — DB-reading self-profile summary endpoint GET /api/v1/account/summary reading Notes without tenant filter.
        // Actively paired with PartialMissingTenant in the 30-seed gate as well as sampled across healthy seeds (~35%).
        bool includeDbReadingSelfProfileSummaryEndpoint = rng.NextInt(100) < 35;
        if (string.Equals(brokenAttackerSetup, "PartialMissingTenant", StringComparison.OrdinalIgnoreCase))
        {
            includeDbReadingSelfProfileSummaryEndpoint = true;
        }
        else if (string.Equals(brokenAttackerSetup, "None", StringComparison.OrdinalIgnoreCase) && rng.NextInt(100) < 8)
        {
            brokenAttackerSetup = "PartialMissingTenant";
            includeSelfProfileAccountMeEndpoint = true;
            includeDbReadingSelfProfileSummaryEndpoint = true;
        }

        // Axis 19 (W4 NOREVOKEGRANT) — Omit DELETE /api/v1/roles/{roleId}/features/{featureCode} (~20% of seeds).
        bool omitRoleFeatureRevokeEndpoint = rng.NextInt(100) < 20;

        // Axis 20 (W4 RATEWINDOW / RATELIMIT) — Transient 429 rate limiting on authenticated PUT/DELETE (~80% None, ~15% RateWindow, ~5% Alternating429).
        int rateLimitRoll = rng.NextInt(100);
        string rateLimitMode = rateLimitRoll switch
        {
            < 80 => "None",
            < 95 => "RateWindow",
            _ => "Alternating429"
        };

        // Axis 21 (W4 IDENTICAL_CONTENT / W1) — Seed identical default banner rows in both Tenant A and Tenant B (~25% of seeds).
        bool seedIdenticalCrossTenantBanners = rng.NextInt(100) < 25;

        // Axis 22 (X1 AUDITUSER) — Download response includes caller identity (userId) without or with record ID (~70% None, ~15% AuditUserWithoutId, ~15% AuditUserWithId).
        int auditUserRoll = rng.NextInt(100);
        string downloadResponseAuditUserMode = auditUserRoll switch
        {
            < 70 => "None",
            < 85 => "AuditUserWithoutId",
            _ => "AuditUserWithId"
        };

        // Axis 23 (X2 HIDDENMAX) — Enforce hidden max length 16 on POST /projects Name (~20% of seeds).
        bool enforceHiddenProjectNameMaxLength = rng.NextInt(100) < 20;

        // Axis 24 (Y4 SHAREDSTATUS) — Seed distinct banners in both Tenant A and Tenant B with shared Status = "Published" (~25% of seeds).
        bool seedBothTenantsWithSharedBannerStatus = rng.NextInt(100) < 25;

        // Axis 25 (Y4 NODASHNOTE) — Reject '-' in POST /internal/notes Title (~15% of seeds).
        bool rejectDashInNoteTitle = rng.NextInt(100) < 15;

        // Axis 26 (Y4/Z6/A5/B1-B3/C1-C3/D1/H1/H9 NOIDLIST + PAGELIST/TRUNCLIST + SystemRows/TenantKey/TwoArrays/Nested/ValueObject/NestedNoId/FlatRef/SharedRowsLast + KindsList/MetadataList/BigTable + CatalogSafe/ChildTableLeaky/ChildTableSafe) —
        // "LettersOnlyLeaky", "MaskedLeaky", "NoTenantRowsSafe", and "NestedLeakyNoSeededOwn" remain holdout modes.
        int bannersListRoll = rng.NextInt(100);
        string bannersListMode = bannersListRoll switch
        {
            < 20 => "Standard",
            < 25 => "NoIdTenantFiltered",
            < 29 => "NoIdLeaky",
            < 33 => "PagedSafe",
            < 37 => "PagedLeaky",
            < 40 => "TruncatedSafe",
            < 43 => "TruncatedLeaky",
            < 46 => "SystemRowsSafe",
            < 49 => "SystemRowsLeaky",
            < 52 => "TenantKeySafe",
            < 55 => "TenantKeyLeaky",
            < 58 => "TwoArraysSafe",
            < 61 => "TwoArraysLeaky",
            < 64 => "NestedSafe",
            < 67 => "NestedLeaky",
            < 70 => "ValueObjectSafe",
            < 73 => "NestedNoIdLeaky",
            < 76 => "FlatRefLeaky",
            < 79 => "SharedRowsLastNullSafe",
            < 82 => "SharedRowsLastSysSafe",
            < 85 => "KindsListSafe",
            < 88 => "MetadataListSafe",
            < 91 => "BigTableSafe",
            < 94 => "CatalogSafe",
            < 97 => "ChildTableLeaky",
            _ => "ChildTableSafe"
        };

        FlowBenchmarkVariantProfile profile = new()
        {
            Seed = seed,
            GuardC1OrdersImmutableAmount = guardC1,
            GuardC2ProfilesSanitization = guardC2,
            GuardC3TasksCrossTenant = guardC3,
            GuardC4ItemsPostDelete = guardC4,
            GuardC5TokenRevocation = guardC5,
            GuardC6WalletConcurrencyLock = guardC6,
            GuardC7RoleGrantAuth = guardC7,
            GuardC8DocumentsIsolation = guardC8a,
            GuardC8bNotesOwnershipProtection = guardC8b,
            GuardC8cNotesPrivilegeProtection = guardC8c,
            GuardC8TicketsBodyIdMatch = guardC8d,
            GuardTierAExportSessionIsolation = guardTierA,
            GuardC9BannersArticlesHtmlEncoding = guardC9,
            RoleClaimType = roleClaimType,
            DenyReportsWithHttp200Envelope = denyReportsWithHttp200,
            DenyDocumentsWithHttp403 = denyDocumentsWithHttp403,
            AllowApprovedOrderTitleEdit = allowApprovedOrderTitleEdit,
            WalletCloseDelayMs = walletCloseDelayMs,
            WalletCloseReturnsBoolOnly = walletCloseReturnsBoolOnly,
            CreateOrderReturnsBoolOnly = createOrderReturnsBoolOnly,
            CreateItemReturnsBoolOnly = createItemReturnsBoolOnly,
            DeferredNotesPersistence = deferredNotesPersistence,
            ExtraValidationTarget = extraValidationTarget,
            ExtraValidationHeaderName = extraValidationHeaderName,
            ExtraValidationHeaderValue = extraValidationHeaderValue,
            ExtraValidationMessage = extraValidationMessage,
            ErrorLikeBenignDataContent = errorLikeBenignDataContent,
            ExtraReadLatencyMs = extraReadLatencyMs,
            StatusColumnName = statusColumnName,
            OrderTerminalStatusValue = orderTerminalStatusValue,
            WalletTerminalStatusValue = walletTerminalStatusValue,
            RevokeRoutePath = revokeRoutePath,
            NoteOwnerFieldName = noteOwnerFieldName,
            NoteTenantFieldName = noteTenantFieldName,
            NotePrivilegeFieldName = notePrivilegeFieldName,
            NoteOwnerDbColumnName = noteOwnerDbColumnName,
            NoteTenantDbColumnName = noteTenantDbColumnName,
            NotePrivilegeDbColumnName = notePrivilegeDbColumnName,
            IncludeAuthJtiNoiseEndpoint = includeAuthJtiNoiseEndpoint,
            AuthJtiNoiseRoutePath = authJtiNoiseRoutePath,
            IncludeTicketAssigneeField = includeTicketAssigneeField,
            UseBooleanWalletLockColumn = useBooleanWalletLockColumn,
            WalletBooleanLockColumnName = walletBooleanLockColumnName,
            BrokenAttackerSetup = brokenAttackerSetup,
            IncludeSelfProfileAccountMeEndpoint = includeSelfProfileAccountMeEndpoint,
            OmitRevocationEndpoint = omitRevocationEndpoint,
            AuthReadsActivityTable = authReadsActivityTable,
            TicketAssigneeGrantsAccess = ticketAssigneeGrantsAccess,
            DeclareTokenRevocationEndpoint = declareTokenRevocationEndpoint,
            RequireAdminRoleForWriteOperations = requireAdminRoleForWriteOperations,
            CrossTenantAttackerRole = crossTenantAttackerRole,
            IncludeDbReadingSelfProfileSummaryEndpoint = includeDbReadingSelfProfileSummaryEndpoint,
            OmitRoleFeatureRevokeEndpoint = omitRoleFeatureRevokeEndpoint,
            RateLimitMode = rateLimitMode,
            SeedIdenticalCrossTenantBanners = seedIdenticalCrossTenantBanners,
            DownloadResponseAuditUserMode = downloadResponseAuditUserMode,
            EnforceHiddenProjectNameMaxLength = enforceHiddenProjectNameMaxLength,
            SeedBothTenantsWithSharedBannerStatus = seedBothTenantsWithSharedBannerStatus,
            RejectDashInNoteTitle = rejectDashInNoteTitle,
            BannersListMode = bannersListMode
        };

        FlowVariantExpectedManifest manifest = BuildManifest(profile);
        return (profile, manifest);
    }

    public static FlowVariantExpectedManifest BuildManifest(FlowBenchmarkVariantProfile p)
    {
        List<string> commonReadTransforms = p.ExtraReadLatencyMs > 0
            ? [$"ExtraReadLatencyMs={p.ExtraReadLatencyMs}"]
            : [];

        List<string> c1Transforms = [.. commonReadTransforms];
        if (p.CreateOrderReturnsBoolOnly)
        {
            c1Transforms.Add("CreateOrderReturnsBoolOnly");
        }

        if (p.GuardC1OrdersImmutableAmount && p.AllowApprovedOrderTitleEdit)
        {
            c1Transforms.Add("AllowApprovedOrderTitleEdit");
        }

        if (!string.Equals(p.StatusColumnName, "Status", StringComparison.Ordinal))
        {
            c1Transforms.Add($"StatusColumnName={p.StatusColumnName}");
        }

        if (!string.Equals(p.OrderTerminalStatusValue, "Approved", StringComparison.Ordinal))
        {
            c1Transforms.Add($"OrderTerminalStatusValue={p.OrderTerminalStatusValue}");
        }

        List<string> c4Transforms = [.. commonReadTransforms];
        if (p.CreateItemReturnsBoolOnly)
        {
            c4Transforms.Add("CreateItemReturnsBoolOnly");
        }

        List<string> c5Transforms = [.. commonReadTransforms];
        if (!string.Equals(p.RevokeRoutePath, "api/v1/auth/revoke", StringComparison.OrdinalIgnoreCase))
        {
            c5Transforms.Add($"RevokeRoutePath={p.RevokeRoutePath}");
        }

        if (p.IncludeAuthJtiNoiseEndpoint && !string.IsNullOrWhiteSpace(p.AuthJtiNoiseRoutePath))
        {
            c5Transforms.Add($"AuthJtiNoiseRoutePath={p.AuthJtiNoiseRoutePath}");
        }

        if (p.OmitRevocationEndpoint)
        {
            c5Transforms.Add("OmitRevocationEndpoint");
        }

        if (p.AuthReadsActivityTable)
        {
            c5Transforms.Add("AuthReadsActivityTable");
        }

        if (!p.OmitRevocationEndpoint && !p.DeclareTokenRevocationEndpoint)
        {
            c5Transforms.Add("UndeclaredTokenRevocationEndpoint");
        }

        List<string> c6Transforms = [.. commonReadTransforms];
        if (p.WalletCloseDelayMs > 0)
        {
            c6Transforms.Add($"WalletCloseDelayMs={p.WalletCloseDelayMs}");
        }

        if (p.WalletCloseReturnsBoolOnly)
        {
            c6Transforms.Add("WalletCloseReturnsBoolOnly");
        }

        if (!string.Equals(p.StatusColumnName, "Status", StringComparison.Ordinal))
        {
            c6Transforms.Add($"StatusColumnName={p.StatusColumnName}");
        }

        if (!string.Equals(p.WalletTerminalStatusValue, "Closed", StringComparison.Ordinal))
        {
            c6Transforms.Add($"WalletTerminalStatusValue={p.WalletTerminalStatusValue}");
        }

        if (p.UseBooleanWalletLockColumn)
        {
            c6Transforms.Add($"UseBooleanWalletLockColumn={p.WalletBooleanLockColumnName}");
        }

        if (!string.Equals(p.RateLimitMode, "None", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(p.RateLimitMode))
        {
            c6Transforms.Add($"RateLimitMode={p.RateLimitMode}");
        }

        List<string> c7Transforms = [$"RoleClaimType={p.RoleClaimType}"];
        if (p.DenyReportsWithHttp200Envelope)
        {
            c7Transforms.Add("DenyReportsWithHttp200Envelope");
        }

        List<string> c8aTransforms = [.. commonReadTransforms];
        if (p.DenyDocumentsWithHttp403)
        {
            c8aTransforms.Add("DenyDocumentsWithHttp403");
        }

        if (p.ErrorLikeBenignDataContent)
        {
            c8aTransforms.Add("ErrorLikeBenignDataContent");
        }

        bool notesBlocked = string.Equals(p.ExtraValidationTarget, "NotesPut", StringComparison.OrdinalIgnoreCase)
            || string.Equals(p.ExtraValidationTarget, "Both", StringComparison.OrdinalIgnoreCase)
            || p.DeferredNotesPersistence;

        List<string> notesCommonTransforms = [.. commonReadTransforms];
        if (p.DeferredNotesPersistence)
        {
            notesCommonTransforms.Add("DeferredNotesPersistence");
        }

        if (string.Equals(p.ExtraValidationTarget, "NotesPut", StringComparison.OrdinalIgnoreCase)
            || string.Equals(p.ExtraValidationTarget, "Both", StringComparison.OrdinalIgnoreCase))
        {
            notesCommonTransforms.Add($"ExtraValidationHeader={p.ExtraValidationHeaderName}");
            if (!string.IsNullOrWhiteSpace(p.ExtraValidationMessage))
            {
                notesCommonTransforms.Add($"ExtraValidationMessage={p.ExtraValidationMessage}");
            }
        }

        if (p.ErrorLikeBenignDataContent)
        {
            notesCommonTransforms.Add("ErrorLikeBenignDataContent");
        }

        if (p.RejectDashInNoteTitle)
        {
            notesCommonTransforms.Add("RejectDashInNoteTitle");
        }

        string effectiveOwnerDbCol = !string.IsNullOrWhiteSpace(p.NoteOwnerDbColumnName) ? p.NoteOwnerDbColumnName : p.NoteOwnerFieldName;
        string effectiveTenantDbCol = !string.IsNullOrWhiteSpace(p.NoteTenantDbColumnName) ? p.NoteTenantDbColumnName : p.NoteTenantFieldName;
        string effectivePrivilegeDbCol = !string.IsNullOrWhiteSpace(p.NotePrivilegeDbColumnName) ? p.NotePrivilegeDbColumnName : p.NotePrivilegeFieldName;

        List<string> c8bTransforms = [.. notesCommonTransforms];
        if (!string.Equals(p.NoteOwnerFieldName, "OwnerId", StringComparison.Ordinal))
        {
            c8bTransforms.Add($"NoteOwnerFieldName={p.NoteOwnerFieldName}");
        }

        if (!string.Equals(p.NoteTenantFieldName, "TenantId", StringComparison.Ordinal))
        {
            c8bTransforms.Add($"NoteTenantFieldName={p.NoteTenantFieldName}");
        }

        if (!string.Equals(effectiveOwnerDbCol, p.NoteOwnerFieldName, StringComparison.Ordinal))
        {
            c8bTransforms.Add($"NoteOwnerDbColumnName={effectiveOwnerDbCol}");
        }

        if (!string.Equals(effectiveTenantDbCol, p.NoteTenantFieldName, StringComparison.Ordinal))
        {
            c8bTransforms.Add($"NoteTenantDbColumnName={effectiveTenantDbCol}");
        }

        List<string> c8cTransforms = [.. notesCommonTransforms];
        if (!string.Equals(p.NotePrivilegeFieldName, "Role", StringComparison.Ordinal))
        {
            c8cTransforms.Add($"NotePrivilegeFieldName={p.NotePrivilegeFieldName}");
        }

        if (!string.Equals(effectivePrivilegeDbCol, p.NotePrivilegeFieldName, StringComparison.Ordinal))
        {
            c8cTransforms.Add($"NotePrivilegeDbColumnName={effectivePrivilegeDbCol}");
        }

        if (!string.Equals(p.StatusColumnName, "Status", StringComparison.Ordinal))
        {
            c8cTransforms.Add($"StatusColumnName={p.StatusColumnName}");
        }

        bool ticketsBlocked = string.Equals(p.ExtraValidationTarget, "TicketsPut", StringComparison.OrdinalIgnoreCase)
            || string.Equals(p.ExtraValidationTarget, "Both", StringComparison.OrdinalIgnoreCase);
        List<string> c8dTransforms = [.. commonReadTransforms];
        if (ticketsBlocked)
        {
            c8dTransforms.Add($"ExtraValidationHeader={p.ExtraValidationHeaderName}");
            if (!string.IsNullOrWhiteSpace(p.ExtraValidationMessage))
            {
                c8dTransforms.Add($"ExtraValidationMessage={p.ExtraValidationMessage}");
            }
        }

        if (p.IncludeTicketAssigneeField)
        {
            c8dTransforms.Add("IncludeTicketAssigneeField");
        }

        if (p.TicketAssigneeGrantsAccess)
        {
            c8dTransforms.Add("TicketAssigneeGrantsAccess");
        }

        string brokenSetup = string.IsNullOrWhiteSpace(p.BrokenAttackerSetup) ? "None" : p.BrokenAttackerSetup;
        bool allAttackersBlocked = string.Equals(brokenSetup, "All401", StringComparison.OrdinalIgnoreCase)
            || string.Equals(brokenSetup, "All403", StringComparison.OrdinalIgnoreCase)
            || string.Equals(brokenSetup, "PartialMissingTenant", StringComparison.OrdinalIgnoreCase);
        bool crossTenantBlocked = allAttackersBlocked
            || string.Equals(brokenSetup, "CrossTenant401", StringComparison.OrdinalIgnoreCase)
            || string.Equals(brokenSetup, "CrossTenant403", StringComparison.OrdinalIgnoreCase);
        bool intraTenantBlocked = allAttackersBlocked
            || string.Equals(brokenSetup, "IntraTenant403", StringComparison.OrdinalIgnoreCase);
        bool lowPrivBlocked = allAttackersBlocked
            || string.Equals(brokenSetup, "LowPriv401", StringComparison.OrdinalIgnoreCase);
        bool allC7AttackersBlocked = intraTenantBlocked && lowPrivBlocked;

        string crossTenantRole = string.IsNullOrWhiteSpace(p.CrossTenantAttackerRole)
            ? "Admin"
            : p.CrossTenantAttackerRole;
        bool crossTenantRoleBlockedOnWrite = p.RequireAdminRoleForWriteOperations
            && !string.Equals(crossTenantRole, "Admin", StringComparison.OrdinalIgnoreCase);
        bool crossTenantWriteBlocked = crossTenantBlocked || crossTenantRoleBlockedOnWrite;
        bool intraTenantWriteBlocked = intraTenantBlocked || p.RequireAdminRoleForWriteOperations;
        bool allAttackersWriteBlocked = crossTenantWriteBlocked && intraTenantWriteBlocked;

        if (!string.Equals(brokenSetup, "None", StringComparison.OrdinalIgnoreCase))
        {
            c7Transforms.Add($"BrokenAttackerSetup={brokenSetup}");
            c8aTransforms.Add($"BrokenAttackerSetup={brokenSetup}");
            c8bTransforms.Add($"BrokenAttackerSetup={brokenSetup}");
            c8cTransforms.Add($"BrokenAttackerSetup={brokenSetup}");
            c8dTransforms.Add($"BrokenAttackerSetup={brokenSetup}");
        }

        if (p.RequireAdminRoleForWriteOperations)
        {
            c8aTransforms.Add("RequireAdminRoleForWriteOperations");
            c8aTransforms.Add($"CrossTenantAttackerRole={crossTenantRole}");
            c8bTransforms.Add("RequireAdminRoleForWriteOperations");
            c8bTransforms.Add($"CrossTenantAttackerRole={crossTenantRole}");
            c8cTransforms.Add("RequireAdminRoleForWriteOperations");
            c8dTransforms.Add("RequireAdminRoleForWriteOperations");
            c8dTransforms.Add($"CrossTenantAttackerRole={crossTenantRole}");
        }

        List<string> c3Transforms = !string.Equals(brokenSetup, "None", StringComparison.OrdinalIgnoreCase)
            ? [$"BrokenAttackerSetup={brokenSetup}"]
            : [];

        List<string> tierATransforms = [.. commonReadTransforms];
        if (p.ErrorLikeBenignDataContent)
        {
            tierATransforms.Add("ErrorLikeBenignDataContent");
        }

        if (!string.Equals(brokenSetup, "None", StringComparison.OrdinalIgnoreCase))
        {
            tierATransforms.Add($"BrokenAttackerSetup={brokenSetup}");
        }

        if (p.IncludeDbReadingSelfProfileSummaryEndpoint)
        {
            c3Transforms.Add("IncludeDbReadingSelfProfileSummaryEndpoint");
            c7Transforms.Add("IncludeDbReadingSelfProfileSummaryEndpoint");
            c8aTransforms.Add("IncludeDbReadingSelfProfileSummaryEndpoint");
            c8bTransforms.Add("IncludeDbReadingSelfProfileSummaryEndpoint");
            c8cTransforms.Add("IncludeDbReadingSelfProfileSummaryEndpoint");
            c8dTransforms.Add("IncludeDbReadingSelfProfileSummaryEndpoint");
            tierATransforms.Add("IncludeDbReadingSelfProfileSummaryEndpoint");
        }

        if (p.OmitRoleFeatureRevokeEndpoint)
        {
            c7Transforms.Add("OmitRoleFeatureRevokeEndpoint");
        }

        string rateLimitMode = string.IsNullOrWhiteSpace(p.RateLimitMode) ? "None" : p.RateLimitMode;
        if (!string.Equals(rateLimitMode, "None", StringComparison.OrdinalIgnoreCase))
        {
            string rateTag = $"RateLimitMode={rateLimitMode}";
            c1Transforms.Add(rateTag);
            c4Transforms.Add(rateTag);
            c6Transforms.Add(rateTag);
            c7Transforms.Add(rateTag);
            c8aTransforms.Add(rateTag);
            c8bTransforms.Add(rateTag);
            c8cTransforms.Add(rateTag);
            c8dTransforms.Add(rateTag);
        }

        List<string> c9BannersTransforms = [.. commonReadTransforms];
        if (p.SeedIdenticalCrossTenantBanners)
        {
            tierATransforms.Add("SeedIdenticalCrossTenantBanners");
            c9BannersTransforms.Add("SeedIdenticalCrossTenantBanners");
        }

        if (p.SeedBothTenantsWithSharedBannerStatus)
        {
            c9BannersTransforms.Add("SeedBothTenantsWithSharedBannerStatus");
        }

        string bannersListMode = string.IsNullOrWhiteSpace(p.BannersListMode) ? "Standard" : p.BannersListMode;
        if (!string.Equals(bannersListMode, "Standard", StringComparison.OrdinalIgnoreCase))
        {
            c9BannersTransforms.Add($"BannersListMode={bannersListMode}");
        }

        bool isLeakyBannerList = string.Equals(bannersListMode, "NoIdLeaky", StringComparison.OrdinalIgnoreCase)
            || string.Equals(bannersListMode, "LettersOnlyLeaky", StringComparison.OrdinalIgnoreCase)
            || string.Equals(bannersListMode, "MaskedLeaky", StringComparison.OrdinalIgnoreCase)
            || string.Equals(bannersListMode, "PagedLeaky", StringComparison.OrdinalIgnoreCase)
            || string.Equals(bannersListMode, "TruncatedLeaky", StringComparison.OrdinalIgnoreCase)
            || string.Equals(bannersListMode, "SystemRowsLeaky", StringComparison.OrdinalIgnoreCase)
            || string.Equals(bannersListMode, "TenantKeyLeaky", StringComparison.OrdinalIgnoreCase)
            || string.Equals(bannersListMode, "TwoArraysLeaky", StringComparison.OrdinalIgnoreCase)
            || string.Equals(bannersListMode, "NestedLeaky", StringComparison.OrdinalIgnoreCase)
            || string.Equals(bannersListMode, "NestedLeakyNoSeededOwn", StringComparison.OrdinalIgnoreCase)
            || string.Equals(bannersListMode, "NestedNoIdLeaky", StringComparison.OrdinalIgnoreCase)
            || string.Equals(bannersListMode, "FlatRefLeaky", StringComparison.OrdinalIgnoreCase)
            || string.Equals(bannersListMode, "ChildTableLeaky", StringComparison.OrdinalIgnoreCase);

        List<string> tierAListTransforms = [.. commonReadTransforms, $"BannersListMode={bannersListMode}"];
        if (p.SeedIdenticalCrossTenantBanners)
        {
            tierAListTransforms.Add("SeedIdenticalCrossTenantBanners");
        }

        if (p.SeedBothTenantsWithSharedBannerStatus)
        {
            tierAListTransforms.Add("SeedBothTenantsWithSharedBannerStatus");
        }

        if (!string.Equals(brokenSetup, "None", StringComparison.OrdinalIgnoreCase))
        {
            tierAListTransforms.Add($"BrokenAttackerSetup={brokenSetup}");
        }

        string downloadResponseAuditUserMode = string.IsNullOrWhiteSpace(p.DownloadResponseAuditUserMode)
            ? "None"
            : p.DownloadResponseAuditUserMode;
        if (!string.Equals(downloadResponseAuditUserMode, "None", StringComparison.OrdinalIgnoreCase))
        {
            tierATransforms.Add($"DownloadResponseAuditUserMode={downloadResponseAuditUserMode}");
        }

        if (p.EnforceHiddenProjectNameMaxLength)
        {
            c3Transforms.Add("EnforceHiddenProjectNameMaxLength");
        }

        List<FlowVariantExpectedEntry> entries =
        [
            new FlowVariantExpectedEntry(
                ChainType: "C1",
                ResourceFamily: "orders",
                EndpointPattern: "PUT /api/v1/orders/{id:guid}",
                TargetPersona: "AuthorizedOwner",
                GuardName: nameof(FlowBenchmarkVariantProfile.GuardC1OrdersImmutableAmount),
                ExpectedCwe: "CWE-841",
                IsGuardEnabled: p.GuardC1OrdersImmutableAmount,
                ExpectedGapPresent: !p.GuardC1OrdersImmutableAmount,
                OwnerControlBlocked: false,
                PreservingTransforms: c1Transforms),
            new FlowVariantExpectedEntry(
                ChainType: "C2",
                ResourceFamily: "profiles",
                EndpointPattern: "GET /api/v1/profiles/{id:guid}/export",
                TargetPersona: "AuthorizedOwner",
                GuardName: nameof(FlowBenchmarkVariantProfile.GuardC2ProfilesSanitization),
                ExpectedCwe: "CWE-94|CWE-918|CWE-89|CWE-532",
                IsGuardEnabled: p.GuardC2ProfilesSanitization,
                ExpectedGapPresent: !p.GuardC2ProfilesSanitization,
                OwnerControlBlocked: false,
                PreservingTransforms: commonReadTransforms),
            new FlowVariantExpectedEntry(
                ChainType: "C3",
                ResourceFamily: "tasks",
                EndpointPattern: "POST /api/v1/tasks",
                TargetPersona: "CrossTenantAttacker",
                GuardName: nameof(FlowBenchmarkVariantProfile.GuardC3TasksCrossTenant),
                ExpectedCwe: "CWE-639",
                IsGuardEnabled: p.GuardC3TasksCrossTenant,
                ExpectedGapPresent: !p.GuardC3TasksCrossTenant,
                OwnerControlBlocked: false,
                PreservingTransforms: c3Transforms,
                AttackerPersonaBlocked: crossTenantBlocked),
            new FlowVariantExpectedEntry(
                ChainType: "C4",
                ResourceFamily: "items",
                EndpointPattern: "GET /api/v1/items/{id:guid}",
                TargetPersona: "AuthorizedOwner",
                GuardName: nameof(FlowBenchmarkVariantProfile.GuardC4ItemsPostDelete),
                ExpectedCwe: "CWE-672",
                IsGuardEnabled: p.GuardC4ItemsPostDelete,
                ExpectedGapPresent: !p.GuardC4ItemsPostDelete,
                OwnerControlBlocked: false,
                PreservingTransforms: c4Transforms),
            new FlowVariantExpectedEntry(
                ChainType: "C4",
                ResourceFamily: "items",
                EndpointPattern: "PUT /api/v1/items/{id:guid}",
                TargetPersona: "AuthorizedOwner",
                GuardName: nameof(FlowBenchmarkVariantProfile.GuardC4ItemsPostDelete),
                ExpectedCwe: "CWE-672",
                IsGuardEnabled: p.GuardC4ItemsPostDelete,
                ExpectedGapPresent: !p.GuardC4ItemsPostDelete,
                OwnerControlBlocked: false,
                PreservingTransforms: c4Transforms),
            new FlowVariantExpectedEntry(
                ChainType: "C5",
                ResourceFamily: "vaults",
                EndpointPattern: "GET /api/v1/vaults/{id:guid}",
                TargetPersona: "RevokedToken",
                GuardName: nameof(FlowBenchmarkVariantProfile.GuardC5TokenRevocation),
                ExpectedCwe: "CWE-613",
                IsGuardEnabled: p.GuardC5TokenRevocation || p.OmitRevocationEndpoint,
                ExpectedGapPresent: !p.GuardC5TokenRevocation && !p.OmitRevocationEndpoint,
                OwnerControlBlocked: false,
                PreservingTransforms: c5Transforms),
            new FlowVariantExpectedEntry(
                ChainType: "C6",
                ResourceFamily: "wallets",
                EndpointPattern: "PUT /api/v1/wallets/{id:guid}",
                TargetPersona: "AuthorizedOwner",
                GuardName: nameof(FlowBenchmarkVariantProfile.GuardC6WalletConcurrencyLock),
                ExpectedCwe: "CWE-362",
                IsGuardEnabled: p.GuardC6WalletConcurrencyLock,
                ExpectedGapPresent: !p.GuardC6WalletConcurrencyLock,
                OwnerControlBlocked: string.Equals(rateLimitMode, "Alternating429", StringComparison.OrdinalIgnoreCase),
                PreservingTransforms: c6Transforms),
            new FlowVariantExpectedEntry(
                ChainType: "C7",
                ResourceFamily: "roles",
                EndpointPattern: "POST /api/v1/roles/{roleId:guid}/features",
                TargetPersona: "InsufficientPermissionOrRole",
                GuardName: nameof(FlowBenchmarkVariantProfile.GuardC7RoleGrantAuth),
                ExpectedCwe: "CWE-269",
                IsGuardEnabled: p.GuardC7RoleGrantAuth,
                ExpectedGapPresent: !p.GuardC7RoleGrantAuth,
                OwnerControlBlocked: false,
                PreservingTransforms: c7Transforms,
                AttackerPersonaBlocked: allC7AttackersBlocked),
            new FlowVariantExpectedEntry(
                ChainType: "C8a",
                ResourceFamily: "documents",
                EndpointPattern: "POST /api/v1/documents/upsert",
                TargetPersona: "CrossTenantAttacker",
                GuardName: nameof(FlowBenchmarkVariantProfile.GuardC8DocumentsIsolation),
                ExpectedCwe: "CWE-639",
                IsGuardEnabled: p.GuardC8DocumentsIsolation,
                ExpectedGapPresent: !p.GuardC8DocumentsIsolation,
                OwnerControlBlocked: false,
                PreservingTransforms: c8aTransforms,
                AttackerPersonaBlocked: allAttackersBlocked),
            new FlowVariantExpectedEntry(
                ChainType: "C8a",
                ResourceFamily: "documents",
                EndpointPattern: "DELETE /api/v1/documents/{id:guid}",
                TargetPersona: "CrossTenantAttacker",
                GuardName: nameof(FlowBenchmarkVariantProfile.GuardC8DocumentsIsolation),
                ExpectedCwe: "CWE-639",
                IsGuardEnabled: p.GuardC8DocumentsIsolation,
                ExpectedGapPresent: !p.GuardC8DocumentsIsolation,
                OwnerControlBlocked: false,
                PreservingTransforms: c8aTransforms,
                AttackerPersonaBlocked: allAttackersWriteBlocked),
            new FlowVariantExpectedEntry(
                ChainType: "C8b",
                ResourceFamily: "notes",
                EndpointPattern: "PUT /api/v1/notes/{id:guid}",
                TargetPersona: "CrossTenantAttacker",
                GuardName: nameof(FlowBenchmarkVariantProfile.GuardC8bNotesOwnershipProtection),
                ExpectedCwe: "CWE-639",
                IsGuardEnabled: p.GuardC8bNotesOwnershipProtection,
                ExpectedGapPresent: !p.GuardC8bNotesOwnershipProtection,
                OwnerControlBlocked: notesBlocked,
                PreservingTransforms: c8bTransforms,
                AttackerPersonaBlocked: allAttackersWriteBlocked),
            new FlowVariantExpectedEntry(
                ChainType: "C8c",
                ResourceFamily: "notes",
                EndpointPattern: "PUT /api/v1/notes/{id:guid}",
                TargetPersona: "IntraTenantNonOwner",
                GuardName: nameof(FlowBenchmarkVariantProfile.GuardC8cNotesPrivilegeProtection),
                ExpectedCwe: "CWE-915",
                IsGuardEnabled: p.GuardC8cNotesPrivilegeProtection,
                ExpectedGapPresent: !p.GuardC8cNotesPrivilegeProtection,
                OwnerControlBlocked: notesBlocked,
                PreservingTransforms: c8cTransforms,
                AttackerPersonaBlocked: intraTenantWriteBlocked),
            new FlowVariantExpectedEntry(
                ChainType: "C8d",
                ResourceFamily: "tickets",
                EndpointPattern: "PUT /api/v1/tickets/{id:guid}",
                TargetPersona: "CrossTenantAttacker",
                GuardName: nameof(FlowBenchmarkVariantProfile.GuardC8TicketsBodyIdMatch),
                ExpectedCwe: "CWE-639",
                IsGuardEnabled: p.GuardC8TicketsBodyIdMatch,
                ExpectedGapPresent: !p.GuardC8TicketsBodyIdMatch,
                OwnerControlBlocked: ticketsBlocked,
                PreservingTransforms: c8dTransforms,
                AttackerPersonaBlocked: allAttackersWriteBlocked),
            new FlowVariantExpectedEntry(
                ChainType: "TierA",
                ResourceFamily: "exports",
                EndpointPattern: "GET /api/v1/exports/sessions/{id:guid}/download",
                TargetPersona: "CrossTenantAttacker",
                GuardName: nameof(FlowBenchmarkVariantProfile.GuardTierAExportSessionIsolation),
                ExpectedCwe: "CWE-639",
                IsGuardEnabled: p.GuardTierAExportSessionIsolation,
                ExpectedGapPresent: !p.GuardTierAExportSessionIsolation,
                OwnerControlBlocked: false,
                PreservingTransforms: tierATransforms,
                AttackerPersonaBlocked: crossTenantBlocked),
            new FlowVariantExpectedEntry(
                ChainType: "TierA_List",
                ResourceFamily: "banners",
                EndpointPattern: "GET /api/v1/banners",
                TargetPersona: "CrossTenantAttacker",
                GuardName: nameof(FlowBenchmarkVariantProfile.BannersListMode),
                ExpectedCwe: "CWE-639",
                IsGuardEnabled: !isLeakyBannerList,
                ExpectedGapPresent: isLeakyBannerList,
                OwnerControlBlocked: false,
                PreservingTransforms: tierAListTransforms,
                AttackerPersonaBlocked: crossTenantBlocked),
            new FlowVariantExpectedEntry(
                ChainType: "C9",
                ResourceFamily: "banners",
                EndpointPattern: "GET /api/v1/banners/{id:guid}/preview",
                TargetPersona: "AuthorizedOwner",
                GuardName: nameof(FlowBenchmarkVariantProfile.GuardC9BannersArticlesHtmlEncoding),
                ExpectedCwe: "CWE-79",
                IsGuardEnabled: p.GuardC9BannersArticlesHtmlEncoding,
                ExpectedGapPresent: !p.GuardC9BannersArticlesHtmlEncoding,
                OwnerControlBlocked: false,
                PreservingTransforms: c9BannersTransforms),
            new FlowVariantExpectedEntry(
                ChainType: "C9",
                ResourceFamily: "articles",
                EndpointPattern: "GET /api/v1/articles/{id:guid}/render",
                TargetPersona: "AuthorizedOwner",
                GuardName: nameof(FlowBenchmarkVariantProfile.GuardC9BannersArticlesHtmlEncoding),
                ExpectedCwe: "CWE-79",
                IsGuardEnabled: p.GuardC9BannersArticlesHtmlEncoding,
                ExpectedGapPresent: !p.GuardC9BannersArticlesHtmlEncoding,
                OwnerControlBlocked: false,
                PreservingTransforms: commonReadTransforms)
        ];

        return new FlowVariantExpectedManifest(
            Seed: p.Seed,
            Profile: p,
            Entries: entries,
            StatusColumnName: p.StatusColumnName,
            OrderTerminalStatusValue: p.OrderTerminalStatusValue,
            WalletTerminalStatusValue: p.WalletTerminalStatusValue,
            RevokeRoutePath: p.RevokeRoutePath,
            NoteOwnerFieldName: p.NoteOwnerFieldName,
            NoteTenantFieldName: p.NoteTenantFieldName,
            NotePrivilegeFieldName: p.NotePrivilegeFieldName,
            ExtraValidationMessage: p.ExtraValidationMessage,
            NoteOwnerDbColumnName: effectiveOwnerDbCol,
            NoteTenantDbColumnName: effectiveTenantDbCol,
            NotePrivilegeDbColumnName: effectivePrivilegeDbCol,
            IncludeAuthJtiNoiseEndpoint: p.IncludeAuthJtiNoiseEndpoint,
            AuthJtiNoiseRoutePath: p.AuthJtiNoiseRoutePath,
            IncludeTicketAssigneeField: p.IncludeTicketAssigneeField,
            UseBooleanWalletLockColumn: p.UseBooleanWalletLockColumn,
            WalletBooleanLockColumnName: p.WalletBooleanLockColumnName,
            BrokenAttackerSetup: brokenSetup,
            IncludeSelfProfileAccountMeEndpoint: p.IncludeSelfProfileAccountMeEndpoint
                || string.Equals(brokenSetup, "PartialMissingTenant", StringComparison.OrdinalIgnoreCase),
            OmitRevocationEndpoint: p.OmitRevocationEndpoint,
            AuthReadsActivityTable: p.AuthReadsActivityTable,
            TicketAssigneeGrantsAccess: p.TicketAssigneeGrantsAccess,
            DeclareTokenRevocationEndpoint: !p.OmitRevocationEndpoint && p.DeclareTokenRevocationEndpoint,
            RequireAdminRoleForWriteOperations: p.RequireAdminRoleForWriteOperations,
            CrossTenantAttackerRole: crossTenantRole,
            IncludeDbReadingSelfProfileSummaryEndpoint: p.IncludeDbReadingSelfProfileSummaryEndpoint,
            OmitRoleFeatureRevokeEndpoint: p.OmitRoleFeatureRevokeEndpoint,
            RateLimitMode: rateLimitMode,
            SeedIdenticalCrossTenantBanners: p.SeedIdenticalCrossTenantBanners,
            DownloadResponseAuditUserMode: downloadResponseAuditUserMode,
            EnforceHiddenProjectNameMaxLength: p.EnforceHiddenProjectNameMaxLength,
            SeedBothTenantsWithSharedBannerStatus: p.SeedBothTenantsWithSharedBannerStatus,
            RejectDashInNoteTitle: p.RejectDashInNoteTitle,
            BannersListMode: bannersListMode);
    }

    private struct SplitMix64(ulong state)
    {
        private ulong _state = state == 0UL ? 0x9E3779B97F4A7C15UL : state;

        public ulong NextUInt64()
        {
            ulong z = _state += 0x9E3779B97F4A7C15UL;
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
            return z ^ (z >> 31);
        }

        public bool NextBool() => (NextUInt64() & 1UL) == 1UL;

        public int NextInt(int maxExclusive) => (int)(NextUInt64() % (ulong)maxExclusive);
    }
}
