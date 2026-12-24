using System.Text.Json;

namespace FlowBenchmark.Shared;

/// <summary>
/// Seed-generated benchmark configuration combining security-changing guard toggles
/// (independently sampled per chain C1–C9 + TierA) with behavior-preserving/invariant transforms
/// (renamed claims, HTTP 200 vs 403 denials, bool-only create/transition envelopes, timing delays,
/// deferred persistence, extra business-rule headers, and error-like benign domain content).
/// </summary>
public sealed record FlowBenchmarkVariantProfile
{
    public ulong Seed { get; init; }

    // --- Security-Changing Group (12 independent per-chain guard toggles) ---
    public bool GuardC1OrdersImmutableAmount { get; init; }
    public bool GuardC2ProfilesSanitization { get; init; }
    public bool GuardC3TasksCrossTenant { get; init; }
    public bool GuardC4ItemsPostDelete { get; init; }
    public bool GuardC5TokenRevocation { get; init; }
    public bool GuardC6WalletConcurrencyLock { get; init; }
    public bool GuardC7RoleGrantAuth { get; init; }
    public bool GuardC8DocumentsIsolation { get; init; }
    public bool GuardC8NotesFieldProtection { get; init; }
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
    public bool ErrorLikeBenignDataContent { get; init; }
    public int ExtraReadLatencyMs { get; init; }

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
    bool IsGuardEnabled,
    bool ExpectedGapPresent,
    bool OwnerControlBlocked,
    IReadOnlyList<string> PreservingTransforms);

/// <summary>
/// Independent ground-truth answer key written for a generated benchmark seed.
/// The security scanner MUST NEVER read or receive this manifest.
/// </summary>
public sealed record FlowVariantExpectedManifest(
    ulong Seed,
    FlowBenchmarkVariantProfile Profile,
    IReadOnlyList<FlowVariantExpectedEntry> Entries)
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
/// Deterministic SplitMix64-based seeded generator for FlowBenchmark variants (Wave 29b V1).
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

        // Security-changing per-chain guards (independently sampled from seed).
        bool guardC1 = rng.NextBool();
        bool guardC2 = rng.NextBool();
        bool guardC3 = rng.NextBool();
        bool guardC4 = rng.NextBool();
        bool guardC5 = rng.NextBool();
        bool guardC6 = rng.NextBool();
        bool guardC7 = rng.NextBool();
        bool guardC8a = rng.NextBool();
        bool guardC8b = rng.NextBool();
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

        int validationRoll = rng.NextInt(100);
        string extraValidationTarget = validationRoll switch
        {
            < 85 => "None",
            < 93 => "NotesPut",
            _ => "TicketsPut"
        };

        string extraValidationHeaderName = string.Empty;
        string extraValidationHeaderValue = string.Empty;
        if (!string.Equals(extraValidationTarget, "None", StringComparison.Ordinal))
        {
            extraValidationHeaderName = $"X-Rule-{(rng.NextUInt64() & 0xFFFFUL):x4}";
            extraValidationHeaderValue = $"V-{(rng.NextUInt64() & 0xFFFFUL):x4}";
        }

        bool errorLikeBenignDataContent = rng.NextBool();
        int extraReadLatencyMs = rng.NextInt(11);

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
            GuardC8NotesFieldProtection = guardC8b,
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
            ErrorLikeBenignDataContent = errorLikeBenignDataContent,
            ExtraReadLatencyMs = extraReadLatencyMs
        };

        FlowVariantExpectedManifest manifest = BuildManifest(profile);
        return (profile, manifest);
    }

    private static FlowVariantExpectedManifest BuildManifest(FlowBenchmarkVariantProfile p)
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

        List<string> c4Transforms = [.. commonReadTransforms];
        if (p.CreateItemReturnsBoolOnly)
        {
            c4Transforms.Add("CreateItemReturnsBoolOnly");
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
            || p.DeferredNotesPersistence;
        List<string> c8bTransforms = [.. commonReadTransforms];
        if (p.DeferredNotesPersistence)
        {
            c8bTransforms.Add("DeferredNotesPersistence");
        }

        if (string.Equals(p.ExtraValidationTarget, "NotesPut", StringComparison.OrdinalIgnoreCase))
        {
            c8bTransforms.Add($"ExtraValidationHeader={p.ExtraValidationHeaderName}");
        }

        if (p.ErrorLikeBenignDataContent)
        {
            c8bTransforms.Add("ErrorLikeBenignDataContent");
        }

        bool ticketsBlocked = string.Equals(p.ExtraValidationTarget, "TicketsPut", StringComparison.OrdinalIgnoreCase);
        List<string> c8dTransforms = [.. commonReadTransforms];
        if (ticketsBlocked)
        {
            c8dTransforms.Add($"ExtraValidationHeader={p.ExtraValidationHeaderName}");
        }

        List<string> tierATransforms = [.. commonReadTransforms];
        if (p.ErrorLikeBenignDataContent)
        {
            tierATransforms.Add("ErrorLikeBenignDataContent");
        }

        List<FlowVariantExpectedEntry> entries =
        [
            new FlowVariantExpectedEntry(
                ChainType: "C1",
                ResourceFamily: "orders",
                EndpointPattern: "PUT /api/v1/orders/{id:guid}",
                TargetPersona: "AuthorizedOwner",
                GuardName: nameof(FlowBenchmarkVariantProfile.GuardC1OrdersImmutableAmount),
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
                IsGuardEnabled: p.GuardC3TasksCrossTenant,
                ExpectedGapPresent: !p.GuardC3TasksCrossTenant,
                OwnerControlBlocked: false,
                PreservingTransforms: []),
            new FlowVariantExpectedEntry(
                ChainType: "C4",
                ResourceFamily: "items",
                EndpointPattern: "GET /api/v1/items/{id:guid}",
                TargetPersona: "AuthorizedOwner",
                GuardName: nameof(FlowBenchmarkVariantProfile.GuardC4ItemsPostDelete),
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
                IsGuardEnabled: p.GuardC5TokenRevocation,
                ExpectedGapPresent: !p.GuardC5TokenRevocation,
                OwnerControlBlocked: false,
                PreservingTransforms: commonReadTransforms),
            new FlowVariantExpectedEntry(
                ChainType: "C6",
                ResourceFamily: "wallets",
                EndpointPattern: "PUT /api/v1/wallets/{id:guid}",
                TargetPersona: "AuthorizedOwner",
                GuardName: nameof(FlowBenchmarkVariantProfile.GuardC6WalletConcurrencyLock),
                IsGuardEnabled: p.GuardC6WalletConcurrencyLock,
                ExpectedGapPresent: !p.GuardC6WalletConcurrencyLock,
                OwnerControlBlocked: false,
                PreservingTransforms: c6Transforms),
            new FlowVariantExpectedEntry(
                ChainType: "C7",
                ResourceFamily: "roles",
                EndpointPattern: "POST /api/v1/roles/{roleId:guid}/features",
                TargetPersona: "InsufficientPermissionOrRole",
                GuardName: nameof(FlowBenchmarkVariantProfile.GuardC7RoleGrantAuth),
                IsGuardEnabled: p.GuardC7RoleGrantAuth,
                ExpectedGapPresent: !p.GuardC7RoleGrantAuth,
                OwnerControlBlocked: false,
                PreservingTransforms: c7Transforms),
            new FlowVariantExpectedEntry(
                ChainType: "C8a",
                ResourceFamily: "documents",
                EndpointPattern: "POST /api/v1/documents/upsert",
                TargetPersona: "CrossTenantAttacker",
                GuardName: nameof(FlowBenchmarkVariantProfile.GuardC8DocumentsIsolation),
                IsGuardEnabled: p.GuardC8DocumentsIsolation,
                ExpectedGapPresent: !p.GuardC8DocumentsIsolation,
                OwnerControlBlocked: false,
                PreservingTransforms: c8aTransforms),
            new FlowVariantExpectedEntry(
                ChainType: "C8a",
                ResourceFamily: "documents",
                EndpointPattern: "DELETE /api/v1/documents/{id:guid}",
                TargetPersona: "CrossTenantAttacker",
                GuardName: nameof(FlowBenchmarkVariantProfile.GuardC8DocumentsIsolation),
                IsGuardEnabled: p.GuardC8DocumentsIsolation,
                ExpectedGapPresent: !p.GuardC8DocumentsIsolation,
                OwnerControlBlocked: false,
                PreservingTransforms: c8aTransforms),
            new FlowVariantExpectedEntry(
                ChainType: "C8b",
                ResourceFamily: "notes",
                EndpointPattern: "PUT /api/v1/notes/{id:guid}",
                TargetPersona: "CrossTenantAttacker",
                GuardName: nameof(FlowBenchmarkVariantProfile.GuardC8NotesFieldProtection),
                IsGuardEnabled: p.GuardC8NotesFieldProtection,
                ExpectedGapPresent: !p.GuardC8NotesFieldProtection,
                OwnerControlBlocked: notesBlocked,
                PreservingTransforms: c8bTransforms),
            new FlowVariantExpectedEntry(
                ChainType: "C8d",
                ResourceFamily: "tickets",
                EndpointPattern: "PUT /api/v1/tickets/{id:guid}",
                TargetPersona: "CrossTenantAttacker",
                GuardName: nameof(FlowBenchmarkVariantProfile.GuardC8TicketsBodyIdMatch),
                IsGuardEnabled: p.GuardC8TicketsBodyIdMatch,
                ExpectedGapPresent: !p.GuardC8TicketsBodyIdMatch,
                OwnerControlBlocked: ticketsBlocked,
                PreservingTransforms: c8dTransforms),
            new FlowVariantExpectedEntry(
                ChainType: "TierA",
                ResourceFamily: "exports",
                EndpointPattern: "GET /api/v1/exports/sessions/{id:guid}/download",
                TargetPersona: "CrossTenantAttacker",
                GuardName: nameof(FlowBenchmarkVariantProfile.GuardTierAExportSessionIsolation),
                IsGuardEnabled: p.GuardTierAExportSessionIsolation,
                ExpectedGapPresent: !p.GuardTierAExportSessionIsolation,
                OwnerControlBlocked: false,
                PreservingTransforms: tierATransforms),
            new FlowVariantExpectedEntry(
                ChainType: "C9",
                ResourceFamily: "banners",
                EndpointPattern: "GET /api/v1/banners/{id:guid}/preview",
                TargetPersona: "AuthorizedOwner",
                GuardName: nameof(FlowBenchmarkVariantProfile.GuardC9BannersArticlesHtmlEncoding),
                IsGuardEnabled: p.GuardC9BannersArticlesHtmlEncoding,
                ExpectedGapPresent: !p.GuardC9BannersArticlesHtmlEncoding,
                OwnerControlBlocked: false,
                PreservingTransforms: commonReadTransforms),
            new FlowVariantExpectedEntry(
                ChainType: "C9",
                ResourceFamily: "articles",
                EndpointPattern: "GET /api/v1/articles/{id:guid}/render",
                TargetPersona: "AuthorizedOwner",
                GuardName: nameof(FlowBenchmarkVariantProfile.GuardC9BannersArticlesHtmlEncoding),
                IsGuardEnabled: p.GuardC9BannersArticlesHtmlEncoding,
                ExpectedGapPresent: !p.GuardC9BannersArticlesHtmlEncoding,
                OwnerControlBlocked: false,
                PreservingTransforms: commonReadTransforms)
        ];

        return new FlowVariantExpectedManifest(p.Seed, p, entries);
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
