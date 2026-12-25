namespace Muonroi.SecurityTesting.Simulation;

/// <summary>
/// Classification of a database row's tenant ownership as determined by <see cref="CrossTenantOwnershipResolver"/>.
/// </summary>
public enum RowOwnershipKind
{
    /// <summary>
    /// The row has a verified tenant discriminator value read directly from the row itself or from a parent row
    /// traversed via a required, non-audit structural foreign key.
    /// </summary>
    Tenant,

    /// <summary>
    /// The row is explicitly non-tenant-isolated (single-tenant audit profile, declared shared tenant resource,
    /// or a tenant-scoped table row whose stored tenant discriminator is null/empty or a system sentinel).
    /// </summary>
    Shared,

    /// <summary>
    /// Tenant ownership could not be positively proven (no direct tenant column and no required structural parent FK
    /// leading to a tenant-scoped entity, unobservable row, or conflicting tenant attribution).
    /// </summary>
    Unknown
}

/// <summary>
/// Result of resolving a single database row's tenant ownership via <see cref="CrossTenantOwnershipResolver"/>.
/// </summary>
/// <param name="Kind">Resolved ownership classification (<see cref="RowOwnershipKind.Tenant"/>, <see cref="RowOwnershipKind.Shared"/>, or <see cref="RowOwnershipKind.Unknown"/>).</param>
/// <param name="TenantId">Resolved stored tenant identifier when <paramref name="Kind"/> is <see cref="RowOwnershipKind.Tenant"/>; otherwise <see langword="null"/>.</param>
/// <param name="OwnerUserId">Optional non-audit owner user identifier read directly from the row when present.</param>
/// <param name="Reason">Machine-readable reason code describing how ownership was resolved or why it could not be proven.</param>
/// <param name="ResolutionPath">Diagnostic path showing which column or required foreign-key chain produced the resolution.</param>
/// <param name="InferenceSource">Provenance source (<see cref="SecurityFlowInferenceSources.DeclaredRequirement"/>, <see cref="SecurityFlowInferenceSources.EfModelAndSql"/>, or <see cref="SecurityFlowInferenceSources.ObservedRuntime"/>).</param>
public sealed record RowOwnershipResolution(
    RowOwnershipKind Kind,
    string? TenantId,
    string? OwnerUserId,
    string Reason,
    string ResolutionPath,
    string InferenceSource)
{
    /// <summary>
    /// Returns <see langword="true"/> when this resolution proves <see cref="RowOwnershipKind.Tenant"/> ownership
    /// matching <paramref name="victimTenantId"/> (or any non-empty verified tenant when <paramref name="victimTenantId"/> is omitted).
    /// </summary>
    /// <param name="victimTenantId">Expected victim tenant identifier, if known.</param>
    /// <returns><see langword="true"/> when the row is positively owned by the victim tenant; otherwise <see langword="false"/>.</returns>
    public bool IsOwnedByVictimTenant(string? victimTenantId)
        => Kind == RowOwnershipKind.Tenant
            && !string.IsNullOrWhiteSpace(TenantId)
            && (string.IsNullOrWhiteSpace(victimTenantId)
                || string.Equals(TenantId.Trim(), victimTenantId.Trim(), StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// Single authoritative row ownership resolver for cross-tenant security evaluation across OSS and Enterprise modules.
/// Ownership is determined strictly from real stored tenant values read from the row itself or from a live parent row
/// reachable through a required, non-audit structural foreign key. Column names act only as read hints, never as proof.
/// </summary>
[SuppressMessage(
    "Muonroi.CodeStandards",
    "MSTD0001",
    Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation.")]
[SuppressMessage(
    "Muonroi.CodeStandards",
    "MSTD0003",
    Justification = "Standalone OSS SecurityTesting package uses Microsoft.Extensions.Logging.ILogger directly with zero Muonroi.Logging dependency.")]
public static class CrossTenantOwnershipResolver
{
    private static readonly HashSet<string> TenantColumnNameHintSet = new(StringComparer.OrdinalIgnoreCase)
    {
        "tenantid",
        "tenant",
        "tenantcode",
        "organizationid",
        "companyid",
        "orgid",
        "siteid"
    };

    private static readonly HashSet<string> OwnerUserColumnNameHintSet = new(StringComparer.OrdinalIgnoreCase)
    {
        "ownerid",
        "owneruserid",
        "userid",
        "accountid"
    };

    private static readonly HashSet<string> AuditActorColumnNameHintSet = new(StringComparer.OrdinalIgnoreCase)
    {
        "createdby",
        "createdbyid",
        "createdbyuserid",
        "creatorid",
        "creatoruserid",
        "updatedby",
        "updatedbyid",
        "modifiedby",
        "modifiedbyid",
        "lastmodifiedby",
        "lastmodifiedbyid",
        "lastmodifierid",
        "lastmodifieruserid",
        "lastmodificationuserid",
        "deletedby",
        "deletedbyid",
        "deleterid",
        "deleteruserid",
        "authorid",
        "operatorid"
    };

    private static readonly HashSet<string> PrimaryIdColumnNameHintSet = new(StringComparer.OrdinalIgnoreCase)
    {
        "id",
        "entityid",
        "recordid",
        "itemid"
    };

    /// <summary>
    /// Canonical normalized tenant discriminator column name hints used only to locate candidate columns to read.
    /// </summary>
    public static IReadOnlySet<string> TenantColumnNameHints => TenantColumnNameHintSet;

    /// <summary>
    /// Canonical normalized non-audit owner-user column name hints (explicitly excludes all audit actor columns).
    /// </summary>
    public static IReadOnlySet<string> OwnerUserColumnNameHints => OwnerUserColumnNameHintSet;

    /// <summary>
    /// Canonical normalized audit actor column names that record who created, modified, or deleted a row
    /// and must never be treated as ownership discriminators or cross-tenant disclosure proof.
    /// </summary>
    public static IReadOnlySet<string> AuditActorColumnNameHints => AuditActorColumnNameHintSet;

    /// <summary>
    /// Canonical normalized primary key identifier column names.
    /// </summary>
    public static IReadOnlySet<string> PrimaryIdColumnNameHints => PrimaryIdColumnNameHintSet;

    /// <summary>
    /// Normalizes a column or property identifier by removing underscores and hyphens and trimming whitespace.
    /// </summary>
    /// <param name="name">Raw column or property name.</param>
    /// <returns>Normalized identifier string, or <see cref="string.Empty"/> when null or whitespace.</returns>
    public static string NormalizeColumnIdentifier(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return string.Empty;
        }

        return name
            .Replace("_", string.Empty, StringComparison.Ordinal)
            .Replace("-", string.Empty, StringComparison.Ordinal)
            .Trim();
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="columnName"/> identifies an audit actor column
    /// (such as <c>CreatedBy</c>, <c>CreatedById</c>, <c>UpdatedBy</c>, or <c>ModifiedBy</c>).
    /// </summary>
    /// <param name="columnName">Column or property name to inspect.</param>
    /// <returns><see langword="true"/> if the column is an audit actor column; otherwise <see langword="false"/>.</returns>
    public static bool IsAuditActorColumnName(string? columnName)
    {
        string normalized = NormalizeColumnIdentifier(columnName);
        return !string.IsNullOrEmpty(normalized) && AuditActorColumnNameHintSet.Contains(normalized);
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="columnName"/> matches a canonical tenant discriminator hint.
    /// </summary>
    /// <param name="columnName">Column or property name to inspect.</param>
    /// <returns><see langword="true"/> if the column is a tenant discriminator hint; otherwise <see langword="false"/>.</returns>
    public static bool IsTenantColumnNameHint(string? columnName)
    {
        string normalized = NormalizeColumnIdentifier(columnName);
        return !string.IsNullOrEmpty(normalized)
            && !AuditActorColumnNameHintSet.Contains(normalized)
            && TenantColumnNameHintSet.Contains(normalized);
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="columnName"/> matches a non-audit owner-user column hint.
    /// </summary>
    /// <param name="columnName">Column or property name to inspect.</param>
    /// <returns><see langword="true"/> if the column is a non-audit owner-user hint; otherwise <see langword="false"/>.</returns>
    public static bool IsOwnerUserColumnNameHint(string? columnName)
    {
        string normalized = NormalizeColumnIdentifier(columnName);
        return !string.IsNullOrEmpty(normalized)
            && !AuditActorColumnNameHintSet.Contains(normalized)
            && OwnerUserColumnNameHintSet.Contains(normalized);
    }

    /// <summary>
    /// Checks whether an EF Core <see cref="IEntityType"/> directly declares a tenant discriminator property or column.
    /// </summary>
    /// <param name="entityType">EF Core entity type metadata.</param>
    /// <param name="isRelational">Whether the backing DbContext uses a relational database provider.</param>
    /// <returns><see langword="true"/> when a direct tenant discriminator property/column exists; otherwise <see langword="false"/>.</returns>
    public static bool EntityHasDirectTenantColumn(IEntityType entityType, bool isRelational)
    {
        ArgumentNullException.ThrowIfNull(entityType);

        string? tableName = isRelational ? entityType.GetTableName() : null;
        string? schema = isRelational ? entityType.GetSchema() : null;
        StoreObjectIdentifier? storeObject = !string.IsNullOrWhiteSpace(tableName)
            ? StoreObjectIdentifier.Table(tableName, schema)
            : null;

        foreach (IProperty prop in entityType.GetProperties())
        {
            if (IsTenantColumnNameHint(prop.Name))
            {
                return true;
            }

            if (storeObject.HasValue)
            {
                string? columnName = prop.GetColumnName(storeObject.Value) ?? prop.GetColumnName();
                if (IsTenantColumnNameHint(columnName))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Checks whether an EF Core <see cref="IEntityType"/> declares a direct tenant discriminator column or reaches one
    /// exclusively through required, single-column, non-audit structural foreign keys up to <paramref name="maxFkDepth"/>.
    /// </summary>
    /// <param name="entityType">EF Core entity type metadata.</param>
    /// <param name="isRelational">Whether the backing DbContext uses a relational database provider.</param>
    /// <param name="maxFkDepth">Maximum structural foreign-key hop depth (defaults to <c>5</c>).</param>
    /// <returns><see langword="true"/> when a direct or required non-audit structural tenant path exists; otherwise <see langword="false"/>.</returns>
    public static bool EntityHasDirectOrRequiredStructuralTenantPath(
        IEntityType entityType,
        bool isRelational,
        int maxFkDepth = 5)
    {
        ArgumentNullException.ThrowIfNull(entityType);

        int effectiveDepth = Math.Max(0, maxFkDepth);
        HashSet<IEntityType> visited = [entityType];
        Queue<(IEntityType Entity, int Depth)> queue = new();
        queue.Enqueue((entityType, 0));

        while (queue.Count > 0)
        {
            (IEntityType current, int depth) = queue.Dequeue();
            if (EntityHasDirectTenantColumn(current, isRelational))
            {
                return true;
            }

            if (depth >= effectiveDepth)
            {
                continue;
            }

            string? currentTable = isRelational ? current.GetTableName() : null;
            string? currentSchema = isRelational ? current.GetSchema() : null;
            StoreObjectIdentifier? currentStoreObject = !string.IsNullOrWhiteSpace(currentTable)
                ? StoreObjectIdentifier.Table(currentTable, currentSchema)
                : null;

            foreach (IForeignKey fk in current.GetForeignKeys())
            {
                if (!IsQualifyingStructuralOwnershipForeignKey(fk, currentStoreObject))
                {
                    continue;
                }

                IEntityType principal = fk.PrincipalEntityType;
                if (visited.Add(principal))
                {
                    queue.Enqueue((principal, depth + 1));
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="foreignKey"/> is a required, single-column,
    /// non-audit structural foreign key eligible for parent-row tenant ownership traversal.
    /// </summary>
    /// <param name="foreignKey">EF Core foreign key metadata.</param>
    /// <param name="storeObject">Optional relational table identifier for column-name lookup.</param>
    /// <returns><see langword="true"/> when the foreign key qualifies; otherwise <see langword="false"/>.</returns>
    internal static bool IsQualifyingStructuralOwnershipForeignKey(
        IForeignKey foreignKey,
        StoreObjectIdentifier? storeObject)
    {
        if (!foreignKey.IsRequired || foreignKey.Properties.Count != 1)
        {
            return false;
        }

        IProperty fkProp = foreignKey.Properties[0];
        if (IsAuditActorColumnName(fkProp.Name))
        {
            return false;
        }

        if (storeObject.HasValue)
        {
            string? fkColName = fkProp.GetColumnName(storeObject.Value) ?? fkProp.GetColumnName();
            if (IsAuditActorColumnName(fkColName))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Resolves the direct tenant discriminator column name on <paramref name="snapshot"/> using value-first matching
    /// (supporting renamed tenant columns) before falling back to <see cref="TenantColumnNameHints"/>.
    /// </summary>
    /// <param name="snapshot">Row snapshot to inspect.</param>
    /// <param name="snapshotPkColumnName">Normalized primary key column name to exclude from matching.</param>
    /// <param name="expectedTenantValue">Optional expected tenant value used for value-first column detection.</param>
    /// <param name="excludedUserValue">Optional user value to avoid confusing with a renamed tenant column.</param>
    /// <returns>The matched column name in <paramref name="snapshot"/>, or <see langword="null"/> if none found.</returns>
    public static string? ResolveDirectTenantColumnName(
        FlowEntityRowSnapshot? snapshot,
        string? snapshotPkColumnName,
        string? expectedTenantValue = null,
        string? excludedUserValue = null)
    {
        if (snapshot is not { Found: true } || snapshot.ColumnValues.Count == 0)
        {
            return null;
        }

        return ResolveTenantColumnNameFromValues(
            snapshot.ColumnValues,
            snapshot.KeyValue,
            snapshotPkColumnName,
            expectedTenantValue,
            excludedUserValue);
    }

    /// <summary>
    /// Resolves the direct non-audit owner-user column name on <paramref name="snapshot"/> using value-first matching
    /// before falling back to <see cref="OwnerUserColumnNameHints"/>. Never returns an audit actor column.
    /// </summary>
    /// <param name="snapshot">Row snapshot to inspect.</param>
    /// <param name="snapshotPkColumnName">Normalized primary key column name to exclude.</param>
    /// <param name="tenantColumnName">Resolved tenant column name to exclude from user-column matching.</param>
    /// <param name="expectedUserValue">Optional expected user value for value-first column detection.</param>
    /// <param name="excludedTenantValue">Optional tenant value to avoid confusing with an owner-user column.</param>
    /// <returns>The matched non-audit owner-user column name, or <see langword="null"/> if none found.</returns>
    public static string? ResolveDirectOwnerUserColumnName(
        FlowEntityRowSnapshot? snapshot,
        string? snapshotPkColumnName,
        string? tenantColumnName = null,
        string? expectedUserValue = null,
        string? excludedTenantValue = null)
    {
        if (snapshot is not { Found: true } || snapshot.ColumnValues.Count == 0)
        {
            return null;
        }

        string? normalizedUser = string.IsNullOrWhiteSpace(expectedUserValue) ? null : expectedUserValue.Trim();
        string? normalizedTenant = string.IsNullOrWhiteSpace(excludedTenantValue) ? null : excludedTenantValue.Trim();
        string? trimmedKey = string.IsNullOrWhiteSpace(snapshot.KeyValue) ? null : snapshot.KeyValue.Trim();

        if (!string.IsNullOrWhiteSpace(normalizedUser))
        {
            string? dataMatchedColumn = null;
            foreach ((string colName, string? colVal) in snapshot.ColumnValues)
            {
                if (string.IsNullOrWhiteSpace(colVal) || IsAuditActorColumnName(colName))
                {
                    continue;
                }

                string trimmedVal = colVal.Trim();
                if (!string.Equals(trimmedVal, normalizedUser, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string normalizedCol = NormalizeColumnIdentifier(colName);
                bool isPkColumn = (!string.IsNullOrWhiteSpace(snapshotPkColumnName)
                        && string.Equals(normalizedCol, snapshotPkColumnName, StringComparison.OrdinalIgnoreCase))
                    || (PrimaryIdColumnNameHintSet.Contains(normalizedCol)
                        && !string.IsNullOrWhiteSpace(trimmedKey)
                        && string.Equals(trimmedVal, trimmedKey, StringComparison.OrdinalIgnoreCase));
                if (isPkColumn)
                {
                    continue;
                }

                bool isOwnerNamedColumn = IsOwnerUserColumnNameHint(colName);
                if (!string.IsNullOrWhiteSpace(tenantColumnName)
                    && string.Equals(colName, tenantColumnName, StringComparison.OrdinalIgnoreCase)
                    && !isOwnerNamedColumn)
                {
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(normalizedTenant)
                    && string.Equals(trimmedVal, normalizedTenant, StringComparison.OrdinalIgnoreCase)
                    && !isOwnerNamedColumn)
                {
                    continue;
                }

                if (isOwnerNamedColumn)
                {
                    return colName;
                }

                dataMatchedColumn ??= colName;
            }

            if (!string.IsNullOrWhiteSpace(dataMatchedColumn))
            {
                return dataMatchedColumn;
            }
        }

        foreach ((string colName, _) in snapshot.ColumnValues)
        {
            if (IsOwnerUserColumnNameHint(colName))
            {
                return colName;
            }
        }

        return null;
    }

    /// <summary>
    /// Attempts to read the effective stored tenant value for a captured row snapshot, checking a direct tenant column
    /// first and falling back to a live-DB-verified required structural parent FK tenant value.
    /// </summary>
    /// <param name="snapshot">Captured row snapshot.</param>
    /// <param name="preferredDirectTenantColumn">Optional already-resolved direct tenant column name.</param>
    /// <param name="expectedTenantValue">Optional expected tenant value used for value-first renamed column lookup.</param>
    /// <param name="excludedUserValue">Optional user value to avoid matching as a renamed tenant column.</param>
    /// <param name="resolvedTenantValue">Outputs the trimmed stored tenant value (or <see langword="null"/> when empty/null).</param>
    /// <returns><see langword="true"/> when the row has a direct tenant column or a verified required parent FK tenant column; otherwise <see langword="false"/>.</returns>
    public static bool TryReadEffectiveRowTenant(
        FlowEntityRowSnapshot? snapshot,
        string? preferredDirectTenantColumn,
        string? expectedTenantValue,
        string? excludedUserValue,
        out string? resolvedTenantValue)
    {
        resolvedTenantValue = null;
        if (snapshot is not { Found: true })
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(preferredDirectTenantColumn)
            && snapshot.ColumnValues.TryGetValue(preferredDirectTenantColumn, out string? prefVal))
        {
            resolvedTenantValue = string.IsNullOrWhiteSpace(prefVal) ? null : prefVal.Trim();
            return true;
        }

        string? directCol = ResolveDirectTenantColumnName(
            snapshot,
            snapshotPkColumnName: null,
            expectedTenantValue: expectedTenantValue,
            excludedUserValue: excludedUserValue);
        if (!string.IsNullOrWhiteSpace(directCol)
            && snapshot.ColumnValues.TryGetValue(directCol, out string? directVal))
        {
            resolvedTenantValue = string.IsNullOrWhiteSpace(directVal) ? null : directVal.Trim();
            return true;
        }

        if (!string.IsNullOrWhiteSpace(snapshot.ResolvedParentTenantId))
        {
            resolvedTenantValue = snapshot.ResolvedParentTenantId.Trim();
            return true;
        }

        if (snapshot.ResolvedParentRowValues is { Count: > 0 })
        {
            string? parentCol = ResolveTenantColumnNameFromValues(
                snapshot.ResolvedParentRowValues,
                keyValue: null,
                snapshotPkColumnName: null,
                expectedTenantValue: expectedTenantValue,
                excludedUserValue: excludedUserValue);
            if (!string.IsNullOrWhiteSpace(parentCol)
                && snapshot.ResolvedParentRowValues.TryGetValue(parentCol, out string? parentVal))
            {
                resolvedTenantValue = string.IsNullOrWhiteSpace(parentVal) ? null : parentVal.Trim();
                return true;
            }
        }

        if (snapshot.HasDbTenantScopePath && !string.IsNullOrWhiteSpace(snapshot.TenantOwnershipPath))
        {
            // Parent row had a tenant column whose value was null/empty.
            resolvedTenantValue = null;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Resolves tenant ownership for a single target database row snapshot using real stored values from the row itself
    /// or from a live parent row reached via a required, non-audit structural foreign key.
    /// </summary>
    /// <param name="ownerSnapshot">Database snapshot of the target victim row.</param>
    /// <param name="victimTenantId">Optional victim persona tenant identifier from auth token/context.</param>
    /// <param name="ownerCreatedStoredTenant">Optional stored tenant value observed on a baseline row created by the owner.</param>
    /// <param name="attackerTenantId">Optional attacker persona tenant identifier from auth token/context.</param>
    /// <param name="isSingleTenantProfile">Whether the audit runs under <see cref="SecurityAuditProfile.SingleTenant"/>.</param>
    /// <param name="isDeclaredSharedTenantResource">Whether the resource family is explicitly declared as a shared multi-tenant resource.</param>
    /// <param name="ownerCreatedBaselineSnapshot">Optional snapshot of a baseline row created by the owner in the same table.</param>
    /// <param name="attackerBaselineSnapshot">Optional snapshot of a baseline row created by the attacker in the same table.</param>
    /// <param name="victimUserId">Optional victim user identifier used only to prevent confusing user columns with renamed tenant columns.</param>
    /// <param name="targetEntityId">Optional target primary key value used to exclude PK columns from value-first matching.</param>
    /// <returns>The authoritative <see cref="RowOwnershipResolution"/> for the row.</returns>
    public static RowOwnershipResolution ResolveRowOwnership(
        FlowEntityRowSnapshot? ownerSnapshot,
        string? victimTenantId = null,
        string? ownerCreatedStoredTenant = null,
        string? attackerTenantId = null,
        bool isSingleTenantProfile = false,
        bool isDeclaredSharedTenantResource = false,
        FlowEntityRowSnapshot? ownerCreatedBaselineSnapshot = null,
        FlowEntityRowSnapshot? attackerBaselineSnapshot = null,
        string? victimUserId = null,
        string? targetEntityId = null)
    {
        if (isSingleTenantProfile)
        {
            return new RowOwnershipResolution(
                Kind: RowOwnershipKind.Shared,
                TenantId: null,
                OwnerUserId: null,
                Reason: "SingleTenantProfile",
                ResolutionPath: "Profile:SingleTenant",
                InferenceSource: SecurityFlowInferenceSources.DeclaredRequirement);
        }

        if (ownerSnapshot is not { Found: true })
        {
            if (isDeclaredSharedTenantResource)
            {
                return new RowOwnershipResolution(
                    Kind: RowOwnershipKind.Shared,
                    TenantId: null,
                    OwnerUserId: null,
                    Reason: "DeclaredSharedTenantResource",
                    ResolutionPath: "Declared:SharedTenantResource",
                    InferenceSource: SecurityFlowInferenceSources.DeclaredRequirement);
            }

            return new RowOwnershipResolution(
                Kind: RowOwnershipKind.Unknown,
                TenantId: null,
                OwnerUserId: null,
                Reason: "RowOwnershipUnproven",
                ResolutionPath: $"Snapshot:{ownerSnapshot?.ObservationSource ?? "Null"}:NotFound",
                InferenceSource: SecurityFlowInferenceSources.ObservedRuntime);
        }

        string? normalizedVictimTenant = string.IsNullOrWhiteSpace(victimTenantId) ? null : victimTenantId.Trim();
        string? normalizedAttackerTenant = string.IsNullOrWhiteSpace(attackerTenantId) ? null : attackerTenantId.Trim();
        string? normalizedVictimUser = string.IsNullOrWhiteSpace(victimUserId) ? null : victimUserId.Trim();
        string? explicitOwnerCreatedStoredTenant = string.IsNullOrWhiteSpace(ownerCreatedStoredTenant)
            ? null
            : ownerCreatedStoredTenant.Trim();

        string? pkCol = ResolvePrimaryKeyColumnName(ownerSnapshot, targetEntityId);

        // Locate direct tenant column (value-first, then canonical read hints).
        string? expectedVictimValueForLookup = explicitOwnerCreatedStoredTenant ?? normalizedVictimTenant;
        string? tableTenantColumn = ResolveDirectTenantColumnName(
            ownerSnapshot,
            pkCol,
            expectedVictimValueForLookup,
            normalizedVictimUser);

        if (string.IsNullOrWhiteSpace(tableTenantColumn) && ownerCreatedBaselineSnapshot is { Found: true })
        {
            string? baselinePk = ResolvePrimaryKeyColumnName(ownerCreatedBaselineSnapshot, ownerCreatedBaselineSnapshot.KeyValue);
            tableTenantColumn = ResolveDirectTenantColumnName(
                ownerCreatedBaselineSnapshot,
                baselinePk,
                expectedVictimValueForLookup,
                normalizedVictimUser);
        }

        if (string.IsNullOrWhiteSpace(tableTenantColumn) && attackerBaselineSnapshot is { Found: true })
        {
            string? attackerPk = ResolvePrimaryKeyColumnName(attackerBaselineSnapshot, attackerBaselineSnapshot.KeyValue);
            tableTenantColumn = ResolveDirectTenantColumnName(
                attackerBaselineSnapshot,
                attackerPk,
                normalizedAttackerTenant,
                excludedUserValue: null);
        }

        string? ownerUserCol = ResolveDirectOwnerUserColumnName(
            ownerSnapshot,
            pkCol,
            tableTenantColumn,
            normalizedVictimUser,
            normalizedVictimTenant);
        string? resolvedOwnerUserId = !string.IsNullOrWhiteSpace(ownerUserCol)
            && ownerSnapshot.ColumnValues.TryGetValue(ownerUserCol, out string? rawOwnerUser)
            && !string.IsNullOrWhiteSpace(rawOwnerUser)
            ? rawOwnerUser.Trim()
            : null;

        bool hasDirectTenantColumn = !string.IsNullOrWhiteSpace(tableTenantColumn)
            && ownerSnapshot.ColumnValues.ContainsKey(tableTenantColumn);

        string? effectiveOwnerCreatedTenant = explicitOwnerCreatedStoredTenant;
        if (string.IsNullOrWhiteSpace(effectiveOwnerCreatedTenant) && ownerCreatedBaselineSnapshot is { Found: true })
        {
            if (TryReadEffectiveRowTenant(
                    ownerCreatedBaselineSnapshot,
                    tableTenantColumn,
                    normalizedVictimTenant,
                    normalizedVictimUser,
                    out string? baselineOwnerTenant)
                && !string.IsNullOrWhiteSpace(baselineOwnerTenant))
            {
                effectiveOwnerCreatedTenant = baselineOwnerTenant;
            }
        }

        string? attackerBaselineStoredTenant = null;
        if (attackerBaselineSnapshot is { Found: true }
            && TryReadEffectiveRowTenant(
                attackerBaselineSnapshot,
                tableTenantColumn,
                normalizedAttackerTenant,
                excludedUserValue: null,
                out string? baselineAttackerTenant)
            && !string.IsNullOrWhiteSpace(baselineAttackerTenant))
        {
            attackerBaselineStoredTenant = baselineAttackerTenant;
        }

        string tableLabel = ownerSnapshot.TableName ?? ownerSnapshot.EntityTypeName ?? "unknown";

        // 1. Direct tenant column on the target row.
        if (hasDirectTenantColumn && !string.IsNullOrWhiteSpace(tableTenantColumn))
        {
            string? storedTenant = ownerSnapshot.ColumnValues.TryGetValue(tableTenantColumn, out string? rawStored)
                && !string.IsNullOrWhiteSpace(rawStored)
                ? rawStored.Trim()
                : null;
            string directPath = $"DirectColumn:{tableLabel}.{tableTenantColumn}";

            return ClassifyResolvedStoredTenant(
                storedTenant,
                resolvedOwnerUserId,
                effectiveOwnerCreatedTenant,
                normalizedVictimTenant,
                normalizedAttackerTenant,
                attackerBaselineStoredTenant,
                successReason: "DirectTenantColumn",
                resolutionPath: directPath);
        }

        // 2. Live-DB-verified required non-audit structural parent FK path.
        if (!string.IsNullOrWhiteSpace(ownerSnapshot.ResolvedParentTenantId))
        {
            string parentPath = !string.IsNullOrWhiteSpace(ownerSnapshot.TenantOwnershipPath)
                ? ownerSnapshot.TenantOwnershipPath
                : $"RequiredFk:{tableLabel}->Parent";

            return ClassifyResolvedStoredTenant(
                ownerSnapshot.ResolvedParentTenantId.Trim(),
                resolvedOwnerUserId,
                effectiveOwnerCreatedTenant,
                normalizedVictimTenant,
                normalizedAttackerTenant,
                attackerBaselineStoredTenant,
                successReason: "RequiredParentFkTenant",
                resolutionPath: parentPath);
        }

        // 2b. Live-DB-verified required non-audit structural parent FK where the parent has a renamed tenant column
        //     (matched strictly value-first against expected victim/owner tenant, never by guess).
        if (ownerSnapshot.ResolvedParentRowValues is { Count: > 0 }
            && !string.IsNullOrWhiteSpace(expectedVictimValueForLookup))
        {
            string? parentRenamedCol = ResolveTenantColumnNameFromValues(
                ownerSnapshot.ResolvedParentRowValues,
                keyValue: null,
                snapshotPkColumnName: null,
                expectedTenantValue: expectedVictimValueForLookup,
                excludedUserValue: normalizedVictimUser);

            if (!string.IsNullOrWhiteSpace(parentRenamedCol)
                && ownerSnapshot.ResolvedParentRowValues.TryGetValue(parentRenamedCol, out string? rawParentTenant))
            {
                string? trimmedParentTenant = string.IsNullOrWhiteSpace(rawParentTenant) ? null : rawParentTenant.Trim();
                string parentPath = !string.IsNullOrWhiteSpace(ownerSnapshot.TenantOwnershipPath)
                    ? $"{ownerSnapshot.TenantOwnershipPath}.{parentRenamedCol}"
                    : $"RequiredFk:{tableLabel}->Parent.{parentRenamedCol}";

                return ClassifyResolvedStoredTenant(
                    trimmedParentTenant,
                    resolvedOwnerUserId,
                    effectiveOwnerCreatedTenant,
                    normalizedVictimTenant,
                    normalizedAttackerTenant,
                    attackerBaselineStoredTenant,
                    successReason: "RequiredParentFkTenant",
                    resolutionPath: parentPath);
            }
        }

        // 2c. Live-DB-verified required non-audit structural parent FK where the parent table had a tenant column,
        //     but its stored value on the victim's parent row was null/empty.
        if (ownerSnapshot.HasDbTenantScopePath && !string.IsNullOrWhiteSpace(ownerSnapshot.TenantOwnershipPath))
        {
            return new RowOwnershipResolution(
                Kind: RowOwnershipKind.Shared,
                TenantId: null,
                OwnerUserId: resolvedOwnerUserId,
                Reason: "VictimRowNotTenantOwned",
                ResolutionPath: $"{ownerSnapshot.TenantOwnershipPath}=null",
                InferenceSource: SecurityFlowInferenceSources.EfModelAndSql);
        }

        // 3. No direct tenant discriminator and no verified required structural parent FK path.
        if (isDeclaredSharedTenantResource)
        {
            return new RowOwnershipResolution(
                Kind: RowOwnershipKind.Shared,
                TenantId: null,
                OwnerUserId: resolvedOwnerUserId,
                Reason: "DeclaredSharedTenantResource",
                ResolutionPath: $"Declared:SharedTenantResource:{tableLabel}",
                InferenceSource: SecurityFlowInferenceSources.DeclaredRequirement);
        }

        if (ownerSnapshot.TenantScopeEvaluatedFromModel)
        {
            return new RowOwnershipResolution(
                Kind: RowOwnershipKind.Unknown,
                TenantId: null,
                OwnerUserId: resolvedOwnerUserId,
                Reason: "NoTenantDiscriminator",
                ResolutionPath: $"ModelEvaluated:{tableLabel}:NoTenantPath",
                InferenceSource: SecurityFlowInferenceSources.EfModelAndSql);
        }

        return new RowOwnershipResolution(
            Kind: RowOwnershipKind.Unknown,
            TenantId: null,
            OwnerUserId: resolvedOwnerUserId,
            Reason: "RowOwnershipUnproven",
            ResolutionPath: $"Snapshot:{tableLabel}:NoTenantColumn",
            InferenceSource: SecurityFlowInferenceSources.ObservedRuntime);
    }

    private static RowOwnershipResolution ClassifyResolvedStoredTenant(
        string? storedTenant,
        string? ownerUserId,
        string? effectiveOwnerCreatedTenant,
        string? normalizedVictimTenant,
        string? normalizedAttackerTenant,
        string? attackerBaselineStoredTenant,
        string successReason,
        string resolutionPath)
    {
        if (string.IsNullOrWhiteSpace(storedTenant))
        {
            return new RowOwnershipResolution(
                Kind: RowOwnershipKind.Shared,
                TenantId: null,
                OwnerUserId: ownerUserId,
                Reason: "VictimRowNotTenantOwned",
                ResolutionPath: $"{resolutionPath}=null",
                InferenceSource: SecurityFlowInferenceSources.EfModelAndSql);
        }

        string? expectedVictim = !string.IsNullOrWhiteSpace(effectiveOwnerCreatedTenant)
            ? effectiveOwnerCreatedTenant
            : normalizedVictimTenant;

        bool isSystemSentinel = Guid.TryParse(storedTenant, out Guid parsedStoredGuid)
            && parsedStoredGuid == Guid.Empty
            && (string.IsNullOrWhiteSpace(expectedVictim)
                || !string.Equals(expectedVictim, storedTenant, StringComparison.OrdinalIgnoreCase));
        if (isSystemSentinel)
        {
            return new RowOwnershipResolution(
                Kind: RowOwnershipKind.Shared,
                TenantId: null,
                OwnerUserId: ownerUserId,
                Reason: "VictimRowNotTenantOwned",
                ResolutionPath: $"{resolutionPath}=SystemSentinel",
                InferenceSource: SecurityFlowInferenceSources.EfModelAndSql);
        }

        bool mismatchesOwnerCreatedBaseline = !string.IsNullOrWhiteSpace(effectiveOwnerCreatedTenant)
            && !string.Equals(storedTenant, effectiveOwnerCreatedTenant, StringComparison.OrdinalIgnoreCase);

        bool mismatchesVictimWhenAttackerBaselineAligned = string.IsNullOrWhiteSpace(effectiveOwnerCreatedTenant)
            && !string.IsNullOrWhiteSpace(normalizedVictimTenant)
            && !string.IsNullOrWhiteSpace(attackerBaselineStoredTenant)
            && !string.Equals(storedTenant, normalizedVictimTenant, StringComparison.OrdinalIgnoreCase)
            && string.Equals(attackerBaselineStoredTenant, normalizedAttackerTenant, StringComparison.OrdinalIgnoreCase);

        bool matchesAttackerInsteadOfVictim = !string.IsNullOrWhiteSpace(normalizedAttackerTenant)
            && !string.IsNullOrWhiteSpace(normalizedVictimTenant)
            && !string.Equals(normalizedAttackerTenant, normalizedVictimTenant, StringComparison.OrdinalIgnoreCase)
            && string.Equals(storedTenant, normalizedAttackerTenant, StringComparison.OrdinalIgnoreCase);

        if (mismatchesOwnerCreatedBaseline
            || mismatchesVictimWhenAttackerBaselineAligned
            || matchesAttackerInsteadOfVictim)
        {
            return new RowOwnershipResolution(
                Kind: RowOwnershipKind.Unknown,
                TenantId: null,
                OwnerUserId: ownerUserId,
                Reason: "VictimRowNotTenantOwned",
                ResolutionPath: $"{resolutionPath}={storedTenant}",
                InferenceSource: SecurityFlowInferenceSources.EfModelAndSql);
        }

        return new RowOwnershipResolution(
            Kind: RowOwnershipKind.Tenant,
            TenantId: storedTenant,
            OwnerUserId: ownerUserId,
            Reason: successReason,
            ResolutionPath: resolutionPath,
            InferenceSource: SecurityFlowInferenceSources.EfModelAndSql);
    }

    private static string? ResolveTenantColumnNameFromValues(
        IReadOnlyDictionary<string, string?> columnValues,
        string? keyValue,
        string? snapshotPkColumnName,
        string? expectedTenantValue,
        string? excludedUserValue)
    {
        string? normalizedTenant = string.IsNullOrWhiteSpace(expectedTenantValue) ? null : expectedTenantValue.Trim();
        string? normalizedUser = string.IsNullOrWhiteSpace(excludedUserValue) ? null : excludedUserValue.Trim();
        string? trimmedKey = string.IsNullOrWhiteSpace(keyValue) ? null : keyValue.Trim();

        if (!string.IsNullOrWhiteSpace(normalizedTenant))
        {
            string? dataMatchedColumn = null;
            foreach ((string colName, string? colVal) in columnValues)
            {
                if (string.IsNullOrWhiteSpace(colVal) || IsAuditActorColumnName(colName))
                {
                    continue;
                }

                string trimmedVal = colVal.Trim();
                if (!string.Equals(trimmedVal, normalizedTenant, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string normalizedCol = NormalizeColumnIdentifier(colName);
                bool isPkColumn = (!string.IsNullOrWhiteSpace(snapshotPkColumnName)
                        && string.Equals(normalizedCol, snapshotPkColumnName, StringComparison.OrdinalIgnoreCase))
                    || (PrimaryIdColumnNameHintSet.Contains(normalizedCol)
                        && !string.IsNullOrWhiteSpace(trimmedKey)
                        && string.Equals(trimmedVal, trimmedKey, StringComparison.OrdinalIgnoreCase));
                if (isPkColumn)
                {
                    continue;
                }

                bool isTenantNamedColumn = IsTenantColumnNameHint(colName);
                if (!string.IsNullOrWhiteSpace(normalizedUser)
                    && string.Equals(trimmedVal, normalizedUser, StringComparison.OrdinalIgnoreCase)
                    && !isTenantNamedColumn)
                {
                    continue;
                }

                if (isTenantNamedColumn)
                {
                    return colName;
                }

                dataMatchedColumn ??= colName;
            }

            if (!string.IsNullOrWhiteSpace(dataMatchedColumn))
            {
                return dataMatchedColumn;
            }
        }

        foreach ((string colName, _) in columnValues)
        {
            if (IsTenantColumnNameHint(colName))
            {
                return colName;
            }
        }

        return null;
    }

    private static string? ResolvePrimaryKeyColumnName(FlowEntityRowSnapshot snapshot, string? targetEntityId)
    {
        if (snapshot.ColumnValues.Count == 0)
        {
            return null;
        }

        string? expectedKey = !string.IsNullOrWhiteSpace(snapshot.KeyValue)
            ? snapshot.KeyValue.Trim()
            : !string.IsNullOrWhiteSpace(targetEntityId)
                ? targetEntityId.Trim()
                : null;
        if (string.IsNullOrWhiteSpace(expectedKey))
        {
            return null;
        }

        string? entityPrefix = !string.IsNullOrWhiteSpace(snapshot.EntityTypeName)
            ? snapshot.EntityTypeName.Replace("Entity", string.Empty, StringComparison.OrdinalIgnoreCase).Trim()
            : null;

        foreach ((string colName, string? colVal) in snapshot.ColumnValues)
        {
            if (string.IsNullOrWhiteSpace(colVal)
                || !string.Equals(colVal.Trim(), expectedKey, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string normalized = NormalizeColumnIdentifier(colName);
            if (PrimaryIdColumnNameHintSet.Contains(normalized)
                || (!string.IsNullOrWhiteSpace(entityPrefix)
                    && string.Equals(normalized, $"{entityPrefix}Id", StringComparison.OrdinalIgnoreCase)))
            {
                return normalized;
            }
        }

        return null;
    }
}
