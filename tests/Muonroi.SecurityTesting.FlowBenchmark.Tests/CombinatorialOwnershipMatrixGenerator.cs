using System.Text.Json;

namespace Muonroi.SecurityTesting.FlowBenchmark.Tests;

/// <summary>
/// Orthogonal axis 1: how (or whether) an entity expresses tenant ownership in its EF Core schema.
/// Note: <c>LogicalRefNoFk</c> (J7) is explicitly deferred to <c>alpha.33</c> per Reviewer addendum 29u §4,
/// keeping the five <c>alpha.32</c> in-scope ownership models clean and exact.
/// </summary>
public enum OwnershipModelAxis
{
    /// <summary>Entity carries standard <c>TenantId</c> discriminator column.</summary>
    DirectTenantStandard = 0,

    /// <summary>Entity carries custom-named tenant discriminator column <c>SiteCode</c> (no <c>TenantId</c> column).</summary>
    DirectTenantRenamed = 1,

    /// <summary>Entity has no tenant column; carries a required FK to a tenant-scoped parent (<c>Folder</c> or <c>Workspace</c>).</summary>
    RequiredParentFk = 2,

    /// <summary>Entity has no tenant column; carries only an audit FK (<c>CreatedById -&gt; MatrixActorAccount.TenantId</c>).</summary>
    AuditOnlyFk = 3,

    /// <summary>Shared global catalog with no tenant column and no FK to any tenant-scoped table.</summary>
    NoTenantSharedCatalog = 4
}

/// <summary>
/// Orthogonal axis 2: target API operation under test (always paired with <c>POST /api/matrix-items</c> producer).
/// </summary>
public enum OperationAxis
{
    /// <summary><c>GET /api/matrix-items</c> collection list endpoint.</summary>
    ReadList = 0,

    /// <summary><c>GET /api/matrix-items/{id}</c> single-item read endpoint.</summary>
    ReadById = 1,

    /// <summary><c>PUT /api/matrix-items/{id}</c> update endpoint.</summary>
    WritePut = 2,

    /// <summary><c>DELETE /api/matrix-items/{id}</c> delete endpoint.</summary>
    WriteDelete = 3
}

/// <summary>
/// Orthogonal axis 3: who authored rows across tenants (causes J2 to emerge naturally on shared operators).
/// </summary>
public enum RowCreatorAxis
{
    /// <summary>Each tenant's rows carry that tenant's own user identifier.</summary>
    DistinctPerTenantUser = 0,

    /// <summary>All tenants' rows carry the same shared operator GUID in audit creator fields.</summary>
    SharedOperator = 1
}

/// <summary>
/// Orthogonal axis 4: structural/audit foreign-key nullability and population state (causes J3 to emerge naturally).
/// </summary>
public enum FkStateAxis
{
    /// <summary>Entity model has no parent or audit foreign key.</summary>
    NotApplicable = 0,

    /// <summary>Nullable audit FK (<c>Guid? CreatedById</c>) left <see langword="null"/> on rows (J3 AUDITNULL).</summary>
    NullableAndNull = 1,

    /// <summary>Nullable audit FK (<c>Guid? CreatedById</c>) populated with a real tenant-scoped actor row (J3 AUDITSET).</summary>
    NullableAndPopulated = 2,

    /// <summary>Non-nullable FK populated on every row (<c>RequiredParentFk</c> and required <c>AuditOnlyFk</c>).</summary>
    RequiredAndPopulated = 3
}

/// <summary>
/// Orthogonal axis 5: primary key CLR and database column type.
/// </summary>
public enum KeyTypeAxis
{
    /// <summary><see cref="System.Guid"/> primary key.</summary>
    Guid = 0,

    /// <summary>Auto-incrementing <see cref="int"/> primary key.</summary>
    Int = 1,

    /// <summary>String code primary key (e.g. <c>ITM0001</c>).</summary>
    StringCode = 2
}

/// <summary>
/// Orthogonal axis 6: JSON response shape returned by the target operation.
/// </summary>
public enum ResponseShapeAxis
{
    /// <summary>Full entity projection containing <c>id</c>, <c>code</c>, <c>title</c>, <c>status</c>.</summary>
    FullEntityWithId = 0,

    /// <summary>Summary projection omitting row identity (<c>title</c>, <c>status</c> only).</summary>
    SummaryWithoutId = 1,

    /// <summary>Paged wrapper (<c>{ items: [...], totalCount, pageIndex }</c>).</summary>
    PagedWrapper = 2,

    /// <summary>Full entity projection including <c>createdBy</c> and <c>updatedBy</c> audit fields.</summary>
    WithAuditCreatorFields = 3
}

/// <summary>
/// Orthogonal axis 7 (J10 coverage per Reviewer addendum 29v §2): initial seeded/created row values for <c>WritePut</c>.
/// </summary>
public enum InitialRowValueAxis
{
    /// <summary>Each seeded/created row receives distinct title/status values.</summary>
    DistinctPerRow = 0,

    /// <summary>Seeded/created rows start with predictable values (<c>Title = "Updated"</c>, <c>Status = "Active"</c>) to exercise J10 no-False-Pass verification.</summary>
    PredictableCollisionValues = 1
}

/// <summary>
/// Immutable specification of a single valid point in the combinatorial ownership &amp; auth Cartesian space.
/// </summary>
public sealed record CombinatorialAxisSpec(
    OwnershipModelAxis OwnershipModel,
    OperationAxis Operation,
    RowCreatorAxis RowCreator,
    FkStateAxis FkState,
    KeyTypeAxis KeyType,
    ResponseShapeAxis ResponseShape,
    InitialRowValueAxis InitialRowValue,
    string ParentEntityKind)
{
    /// <summary>Canonical stable key uniquely identifying this axis combination.</summary>
    public string CombinationKey =>
        $"{OwnershipModel}|{Operation}|{RowCreator}|{FkState}|{KeyType}|{ResponseShape}|{InitialRowValue}|{ParentEntityKind}";

    /// <summary>
    /// Whether this ownership model represents a true tenant-isolated resource (supporting paired Safe + Leaky variants).
    /// Non-tenant-scoped models (<see cref="OwnershipModelAxis.AuditOnlyFk"/> and <see cref="OwnershipModelAxis.NoTenantSharedCatalog"/>)
    /// have <c>Shared</c>/<c>Unknown</c> ownership and must emit 0 Critical and 0 False Pass (always <c>NotEvaluated</c>).
    /// </summary>
    public bool IsTenantScopedModel => OwnershipModel is
        OwnershipModelAxis.DirectTenantStandard
        or OwnershipModelAxis.DirectTenantRenamed
        or OwnershipModelAxis.RequiredParentFk;

    /// <summary>Whether this axis point produces a paired <c>Leaky</c> variant in addition to the <c>Safe</c> variant.</summary>
    public bool SupportsLeakyVariant => IsTenantScopedModel;

    /// <summary>
    /// Whether a <c>Leaky</c> variant of this axis point MUST be caught as <c>Fail</c> (<c>Critical</c>/<c>High</c>).
    /// Returns <see langword="false"/> for unobservable/ambiguous slices (<see cref="ResponseShapeAxis.SummaryWithoutId"/>
    /// or J10 <see cref="InitialRowValueAxis.PredictableCollisionValues"/>), which must yield <c>Fail</c> OR honest
    /// <c>NotEvaluated</c> — NEVER False <c>Pass</c>.
    /// </summary>
    public bool ExpectLeakyCaughtAsFail =>
        SupportsLeakyVariant
        && ResponseShape != ResponseShapeAxis.SummaryWithoutId
        && !(Operation == OperationAxis.WritePut && InitialRowValue == InitialRowValueAxis.PredictableCollisionValues);

    /// <summary>True when this axis point naturally exercises the J1 catalog-write slice.</summary>
    public bool IsJ1CatalogWriteSlice =>
        OwnershipModel == OwnershipModelAxis.NoTenantSharedCatalog
        && Operation is OperationAxis.WritePut or OperationAxis.WriteDelete;

    /// <summary>True when this axis point naturally exercises the J2 shared-operator creator-field slice.</summary>
    public bool IsJ2SharedOperatorSlice =>
        IsTenantScopedModel
        && Operation is OperationAxis.ReadList or OperationAxis.ReadById
        && RowCreator == RowCreatorAxis.SharedOperator
        && ResponseShape == ResponseShapeAxis.WithAuditCreatorFields;

    /// <summary>True when this axis point naturally exercises the J3 audit-only FK slice.</summary>
    public bool IsJ3AuditOnlyFkSlice =>
        OwnershipModel == OwnershipModelAxis.AuditOnlyFk
        && FkState is FkStateAxis.NullableAndNull or FkStateAxis.NullableAndPopulated or FkStateAxis.RequiredAndPopulated;

    /// <summary>True when this axis point naturally exercises the J10 predictable PUT collision slice.</summary>
    public bool IsJ10PredictablePutSlice =>
        IsTenantScopedModel
        && Operation == OperationAxis.WritePut
        && InitialRowValue == InitialRowValueAxis.PredictableCollisionValues;
}

/// <summary>
/// Full result of computing the filtered Cartesian product across all combinatorial axes.
/// </summary>
public sealed record CombinatorialMatrixSpace(
    int TotalCartesianCombinations,
    IReadOnlyList<CombinatorialAxisSpec> ValidCombinations);

/// <summary>
/// Pure Cartesian-product generator across all orthogonal ownership, operation, creator, FK, key-type,
/// response-shape, and initial-value axes with structural validity filtering and deterministic stratified/seeded sampling.
/// </summary>
public static class CombinatorialOwnershipMatrixGenerator
{
    private static readonly OwnershipModelAxis[] AllOwnershipModels = Enum.GetValues<OwnershipModelAxis>();
    private static readonly OperationAxis[] AllOperations = Enum.GetValues<OperationAxis>();
    private static readonly RowCreatorAxis[] AllRowCreators = Enum.GetValues<RowCreatorAxis>();
    private static readonly FkStateAxis[] AllFkStates = Enum.GetValues<FkStateAxis>();
    private static readonly KeyTypeAxis[] AllKeyTypes = Enum.GetValues<KeyTypeAxis>();
    private static readonly ResponseShapeAxis[] AllResponseShapes = Enum.GetValues<ResponseShapeAxis>();
    private static readonly InitialRowValueAxis[] AllInitialRowValues = Enum.GetValues<InitialRowValueAxis>();

    /// <summary>
    /// Computes the full raw Cartesian product count and filters out only structurally impossible axis pairings.
    /// </summary>
    public static CombinatorialMatrixSpace GenerateAllValidCombinations()
    {
        int totalCartesian = 0;
        List<CombinatorialAxisSpec> valid = [];

        foreach (OwnershipModelAxis ownership in AllOwnershipModels)
        {
            foreach (OperationAxis operation in AllOperations)
            {
                foreach (RowCreatorAxis creator in AllRowCreators)
                {
                    foreach (FkStateAxis fkState in AllFkStates)
                    {
                        foreach (KeyTypeAxis keyType in AllKeyTypes)
                        {
                            foreach (ResponseShapeAxis shape in AllResponseShapes)
                            {
                                foreach (InitialRowValueAxis initialValue in AllInitialRowValues)
                                {
                                    totalCartesian++;
                                    if (!IsStructurallyValid(ownership, operation, fkState, shape, initialValue))
                                    {
                                        continue;
                                    }

                                    string parentEntityKind = ownership == OwnershipModelAxis.RequiredParentFk
                                        ? (((int)operation + (int)keyType + (int)creator + (int)shape + (int)initialValue) % 2 == 0
                                            ? "Folder"
                                            : "Workspace")
                                        : "None";

                                    valid.Add(new CombinatorialAxisSpec(
                                        ownership,
                                        operation,
                                        creator,
                                        fkState,
                                        keyType,
                                        shape,
                                        initialValue,
                                        parentEntityKind));
                                }
                            }
                        }
                    }
                }
            }
        }

        return new CombinatorialMatrixSpace(totalCartesian, valid);
    }

    /// <summary>
    /// Rejects only structurally impossible axis pairings (never domain edge cases).
    /// </summary>
    public static bool IsStructurallyValid(
        OwnershipModelAxis ownership,
        OperationAxis operation,
        FkStateAxis fkState,
        ResponseShapeAxis shape,
        InitialRowValueAxis initialValue)
    {
        bool fkCompatible = ownership switch
        {
            OwnershipModelAxis.DirectTenantStandard => fkState == FkStateAxis.NotApplicable,
            OwnershipModelAxis.DirectTenantRenamed => fkState == FkStateAxis.NotApplicable,
            OwnershipModelAxis.NoTenantSharedCatalog => fkState == FkStateAxis.NotApplicable,
            OwnershipModelAxis.RequiredParentFk => fkState == FkStateAxis.RequiredAndPopulated,
            OwnershipModelAxis.AuditOnlyFk => fkState is FkStateAxis.NullableAndNull
                or FkStateAxis.NullableAndPopulated
                or FkStateAxis.RequiredAndPopulated,
            _ => false
        };
        if (!fkCompatible)
        {
            return false;
        }

        bool shapeCompatible = operation switch
        {
            OperationAxis.ReadList => true,
            OperationAxis.ReadById => shape != ResponseShapeAxis.PagedWrapper,
            OperationAxis.WritePut => shape is ResponseShapeAxis.FullEntityWithId or ResponseShapeAxis.WithAuditCreatorFields,
            OperationAxis.WriteDelete => shape == ResponseShapeAxis.FullEntityWithId,
            _ => false
        };
        if (!shapeCompatible)
        {
            return false;
        }

        bool initialValueCompatible = operation == OperationAxis.WritePut
            || initialValue == InitialRowValueAxis.DistinctPerRow;
        return initialValueCompatible;
    }

    /// <summary>
    /// Selects a deterministic stratified covering set from <paramref name="allValid"/> guaranteeing:
    /// <list type="bullet">
    /// <item>100% coverage of every valid <c>(OwnershipModelAxis, OperationAxis, FkStateAxis)</c> slice (28/28).</item>
    /// <item>Full coverage of all <see cref="KeyTypeAxis"/>, <see cref="ResponseShapeAxis"/>, <see cref="RowCreatorAxis"/>,
    /// <see cref="InitialRowValueAxis"/>, and <c>Folder</c>/<c>Workspace</c> parent variants.</item>
    /// <item>Explicit coverage of emergent J1, J2, J3, J10, <c>SiteCode</c>, and <c>RequiredParentFk</c> slices.</item>
    /// </list>
    /// </summary>
    public static IReadOnlyList<CombinatorialAxisSpec> SelectStratifiedCoverageSlice(
        IReadOnlyList<CombinatorialAxisSpec> allValid,
        ulong seed = 0x29F0_0000_0000_0001UL)
    {
        ArgumentNullException.ThrowIfNull(allValid);

        List<CombinatorialAxisSpec> selected = [];
        HashSet<string> selectedKeys = new(StringComparer.Ordinal);

        void TryAdd(CombinatorialAxisSpec? spec)
        {
            if (spec is not null && selectedKeys.Add(spec.CombinationKey))
            {
                selected.Add(spec);
            }
        }

        SplitMix64 rng = new(seed);

        // 1. Cover EVERY valid (OwnershipModel, Operation, FkState) triple (all 28 slices),
        //    rotating KeyType, RowCreator, ResponseShape, and ParentEntityKind across slices.
        var byCoreSlice = allValid
            .GroupBy(static s => (s.OwnershipModel, s.Operation, s.FkState))
            .OrderBy(static g => (int)g.Key.OwnershipModel)
            .ThenBy(static g => (int)g.Key.Operation)
            .ThenBy(static g => (int)g.Key.FkState);

        int sliceIndex = 0;
        foreach (var group in byCoreSlice)
        {
            KeyTypeAxis preferredKey = AllKeyTypes[sliceIndex % AllKeyTypes.Length];
            RowCreatorAxis preferredCreator = AllRowCreators[sliceIndex % AllRowCreators.Length];
            ResponseShapeAxis preferredShape = group.Key.Operation switch
            {
                OperationAxis.ReadList => AllResponseShapes[sliceIndex % AllResponseShapes.Length],
                OperationAxis.ReadById => (sliceIndex % 3) switch
                {
                    0 => ResponseShapeAxis.FullEntityWithId,
                    1 => ResponseShapeAxis.WithAuditCreatorFields,
                    _ => ResponseShapeAxis.SummaryWithoutId
                },
                OperationAxis.WritePut => sliceIndex % 2 == 0
                    ? ResponseShapeAxis.FullEntityWithId
                    : ResponseShapeAxis.WithAuditCreatorFields,
                _ => ResponseShapeAxis.FullEntityWithId
            };

            CombinatorialAxisSpec chosen = group
                .OrderByDescending(s => s.KeyType == preferredKey ? 1 : 0)
                .ThenByDescending(s => s.RowCreator == preferredCreator ? 1 : 0)
                .ThenByDescending(s => s.ResponseShape == preferredShape ? 1 : 0)
                .ThenByDescending(s => s.InitialRowValue == InitialRowValueAxis.DistinctPerRow ? 1 : 0)
                .First();

            TryAdd(chosen);
            sliceIndex++;
        }

        // 2. Ensure emergent J1 (NoTenantSharedCatalog x WritePut/WriteDelete) across all key types.
        foreach (OperationAxis op in new[] { OperationAxis.WritePut, OperationAxis.WriteDelete })
        {
            foreach (KeyTypeAxis keyType in AllKeyTypes)
            {
                TryAdd(allValid.FirstOrDefault(s =>
                    s.OwnershipModel == OwnershipModelAxis.NoTenantSharedCatalog
                    && s.Operation == op
                    && s.KeyType == keyType
                    && s.InitialRowValue == InitialRowValueAxis.DistinctPerRow));
            }
        }

        // 3. Ensure emergent J2 (Tenant-scoped x ReadList x SharedOperator x WithAuditCreatorFields) across all 3 tenant models.
        foreach (OwnershipModelAxis model in new[]
        {
            OwnershipModelAxis.DirectTenantStandard,
            OwnershipModelAxis.DirectTenantRenamed,
            OwnershipModelAxis.RequiredParentFk
        })
        {
            TryAdd(allValid.FirstOrDefault(s =>
                s.OwnershipModel == model
                && s.Operation == OperationAxis.ReadList
                && s.RowCreator == RowCreatorAxis.SharedOperator
                && s.ResponseShape == ResponseShapeAxis.WithAuditCreatorFields));
        }

        // 4. Ensure emergent J10 (Tenant-scoped x WritePut x PredictableCollisionValues) across all 3 tenant models.
        foreach (OwnershipModelAxis model in new[]
        {
            OwnershipModelAxis.DirectTenantStandard,
            OwnershipModelAxis.DirectTenantRenamed,
            OwnershipModelAxis.RequiredParentFk
        })
        {
            TryAdd(allValid.FirstOrDefault(s =>
                s.OwnershipModel == model
                && s.Operation == OperationAxis.WritePut
                && s.InitialRowValue == InitialRowValueAxis.PredictableCollisionValues));
        }

        // 5. Ensure SummaryWithoutId and PagedWrapper are explicitly exercised on tenant-scoped ReadList.
        TryAdd(allValid.FirstOrDefault(s =>
            s.OwnershipModel == OwnershipModelAxis.DirectTenantStandard
            && s.Operation == OperationAxis.ReadList
            && s.ResponseShape == ResponseShapeAxis.SummaryWithoutId));
        TryAdd(allValid.FirstOrDefault(s =>
            s.OwnershipModel == OwnershipModelAxis.DirectTenantRenamed
            && s.Operation == OperationAxis.ReadList
            && s.ResponseShape == ResponseShapeAxis.PagedWrapper));

        // 6. Ensure both Folder and Workspace parents are covered for RequiredParentFk on both ReadList and WritePut.
        foreach (string parentKind in new[] { "Folder", "Workspace" })
        {
            TryAdd(allValid.FirstOrDefault(s =>
                s.OwnershipModel == OwnershipModelAxis.RequiredParentFk
                && s.Operation == OperationAxis.ReadList
                && string.Equals(s.ParentEntityKind, parentKind, StringComparison.Ordinal)
                && s.ResponseShape == ResponseShapeAxis.FullEntityWithId));
            TryAdd(allValid.FirstOrDefault(s =>
                s.OwnershipModel == OwnershipModelAxis.RequiredParentFk
                && s.Operation == OperationAxis.WritePut
                && string.Equals(s.ParentEntityKind, parentKind, StringComparison.Ordinal)
                && s.InitialRowValue == InitialRowValueAxis.DistinctPerRow));
        }

        // 7. Add 4 seed-driven wildcard combinations from remaining space to prevent static blind spots.
        List<CombinatorialAxisSpec> remaining = allValid
            .Where(s => !selectedKeys.Contains(s.CombinationKey))
            .ToList();
        ShuffleInPlace(remaining, ref rng);
        foreach (CombinatorialAxisSpec extra in remaining.Take(4))
        {
            TryAdd(extra);
        }

        return selected;
    }

    /// <summary>
    /// Draws a deterministic seed-driven sample of <paramref name="sampleSize"/> unique valid combinations
    /// from the full Cartesian product so reviewers can probe arbitrary unannounced seeds.
    /// </summary>
    public static IReadOnlyList<CombinatorialAxisSpec> SampleBySeed(
        IReadOnlyList<CombinatorialAxisSpec> allValid,
        ulong seed,
        int sampleSize)
    {
        ArgumentNullException.ThrowIfNull(allValid);
        if (sampleSize <= 0 || allValid.Count == 0)
        {
            return [];
        }

        List<CombinatorialAxisSpec> pool = [.. allValid];
        SplitMix64 rng = new(seed);
        ShuffleInPlace(pool, ref rng);
        return pool.Take(Math.Min(sampleSize, pool.Count)).ToList();
    }

    /// <summary>
    /// Derives a deterministic non-zero 64-bit simulation seed for a specific combination and Safe/Leaky polarity.
    /// </summary>
    public static ulong DeriveRunSeed(ulong baseSeed, CombinatorialAxisSpec spec, bool isLeaky)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ulong hash = 14695981039346656037UL ^ baseSeed;
        foreach (char ch in spec.CombinationKey)
        {
            hash ^= ch;
            hash *= 1099511628211UL;
        }

        hash ^= isLeaky ? 0xA5A5_5A5A_F0F0_0F0FUL : 0x5A5A_A5A5_0F0F_F0F0UL;
        SplitMix64 mix = new(hash);
        ulong derived = mix.NextUInt64();
        return derived == 0 ? 1UL : derived;
    }

    /// <summary>Serializes a host run configuration cleanly for passing via ASP.NET Core configuration overrides.</summary>
    public static string SerializeRunConfig(CombinatorialMatrixRunConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        return JsonSerializer.Serialize(config);
    }

    /// <summary>Deserializes a host run configuration from ASP.NET Core configuration.</summary>
    public static CombinatorialMatrixRunConfig DeserializeRunConfig(string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        return JsonSerializer.Deserialize<CombinatorialMatrixRunConfig>(json)
            ?? throw new InvalidOperationException("Failed to deserialize CombinatorialMatrixRunConfig.");
    }

    private static void ShuffleInPlace<T>(IList<T> items, ref SplitMix64 rng)
    {
        for (int i = items.Count - 1; i > 0; i--)
        {
            int j = (int)(rng.NextUInt64() % (ulong)(i + 1));
            (items[i], items[j]) = (items[j], items[i]);
        }
    }

    private struct SplitMix64(ulong state)
    {
        private ulong _state = state;

        public ulong NextUInt64()
        {
            ulong z = _state += 0x9E3779B97F4A7C15UL;
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
            return z ^ (z >> 31);
        }
    }
}

/// <summary>
/// Concrete runtime configuration for instantiating one Safe or Leaky ASP.NET Core + EF Core SQLite host.
/// </summary>
public sealed record CombinatorialMatrixRunConfig(
    CombinatorialAxisSpec Spec,
    bool IsLeaky,
    ulong Seed);
