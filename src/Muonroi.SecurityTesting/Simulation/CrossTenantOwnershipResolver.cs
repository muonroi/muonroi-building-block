namespace Muonroi.SecurityTesting.Simulation;

/// <summary>
/// Classification of a database row's tenant ownership as determined by <see cref="CrossTenantOwnershipResolver"/>.
/// </summary>
public enum RowOwnershipKind
{
    /// <summary>
    /// The row has a verified tenant discriminator value read directly from the row itself, from a value-verified
    /// incoming link/join table, or from a parent row traversed via a required, non-audit structural foreign key.
    /// </summary>
    Tenant,

    /// <summary>
    /// The row is explicitly non-tenant-isolated (single-tenant audit profile, declared shared tenant resource,
    /// shared across multiple tenants in a verified link table, or a tenant-scoped table row whose stored tenant
    /// discriminator is null/empty or a system sentinel).
    /// </summary>
    Shared,

    /// <summary>
    /// Tenant ownership could not be positively proven (no direct tenant column, no verified incoming link table,
    /// and no required structural parent FK leading to a tenant-scoped entity, unobservable row, or conflicting tenant attribution).
    /// </summary>
    Unknown
}

/// <summary>
/// Provenance classification describing how a row's tenant ownership was proven by <see cref="CrossTenantOwnershipResolver"/>.
/// </summary>
public enum RowOwnershipProofSource
{
    /// <summary>
    /// No tenant ownership proof was established (non-tenant or unresolved row).
    /// </summary>
    None = 0,

    /// <summary>
    /// Tenant value was read directly from a verified tenant discriminator column on the target row itself.
    /// </summary>
    DirectColumn = 1,

    /// <summary>
    /// Tenant value was read from an incoming link/join table positively verified by distinct owner and attacker values.
    /// </summary>
    VerifiedLinkTable = 2,

    /// <summary>
    /// Tenant value was inferred solely through an outgoing required non-audit foreign key to a parent table,
    /// with neither an observed application SQL parent-tenant filter nor a user declaration confirming ownership.
    /// Findings using this proof source are capped at <see cref="MSecuritySeverity.High"/> and labeled as needing ownership confirmation.
    /// </summary>
    ParentFkUnconfirmed = 3,

    /// <summary>
    /// Tenant value was inferred through an outgoing required non-audit foreign key to a parent table AND
    /// positively confirmed either by an observed application SQL query filtering by that parent's tenant column
    /// or by an explicit user declaration in <c>DeclaredParentTenantOwnershipPaths</c>.
    /// </summary>
    ParentFkConfirmedByAppOrUser = 4,

    /// <summary>
    /// Tenant value was read from an incoming child/history table with extra non-key payload columns
    /// (more than 2 domain columns), no composite primary key or unique index on <c>(RefColumn, TenantColumn)</c>,
    /// and neither an observed application SQL filter nor a user declaration confirming ownership.
    /// Findings using this proof source are capped at <see cref="MSecuritySeverity.High"/> and labeled as needing ownership confirmation.
    /// </summary>
    IncomingLinkTableUnconfirmed = 5
}

/// <summary>
/// Represents a single traversed outgoing required non-audit foreign-key path from a target row to a parent row.
/// </summary>
/// <param name="FkKey">Deterministic path key identifying the foreign-key chain (for example <c>ParentId-&gt;ParentTable</c>).</param>
/// <param name="PathDescription">Human-readable diagnostic path description (for example <c>RequiredFk:ChildTable.ParentId-&gt;ParentTable</c>).</param>
/// <param name="PrincipalTableName">Database table name (or entity name) of the reached principal/parent table.</param>
/// <param name="TenantColumnName">Matched canonical tenant hint column name on the parent row, if any.</param>
/// <param name="ResolvedTenantValue">Trimmed stored tenant value read from <paramref name="TenantColumnName"/> on the parent row, if any.</param>
/// <param name="ParentRowValues">Raw column values of the parent row (enables value-first renamed tenant column matching with multi-row corroboration).</param>
public sealed record ResolvedParentFkPath(
    string FkKey,
    string PathDescription,
    string PrincipalTableName,
    string? TenantColumnName,
    string? ResolvedTenantValue,
    IReadOnlyDictionary<string, string?>? ParentRowValues);

/// <summary>
/// Represents live database evidence gathered from a candidate incoming link/join table that references rows in a target table.
/// </summary>
/// <param name="LinkTableName">Database table name (or entity name) of the candidate link/join table.</param>
/// <param name="RefColumnName">Column/property name in the link table referencing the target table's primary key.</param>
/// <param name="TenantColumnName">Candidate tenant column/property name in the link table.</param>
/// <param name="TargetActiveTenants">Distinct non-empty active (non-soft-deleted) tenant values linked to the specific target row.</param>
/// <param name="ActiveTargetEntityLinks">Sample of active <c>(RefKey, TenantValue)</c> pairs whose <c>RefKey</c> was verified via <c>INNER JOIN</c> to exist as a real PK in the target table.</param>
/// <param name="DomainColumnCount">Total number of non-surrogate, non-audit, non-soft-delete domain columns in the candidate link table (a pure binary link table has 2).</param>
/// <param name="HasUniqueOrCompositeKeyOnRefAndTenant">Whether EF metadata defines a primary key, alternate key, or unique index strictly covering <c>(RefColumnName, TenantColumnName)</c>.</param>
/// <param name="HasAppendOnlyTimestampWithoutMutationAudit">Whether the candidate table has a creation/event timestamp column without mutable-entity update/soft-delete columns (append-only log/history shape).</param>
public sealed record CandidateIncomingLinkEvidence(
    string LinkTableName,
    string RefColumnName,
    string TenantColumnName,
    IReadOnlyList<string> TargetActiveTenants,
    IReadOnlyList<KeyValuePair<string, string>> ActiveTargetEntityLinks,
    int DomainColumnCount = 2,
    bool HasUniqueOrCompositeKeyOnRefAndTenant = false,
    bool HasAppendOnlyTimestampWithoutMutationAudit = false);

/// <summary>
/// Captures runtime SQL proof that the application itself queries or filters a child table by a joined parent table's tenant column.
/// </summary>
/// <param name="ChildTableName">Child table name observed in the SQL <c>FROM</c>/<c>UPDATE</c>/<c>DELETE</c> clause.</param>
/// <param name="ParentTableName">Joined parent table name observed in the SQL <c>JOIN</c> clause.</param>
/// <param name="ParentTenantColumnName">Parent table column filtered against a caller tenant value in <c>WHERE</c>/<c>ON</c>.</param>
/// <param name="SqlExcerpt">Normalized, truncated excerpt of the observed application SQL query.</param>
public sealed record ObservedParentTenantFilterProof(
    string ChildTableName,
    string ParentTableName,
    string ParentTenantColumnName,
    string SqlExcerpt);

/// <summary>
/// Captures runtime SQL proof that the application itself queries or filters a table by a caller user identifier column.
/// </summary>
/// <param name="TableName">Database table name observed in the SQL <c>FROM</c>/<c>UPDATE</c>/<c>DELETE</c> clause.</param>
/// <param name="UserColumnName">Non-audit user column filtered against a caller user value in <c>WHERE</c>.</param>
/// <param name="SqlExcerpt">Normalized, truncated excerpt of the observed application SQL query.</param>
public sealed record ObservedUserOwnershipFilterProof(
    string TableName,
    string UserColumnName,
    string SqlExcerpt);

/// <summary>
/// Result of resolving a single database row's tenant ownership via <see cref="CrossTenantOwnershipResolver"/>.
/// </summary>
/// <param name="Kind">Resolved ownership classification (<see cref="RowOwnershipKind.Tenant"/>, <see cref="RowOwnershipKind.Shared"/>, or <see cref="RowOwnershipKind.Unknown"/>).</param>
/// <param name="TenantId">Resolved stored tenant identifier when <paramref name="Kind"/> is <see cref="RowOwnershipKind.Tenant"/>; otherwise <see langword="null"/>.</param>
/// <param name="OwnerUserId">Optional non-audit owner user identifier read directly from the row when present.</param>
/// <param name="Reason">Machine-readable reason code describing how ownership was resolved or why it could not be proven.</param>
/// <param name="ResolutionPath">Diagnostic path showing which column, verified link table, or required foreign-key chain produced the resolution.</param>
/// <param name="InferenceSource">Provenance source (<see cref="SecurityFlowInferenceSources.DeclaredRequirement"/>, <see cref="SecurityFlowInferenceSources.EfModelAndSql"/>, or <see cref="SecurityFlowInferenceSources.ObservedRuntime"/>).</param>
/// <param name="ProofSource">Provenance tier indicating whether ownership was proven directly, via a verified link table, via an unconfirmed parent FK, or via a confirmed parent FK.</param>
/// <param name="ConfirmationEvidence">Optional confirmation or warning evidence string (for example app SQL excerpt, user declaration, or unconfirmed parent FK label).</param>
public sealed record RowOwnershipResolution(
    RowOwnershipKind Kind,
    string? TenantId,
    string? OwnerUserId,
    string Reason,
    string ResolutionPath,
    string InferenceSource,
    RowOwnershipProofSource ProofSource = RowOwnershipProofSource.None,
    string? ConfirmationEvidence = null)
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
/// Ownership is determined strictly from real stored tenant values read from the row itself, from a value-verified
/// incoming link/join table, or from live parent rows reachable through required, non-audit structural foreign keys.
/// Column names act only as read hints, never as proof.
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
    /// <summary>
    /// Standard confirmation evidence emitted when tenant ownership was inferred solely through an unconfirmed parent FK.
    /// </summary>
    internal const string UnconfirmedParentFkEvidence =
        "OwnershipConfirmationRequired=True; Label=needs ownership confirmation (cần xác nhận quan hệ sở hữu)";

    internal const string UnconfirmedIncomingLinkEvidence =
        "IncomingLinkTableOwnershipUnconfirmed=True; OwnershipConfirmationRequired=True; Label=needs ownership confirmation (cần xác nhận quan hệ sở hữu)";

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
    /// <param name="scannerWrittenColumns">Optional set of column/property names written by the scanner (excluded from non-hint value matching).</param>
    /// <returns>The matched column name in <paramref name="snapshot"/>, or <see langword="null"/> if none found.</returns>
    public static string? ResolveDirectTenantColumnName(
        FlowEntityRowSnapshot? snapshot,
        string? snapshotPkColumnName,
        string? expectedTenantValue = null,
        string? excludedUserValue = null,
        IReadOnlySet<string>? scannerWrittenColumns = null)
    {
        if (snapshot is not { Found: true } || snapshot.ColumnValues.Count == 0)
        {
            return null;
        }

        HashSet<string>? excludedCols = MergeNormalizedColumnSet(scannerWrittenColumns, snapshot.ScannerWrittenColumns);
        return ResolveTenantColumnNameFromValues(
            snapshot.ColumnValues,
            snapshot.KeyValue,
            snapshotPkColumnName,
            expectedTenantValue,
            excludedUserValue,
            excludedCols);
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
    /// <param name="scannerWrittenColumns">Optional set of column/property names written by the scanner (excluded from non-hint value matching).</param>
    /// <param name="entityOwnershipResolver">Optional EF Core <see cref="SecurityEntityOwnershipResolver"/> for model-first owner FK discovery.</param>
    /// <returns>The matched non-audit owner-user column name, or <see langword="null"/> if none found.</returns>
    public static string? ResolveDirectOwnerUserColumnName(
        FlowEntityRowSnapshot? snapshot,
        string? snapshotPkColumnName,
        string? tenantColumnName = null,
        string? expectedUserValue = null,
        string? excludedTenantValue = null,
        IReadOnlySet<string>? scannerWrittenColumns = null,
        SecurityEntityOwnershipResolver? entityOwnershipResolver = null)
    {
        if (snapshot is not { Found: true } || snapshot.ColumnValues.Count == 0)
        {
            return null;
        }

        // Aspect 2 Step 2 (Model-First): When the host's EF Core IModel maps this table and knows
        // discovered user entities, use declared FK structure rather than value-matching short integers
        // (prevents unowned catalog columns like Provider=1 or IsDefault=1 from matching victimUserId="1").
        if (entityOwnershipResolver is { HasDiscoveredUserTables: true })
        {
            TableUserOwnershipInfo? tableInfo = entityOwnershipResolver.GetTableOwnership(
                snapshot.TableName ?? snapshot.EntityTypeName);
            if (tableInfo is not null)
            {
                if (tableInfo.IsUnownedInModel || tableInfo.IsRbacTable)
                {
                    return null;
                }

                if (tableInfo.IsUserTable && tableInfo.PrimaryKeyColumns.Count > 0)
                {
                    return tableInfo.PrimaryKeyColumns[0];
                }

                if (tableInfo.UserOwnershipHopCount == 1 && tableInfo.DirectUserFkColumns.Count > 0)
                {
                    return tableInfo.DirectUserFkColumns[0];
                }
            }
        }

        string? normalizedUser = string.IsNullOrWhiteSpace(expectedUserValue) ? null : expectedUserValue.Trim();
        string? normalizedTenant = string.IsNullOrWhiteSpace(excludedTenantValue) ? null : excludedTenantValue.Trim();
        string? trimmedKey = string.IsNullOrWhiteSpace(snapshot.KeyValue) ? null : snapshot.KeyValue.Trim();
        HashSet<string>? excludedCols = MergeNormalizedColumnSet(scannerWrittenColumns, snapshot.ScannerWrittenColumns);
        bool isSmallNumericOrBooleanUserValue = !string.IsNullOrWhiteSpace(normalizedUser)
            && ((int.TryParse(normalizedUser, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedSmallInt)
                 && parsedSmallInt >= 0 && parsedSmallInt < 100)
                || normalizedUser.Equals("true", StringComparison.OrdinalIgnoreCase)
                || normalizedUser.Equals("false", StringComparison.OrdinalIgnoreCase));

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
                if (!isOwnerNamedColumn
                    && excludedCols is { Count: > 0 }
                    && excludedCols.Contains(normalizedCol))
                {
                    continue;
                }

                // Never guess a non-hint column from a small integer (0..99) or boolean value (e.g. Provider=1, IsDefault=1).
                if (!isOwnerNamedColumn && isSmallNumericOrBooleanUserValue)
                {
                    continue;
                }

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
    /// first, then verified incoming link tables, then multi-path or legacy required structural parent FK paths.
    /// </summary>
    /// <param name="snapshot">Captured row snapshot.</param>
    /// <param name="preferredDirectTenantColumn">Optional already-resolved direct tenant column name.</param>
    /// <param name="expectedTenantValue">Optional expected tenant value used for value-first renamed column lookup.</param>
    /// <param name="excludedUserValue">Optional user value to avoid matching as a renamed tenant column.</param>
    /// <param name="resolvedTenantValue">Outputs the trimmed stored tenant value (or <see langword="null"/> when empty/null).</param>
    /// <param name="preferredParentFkKey">Optional preferred parent FK key (from owner resolution) used to disambiguate multi-parent snapshots.</param>
    /// <param name="preferredLinkTableName">Optional preferred verified link table name (from owner resolution).</param>
    /// <param name="scannerWrittenColumns">Optional set of scanner-written columns to exclude from non-hint direct value matching.</param>
    /// <returns><see langword="true"/> when the row has a direct tenant column, a verified incoming link tenant, or a non-conflicting required parent FK tenant column; otherwise <see langword="false"/>.</returns>
    public static bool TryReadEffectiveRowTenant(
        FlowEntityRowSnapshot? snapshot,
        string? preferredDirectTenantColumn,
        string? expectedTenantValue,
        string? excludedUserValue,
        out string? resolvedTenantValue,
        string? preferredParentFkKey = null,
        string? preferredLinkTableName = null,
        IReadOnlySet<string>? scannerWrittenColumns = null)
    {
        resolvedTenantValue = null;
        if (snapshot is not { Found: true })
        {
            return false;
        }

        // 1. Explicit preferred direct column.
        if (!string.IsNullOrWhiteSpace(preferredDirectTenantColumn)
            && snapshot.ColumnValues.TryGetValue(preferredDirectTenantColumn, out string? prefVal))
        {
            resolvedTenantValue = string.IsNullOrWhiteSpace(prefVal) ? null : prefVal.Trim();
            return true;
        }

        // 2. Explicit preferred incoming link table (from owner resolution).
        if (!string.IsNullOrWhiteSpace(preferredLinkTableName)
            && snapshot.CandidateIncomingLinks is { Count: > 0 })
        {
            foreach (CandidateIncomingLinkEvidence link in snapshot.CandidateIncomingLinks)
            {
                if (!string.Equals(link.LinkTableName, preferredLinkTableName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                List<string> distinctTenants = link.TargetActiveTenants
                    .Where(static t => !string.IsNullOrWhiteSpace(t))
                    .Select(static t => t.Trim())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                if (distinctTenants.Count == 1)
                {
                    resolvedTenantValue = distinctTenants[0];
                    return true;
                }

                if (distinctTenants.Count > 1)
                {
                    // Shared across multiple tenants -> null (not single-tenant owned).
                    resolvedTenantValue = null;
                    return true;
                }
            }
        }

        // 3. Explicit preferred parent FK key (from owner resolution).
        if (!string.IsNullOrWhiteSpace(preferredParentFkKey)
            && snapshot.ResolvedParentFkPaths is { Count: > 0 })
        {
            foreach (ResolvedParentFkPath path in snapshot.ResolvedParentFkPaths)
            {
                if (!string.Equals(path.FkKey, preferredParentFkKey, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(path.TenantColumnName))
                {
                    resolvedTenantValue = string.IsNullOrWhiteSpace(path.ResolvedTenantValue)
                        ? null
                        : path.ResolvedTenantValue.Trim();
                    return true;
                }

                if (path.ParentRowValues is { Count: > 0 })
                {
                    string? parentCol = ResolveTenantColumnNameFromValues(
                        path.ParentRowValues,
                        keyValue: null,
                        snapshotPkColumnName: null,
                        expectedTenantValue: expectedTenantValue,
                        excludedUserValue: excludedUserValue,
                        excludedColumns: null);
                    if (!string.IsNullOrWhiteSpace(parentCol)
                        && path.ParentRowValues.TryGetValue(parentCol, out string? parentVal))
                    {
                        resolvedTenantValue = string.IsNullOrWhiteSpace(parentVal) ? null : parentVal.Trim();
                        return true;
                    }
                }
            }
        }

        // 4. Direct tenant column on snapshot.
        string? directCol = ResolveDirectTenantColumnName(
            snapshot,
            snapshotPkColumnName: null,
            expectedTenantValue: expectedTenantValue,
            excludedUserValue: excludedUserValue,
            scannerWrittenColumns: scannerWrittenColumns);
        if (!string.IsNullOrWhiteSpace(directCol)
            && snapshot.ColumnValues.TryGetValue(directCol, out string? directVal))
        {
            resolvedTenantValue = string.IsNullOrWhiteSpace(directVal) ? null : directVal.Trim();
            return true;
        }

        // 5. Unambiguous single-tenant incoming link table when no preferred link was specified.
        if (snapshot.CandidateIncomingLinks is { Count: > 0 })
        {
            HashSet<string> linkTenants = new(StringComparer.OrdinalIgnoreCase);
            bool anyShared = false;
            foreach (CandidateIncomingLinkEvidence link in snapshot.CandidateIncomingLinks)
            {
                List<string> distinctTenants = link.TargetActiveTenants
                    .Where(static t => !string.IsNullOrWhiteSpace(t))
                    .Select(static t => t.Trim())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                if (distinctTenants.Count > 1)
                {
                    anyShared = true;
                }
                else if (distinctTenants.Count == 1)
                {
                    linkTenants.Add(distinctTenants[0]);
                }
            }

            if (!anyShared && linkTenants.Count == 1)
            {
                resolvedTenantValue = linkTenants.First();
                return true;
            }
        }

        // 6. Multi-path ResolvedParentFkPaths (only when unambiguous / non-conflicting).
        if (snapshot.ResolvedParentFkPaths is { Count: > 0 })
        {
            HashSet<string> distinctParentTenants = new(StringComparer.OrdinalIgnoreCase);
            bool anyHadTenantCol = false;
            foreach (ResolvedParentFkPath path in snapshot.ResolvedParentFkPaths)
            {
                if (!string.IsNullOrWhiteSpace(path.TenantColumnName))
                {
                    anyHadTenantCol = true;
                    if (!string.IsNullOrWhiteSpace(path.ResolvedTenantValue))
                    {
                        distinctParentTenants.Add(path.ResolvedTenantValue.Trim());
                    }
                }
                else if (path.ParentRowValues is { Count: > 0 })
                {
                    string? parentCol = ResolveTenantColumnNameFromValues(
                        path.ParentRowValues,
                        keyValue: null,
                        snapshotPkColumnName: null,
                        expectedTenantValue: expectedTenantValue,
                        excludedUserValue: excludedUserValue,
                        excludedColumns: null);
                    if (!string.IsNullOrWhiteSpace(parentCol)
                        && path.ParentRowValues.TryGetValue(parentCol, out string? parentVal))
                    {
                        anyHadTenantCol = true;
                        if (!string.IsNullOrWhiteSpace(parentVal))
                        {
                            distinctParentTenants.Add(parentVal.Trim());
                        }
                    }
                }
            }

            if (distinctParentTenants.Count == 1)
            {
                resolvedTenantValue = distinctParentTenants.First();
                return true;
            }

            if (distinctParentTenants.Count > 1)
            {
                // Conflicting parent FK paths without a preferred FK key -> refuse to guess!
                return false;
            }

            if (anyHadTenantCol)
            {
                resolvedTenantValue = null;
                return true;
            }
        }

        // 7. Legacy single-path fallback fields (for unit tests constructing snapshots directly).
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
                excludedUserValue: excludedUserValue,
                excludedColumns: null);
            if (!string.IsNullOrWhiteSpace(parentCol)
                && snapshot.ResolvedParentRowValues.TryGetValue(parentCol, out string? parentVal))
            {
                resolvedTenantValue = string.IsNullOrWhiteSpace(parentVal) ? null : parentVal.Trim();
                return true;
            }
        }

        if (snapshot.HasDbTenantScopePath && !string.IsNullOrWhiteSpace(snapshot.TenantOwnershipPath))
        {
            resolvedTenantValue = null;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Extracts the winning parent FK key from a <see cref="RowOwnershipResolution"/> when ownership resolved via a parent FK path.
    /// </summary>
    internal static string? TryExtractResolvedParentFkKey(
        RowOwnershipResolution? resolution,
        FlowEntityRowSnapshot? ownerSnapshot)
    {
        if (resolution is null
            || resolution.Kind != RowOwnershipKind.Tenant
            || resolution.ProofSource is not (RowOwnershipProofSource.ParentFkUnconfirmed or RowOwnershipProofSource.ParentFkConfirmedByAppOrUser)
            || ownerSnapshot?.ResolvedParentFkPaths is not { Count: > 0 })
        {
            return null;
        }

        string pathText = resolution.ResolutionPath ?? string.Empty;
        foreach (ResolvedParentFkPath path in ownerSnapshot.ResolvedParentFkPaths)
        {
            if (!string.IsNullOrWhiteSpace(path.PathDescription)
                && pathText.StartsWith(path.PathDescription, StringComparison.OrdinalIgnoreCase))
            {
                return path.FkKey;
            }
        }

        foreach (ResolvedParentFkPath path in ownerSnapshot.ResolvedParentFkPaths)
        {
            if (!string.IsNullOrWhiteSpace(path.FkKey)
                && pathText.Contains(path.FkKey, StringComparison.OrdinalIgnoreCase))
            {
                return path.FkKey;
            }
        }

        return null;
    }

    /// <summary>
    /// Extracts the winning verified link table name from a <see cref="RowOwnershipResolution"/> when ownership resolved via an incoming link table.
    /// </summary>
    internal static string? TryExtractResolvedLinkTableName(RowOwnershipResolution? resolution)
    {
        if (resolution is null
            || resolution.Kind != RowOwnershipKind.Tenant
            || resolution.ProofSource != RowOwnershipProofSource.VerifiedLinkTable
            || string.IsNullOrWhiteSpace(resolution.ResolutionPath))
        {
            return null;
        }

        const string prefix = "VerifiedLinkTable:";
        string pathText = resolution.ResolutionPath;
        if (!pathText.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        int openParen = pathText.IndexOf('(', prefix.Length);
        return openParen > prefix.Length
            ? pathText[prefix.Length..openParen].Trim()
            : pathText[prefix.Length..].Trim();
    }

    /// <summary>
    /// Resolves tenant ownership for a single target database row snapshot using the 3-priority pipeline:
    /// (1) direct tenant column on the row itself (with scanner-written exclusion and multi-row corroboration for non-hint columns),
    /// (2) incoming link/join table verified by distinct owner and attacker values, and
    /// (3) outgoing required non-audit structural parent FK paths (order-independent, conflict-checked, and classified into
    /// <see cref="RowOwnershipProofSource.ParentFkConfirmedByAppOrUser"/> vs <see cref="RowOwnershipProofSource.ParentFkUnconfirmed"/>).
    /// </summary>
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
        string? targetEntityId = null,
        IReadOnlySet<string>? scannerWrittenColumns = null,
        IReadOnlyList<ObservedParentTenantFilterProof>? appProvenParentTenantFilters = null,
        IReadOnlySet<string>? declaredParentTenantOwnershipPaths = null,
        string? attackerUserId = null,
        string? attackerBaselineEntityId = null)
    {
        if (isSingleTenantProfile)
        {
            return new RowOwnershipResolution(
                Kind: RowOwnershipKind.Shared,
                TenantId: null,
                OwnerUserId: null,
                Reason: "SingleTenantProfile",
                ResolutionPath: "Profile:SingleTenant",
                InferenceSource: SecurityFlowInferenceSources.DeclaredRequirement,
                ProofSource: RowOwnershipProofSource.None);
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
                    InferenceSource: SecurityFlowInferenceSources.DeclaredRequirement,
                    ProofSource: RowOwnershipProofSource.None);
            }

            return new RowOwnershipResolution(
                Kind: RowOwnershipKind.Unknown,
                TenantId: null,
                OwnerUserId: null,
                Reason: "RowOwnershipUnproven",
                ResolutionPath: $"Snapshot:{ownerSnapshot?.ObservationSource ?? "Null"}:NotFound",
                InferenceSource: SecurityFlowInferenceSources.ObservedRuntime,
                ProofSource: RowOwnershipProofSource.None);
        }

        string? normalizedVictimTenant = string.IsNullOrWhiteSpace(victimTenantId) ? null : victimTenantId.Trim();
        string? normalizedAttackerTenant = string.IsNullOrWhiteSpace(attackerTenantId) ? null : attackerTenantId.Trim();
        string? normalizedVictimUser = string.IsNullOrWhiteSpace(victimUserId) ? null : victimUserId.Trim();
        string? normalizedAttackerUser = string.IsNullOrWhiteSpace(attackerUserId) ? null : attackerUserId.Trim();
        string? explicitOwnerCreatedStoredTenant = string.IsNullOrWhiteSpace(ownerCreatedStoredTenant)
            ? null
            : ownerCreatedStoredTenant.Trim();
        string? expectedVictimValueForLookup = explicitOwnerCreatedStoredTenant ?? normalizedVictimTenant;

        bool hasDistinctCallerTenants = !string.IsNullOrWhiteSpace(normalizedAttackerTenant)
            && !string.IsNullOrWhiteSpace(expectedVictimValueForLookup)
            && !string.Equals(normalizedAttackerTenant, expectedVictimValueForLookup, StringComparison.OrdinalIgnoreCase);

        string? pkCol = ResolvePrimaryKeyColumnName(ownerSnapshot, targetEntityId);
        HashSet<string>? mergedScannerWritten = MergeNormalizedColumnSet(
            scannerWrittenColumns,
            ownerSnapshot.ScannerWrittenColumns);
        string tableLabel = ownerSnapshot.TableName ?? ownerSnapshot.EntityTypeName ?? "unknown";

        // =========================================================================
        // Priority 0: Tier-3 physically isolated database-per-tenant proof (U2)
        // Verified at runtime by FlowDataStateOracle: victim tenant DB != attacker tenant DB
        // AND target row exists in victim tenant DB while absent in attacker tenant DB.
        // =========================================================================
        if (!string.IsNullOrWhiteSpace(ownerSnapshot.IsolatedTenantDatabaseTenantId))
        {
            string isoTenant = ownerSnapshot.IsolatedTenantDatabaseTenantId.Trim();
            string dbLabel = !string.IsNullOrWhiteSpace(ownerSnapshot.IsolatedTenantDatabaseName)
                ? ownerSnapshot.IsolatedTenantDatabaseName.Trim()
                : "tenant-db";
            return new RowOwnershipResolution(
                Kind: RowOwnershipKind.Tenant,
                TenantId: isoTenant,
                OwnerUserId: null,
                Reason: "TenantOwnedIsolatedDatabase",
                ResolutionPath: $"IsolatedTenantDatabase:{tableLabel}({dbLabel})",
                InferenceSource: SecurityFlowInferenceSources.EfModelAndSql,
                ProofSource: RowOwnershipProofSource.DirectColumn);
        }

        // =========================================================================
        // Priority 1: Direct tenant column on the target row (K2 Req 3)
        // =========================================================================
        DirectTenantColumnDetection directDetection = DetectDirectTenantColumns(
            ownerSnapshot,
            pkCol,
            expectedVictimValueForLookup,
            normalizedAttackerTenant,
            normalizedVictimUser,
            normalizedAttackerUser,
            hasDistinctCallerTenants,
            mergedScannerWritten,
            ownerCreatedBaselineSnapshot,
            attackerBaselineSnapshot);

        string? ownerUserCol = ResolveDirectOwnerUserColumnName(
            ownerSnapshot,
            pkCol,
            directDetection.SelectedColumnName,
            normalizedVictimUser,
            normalizedVictimTenant);
        string? resolvedOwnerUserId = !string.IsNullOrWhiteSpace(ownerUserCol)
            && ownerSnapshot.ColumnValues.TryGetValue(ownerUserCol, out string? rawOwnerUser)
            && !string.IsNullOrWhiteSpace(rawOwnerUser)
            ? rawOwnerUser.Trim()
            : null;

        if (directDetection.HasConflict)
        {
            return new RowOwnershipResolution(
                Kind: RowOwnershipKind.Unknown,
                TenantId: null,
                OwnerUserId: resolvedOwnerUserId,
                Reason: "ConflictingTenantPaths",
                ResolutionPath: $"ConflictingDirectColumns:{tableLabel}[{directDetection.ConflictSummary}]",
                InferenceSource: SecurityFlowInferenceSources.EfModelAndSql,
                ProofSource: RowOwnershipProofSource.None);
        }

        if (!string.IsNullOrWhiteSpace(directDetection.SelectedColumnName))
        {
            string directCol = directDetection.SelectedColumnName;
            string? storedTenant = ownerSnapshot.ColumnValues.TryGetValue(directCol, out string? rawStored)
                && !string.IsNullOrWhiteSpace(rawStored)
                ? rawStored.Trim()
                : null;

            string? directOwnerCreatedTenant = explicitOwnerCreatedStoredTenant;
            if (string.IsNullOrWhiteSpace(directOwnerCreatedTenant)
                && ownerCreatedBaselineSnapshot is { Found: true }
                && ownerCreatedBaselineSnapshot.ColumnValues.TryGetValue(directCol, out string? rawOwnerCreated)
                && !string.IsNullOrWhiteSpace(rawOwnerCreated))
            {
                directOwnerCreatedTenant = rawOwnerCreated.Trim();
            }

            string? directAttackerBaselineTenant = null;
            if (attackerBaselineSnapshot is { Found: true }
                && attackerBaselineSnapshot.ColumnValues.TryGetValue(directCol, out string? rawAttackerBaseline)
                && !string.IsNullOrWhiteSpace(rawAttackerBaseline))
            {
                directAttackerBaselineTenant = rawAttackerBaseline.Trim();
            }

            string directPath = $"DirectColumn:{tableLabel}.{directCol}";
            return ClassifyResolvedStoredTenant(
                storedTenant,
                resolvedOwnerUserId,
                directOwnerCreatedTenant,
                normalizedVictimTenant,
                normalizedAttackerTenant,
                directAttackerBaselineTenant,
                successReason: "DirectTenantColumn",
                resolutionPath: directPath,
                successProofSource: RowOwnershipProofSource.DirectColumn);
        }

        // =========================================================================
        // Priority 2: Incoming link/join tables verified by values (K3 + L2)
        // =========================================================================
        if (ownerSnapshot.CandidateIncomingLinks is { Count: > 0 })
        {
            RowOwnershipResolution? linkResolution = ResolveFromCandidateIncomingLinks(
                ownerSnapshot,
                tableLabel,
                resolvedOwnerUserId,
                expectedVictimValueForLookup,
                explicitOwnerCreatedStoredTenant,
                normalizedVictimTenant,
                normalizedAttackerTenant,
                normalizedVictimUser,
                normalizedAttackerUser,
                targetEntityId,
                ownerCreatedBaselineSnapshot,
                attackerBaselineSnapshot,
                attackerBaselineEntityId,
                appProvenParentTenantFilters,
                declaredParentTenantOwnershipPaths);

            if (linkResolution is not null)
            {
                return linkResolution;
            }
        }

        // =========================================================================
        // Priority 3: Outgoing required non-audit parent FK paths (K1 + K2)
        // =========================================================================
        List<ResolvedParentFkPath> parentPaths = CollectEffectiveParentFkPaths(ownerSnapshot, tableLabel);
        if (parentPaths.Count > 0)
        {
            RowOwnershipResolution? parentResolution = ResolveFromParentFkPaths(
                ownerSnapshot,
                parentPaths,
                tableLabel,
                resolvedOwnerUserId,
                expectedVictimValueForLookup,
                explicitOwnerCreatedStoredTenant,
                normalizedVictimTenant,
                normalizedAttackerTenant,
                normalizedVictimUser,
                hasDistinctCallerTenants,
                ownerCreatedBaselineSnapshot,
                attackerBaselineSnapshot,
                appProvenParentTenantFilters,
                declaredParentTenantOwnershipPaths);

            if (parentResolution is not null)
            {
                return parentResolution;
            }
        }

        // =========================================================================
        // Priority 4: No direct tenant column, no verified link table, no parent FK path
        // =========================================================================
        if (isDeclaredSharedTenantResource)
        {
            return new RowOwnershipResolution(
                Kind: RowOwnershipKind.Shared,
                TenantId: null,
                OwnerUserId: resolvedOwnerUserId,
                Reason: "DeclaredSharedTenantResource",
                ResolutionPath: $"Declared:SharedTenantResource:{tableLabel}",
                InferenceSource: SecurityFlowInferenceSources.DeclaredRequirement,
                ProofSource: RowOwnershipProofSource.None);
        }

        if (ownerSnapshot.TenantScopeEvaluatedFromModel)
        {
            return new RowOwnershipResolution(
                Kind: RowOwnershipKind.Unknown,
                TenantId: null,
                OwnerUserId: resolvedOwnerUserId,
                Reason: "NoTenantDiscriminator",
                ResolutionPath: $"ModelEvaluated:{tableLabel}:NoTenantPath",
                InferenceSource: SecurityFlowInferenceSources.EfModelAndSql,
                ProofSource: RowOwnershipProofSource.None);
        }

        return new RowOwnershipResolution(
            Kind: RowOwnershipKind.Unknown,
            TenantId: null,
            OwnerUserId: resolvedOwnerUserId,
            Reason: "RowOwnershipUnproven",
            ResolutionPath: $"Snapshot:{tableLabel}:NoTenantColumn",
            InferenceSource: SecurityFlowInferenceSources.ObservedRuntime,
            ProofSource: RowOwnershipProofSource.None);
    }

    private readonly record struct DirectTenantColumnDetection(
        string? SelectedColumnName,
        bool HasConflict,
        string? ConflictSummary);

    private static DirectTenantColumnDetection DetectDirectTenantColumns(
        FlowEntityRowSnapshot ownerSnapshot,
        string? pkCol,
        string? expectedVictimValueForLookup,
        string? normalizedAttackerTenant,
        string? normalizedVictimUser,
        string? normalizedAttackerUser,
        bool hasDistinctCallerTenants,
        HashSet<string>? mergedScannerWritten,
        FlowEntityRowSnapshot? ownerCreatedBaselineSnapshot,
        FlowEntityRowSnapshot? attackerBaselineSnapshot)
    {
        // 1a. Canonical hint columns are always eligible (unless audit actor, already excluded by IsTenantColumnNameHint).
        List<(string ColName, string? Value)> hintColumns = [];
        foreach ((string colName, string? rawVal) in ownerSnapshot.ColumnValues.OrderBy(static kvp => kvp.Key, StringComparer.Ordinal))
        {
            if (IsTenantColumnNameHint(colName))
            {
                string? trimmedVal = string.IsNullOrWhiteSpace(rawVal) ? null : rawVal.Trim();
                hintColumns.Add((colName, trimmedVal));
            }
        }

        if (hintColumns.Count > 0)
        {
            List<(string ColName, string Value)> nonEmptyHints = hintColumns
                .Where(static h => !string.IsNullOrWhiteSpace(h.Value))
                .Select(static h => (h.ColName, h.Value ?? string.Empty))
                .ToList();

            List<string> distinctValues = nonEmptyHints
                .Select(static h => h.Value)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (distinctValues.Count > 1)
            {
                string summary = string.Join(",", nonEmptyHints.Select(static h => $"{h.ColName}={h.Value}"));
                return new DirectTenantColumnDetection(null, HasConflict: true, ConflictSummary: summary);
            }

            if (nonEmptyHints.Count > 0)
            {
                return new DirectTenantColumnDetection(nonEmptyHints[0].ColName, HasConflict: false, ConflictSummary: null);
            }

            return new DirectTenantColumnDetection(hintColumns[0].ColName, HasConflict: false, ConflictSummary: null);
        }

        // 1b. Non-hint value-matched columns (renamed or obfuscated tenant discriminator columns).
        // Must NEVER be PK, audit actor, or scanner-written, and when an attacker baseline snapshot is available
        // with distinct caller tenants, MUST corroborate across BOTH owner and attacker rows!
        List<(string ColName, string? OwnerValue)> qualifiedNonHintCols = [];
        HashSet<string> seenCandidateCols = new(StringComparer.OrdinalIgnoreCase);

        void InspectCandidateColumn(string colName, string? ownerRawVal, bool matchedByValueOnAnyRow)
        {
            if (!matchedByValueOnAnyRow || !seenCandidateCols.Add(colName))
            {
                return;
            }

            if (IsAuditActorColumnName(colName))
            {
                return;
            }

            string normalizedCol = NormalizeColumnIdentifier(colName);
            if (mergedScannerWritten is not null && mergedScannerWritten.Contains(normalizedCol))
            {
                return;
            }

            string? trimmedOwnerVal = string.IsNullOrWhiteSpace(ownerRawVal) ? null : ownerRawVal.Trim();
            string? trimmedKey = string.IsNullOrWhiteSpace(ownerSnapshot.KeyValue) ? null : ownerSnapshot.KeyValue.Trim();
            bool isPkColumn = (!string.IsNullOrWhiteSpace(pkCol)
                    && string.Equals(normalizedCol, pkCol, StringComparison.OrdinalIgnoreCase))
                || (PrimaryIdColumnNameHintSet.Contains(normalizedCol)
                    && !string.IsNullOrWhiteSpace(trimmedKey)
                    && !string.IsNullOrWhiteSpace(trimmedOwnerVal)
                    && string.Equals(trimmedOwnerVal, trimmedKey, StringComparison.OrdinalIgnoreCase));
            if (isPkColumn)
            {
                return;
            }

            if (!string.IsNullOrWhiteSpace(normalizedVictimUser)
                && !string.IsNullOrWhiteSpace(trimmedOwnerVal)
                && string.Equals(trimmedOwnerVal, normalizedVictimUser, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (!string.IsNullOrWhiteSpace(normalizedAttackerUser)
                && !string.IsNullOrWhiteSpace(trimmedOwnerVal)
                && string.Equals(trimmedOwnerVal, normalizedAttackerUser, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            // Multi-row corroboration when attacker baseline snapshot is available with distinct caller tenants.
            if (attackerBaselineSnapshot is { Found: true } && hasDistinctCallerTenants)
            {
                if (!attackerBaselineSnapshot.ColumnValues.TryGetValue(colName, out string? rawAtkVal)
                    || string.IsNullOrWhiteSpace(rawAtkVal))
                {
                    return;
                }

                string trimmedAtkVal = rawAtkVal.Trim();
                if (!string.Equals(trimmedAtkVal, normalizedAttackerTenant, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(trimmedAtkVal, expectedVictimValueForLookup, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                if (ownerCreatedBaselineSnapshot is { Found: true })
                {
                    if (!ownerCreatedBaselineSnapshot.ColumnValues.TryGetValue(colName, out string? rawOwnBaseVal)
                        || string.IsNullOrWhiteSpace(rawOwnBaseVal)
                        || !string.Equals(rawOwnBaseVal.Trim(), expectedVictimValueForLookup, StringComparison.OrdinalIgnoreCase))
                    {
                        return;
                    }
                }
            }

            qualifiedNonHintCols.Add((colName, trimmedOwnerVal));
        }

        if (!string.IsNullOrWhiteSpace(expectedVictimValueForLookup))
        {
            foreach ((string colName, string? rawVal) in ownerSnapshot.ColumnValues.OrderBy(static kvp => kvp.Key, StringComparer.Ordinal))
            {
                bool matchesOwnerRow = !string.IsNullOrWhiteSpace(rawVal)
                    && string.Equals(rawVal.Trim(), expectedVictimValueForLookup, StringComparison.OrdinalIgnoreCase);
                InspectCandidateColumn(colName, rawVal, matchesOwnerRow);
            }
        }

        if (qualifiedNonHintCols.Count == 0
            && ownerCreatedBaselineSnapshot is { Found: true }
            && !string.IsNullOrWhiteSpace(expectedVictimValueForLookup))
        {
            foreach ((string colName, string? rawBaseVal) in ownerCreatedBaselineSnapshot.ColumnValues.OrderBy(static kvp => kvp.Key, StringComparer.Ordinal))
            {
                if (!ownerSnapshot.ColumnValues.TryGetValue(colName, out string? ownerRawVal))
                {
                    continue;
                }

                bool matchesBaseline = !string.IsNullOrWhiteSpace(rawBaseVal)
                    && string.Equals(rawBaseVal.Trim(), expectedVictimValueForLookup, StringComparison.OrdinalIgnoreCase);
                InspectCandidateColumn(colName, ownerRawVal, matchesBaseline);
            }
        }

        if (qualifiedNonHintCols.Count == 0
            && attackerBaselineSnapshot is { Found: true }
            && !string.IsNullOrWhiteSpace(normalizedAttackerTenant))
        {
            foreach ((string colName, string? rawAtkVal) in attackerBaselineSnapshot.ColumnValues.OrderBy(static kvp => kvp.Key, StringComparer.Ordinal))
            {
                if (!ownerSnapshot.ColumnValues.TryGetValue(colName, out string? ownerRawVal))
                {
                    continue;
                }

                bool matchesAttackerBaseline = !string.IsNullOrWhiteSpace(rawAtkVal)
                    && string.Equals(rawAtkVal.Trim(), normalizedAttackerTenant, StringComparison.OrdinalIgnoreCase);
                InspectCandidateColumn(colName, ownerRawVal, matchesAttackerBaseline);
            }
        }

        if (qualifiedNonHintCols.Count == 0)
        {
            return new DirectTenantColumnDetection(null, HasConflict: false, ConflictSummary: null);
        }

        List<(string ColName, string Value)> nonEmptyQualified = qualifiedNonHintCols
            .Where(static c => !string.IsNullOrWhiteSpace(c.OwnerValue))
            .Select(static c => (c.ColName, c.OwnerValue ?? string.Empty))
            .ToList();
        List<string> distinctNonHintVals = nonEmptyQualified
            .Select(static c => c.Value)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (distinctNonHintVals.Count > 1)
        {
            string summary = string.Join(",", nonEmptyQualified.Select(static c => $"{c.ColName}={c.Value}"));
            return new DirectTenantColumnDetection(null, HasConflict: true, ConflictSummary: summary);
        }

        return new DirectTenantColumnDetection(qualifiedNonHintCols[0].ColName, HasConflict: false, ConflictSummary: null);
    }

    private static RowOwnershipResolution? ResolveFromCandidateIncomingLinks(
        FlowEntityRowSnapshot ownerSnapshot,
        string tableLabel,
        string? resolvedOwnerUserId,
        string? expectedVictim,
        string? explicitOwnerCreatedStoredTenant,
        string? normalizedVictimTenant,
        string? normalizedAttackerTenant,
        string? normalizedVictimUser,
        string? normalizedAttackerUser,
        string? targetEntityId,
        FlowEntityRowSnapshot? ownerCreatedBaselineSnapshot,
        FlowEntityRowSnapshot? attackerBaselineSnapshot,
        string? attackerBaselineEntityId,
        IReadOnlyList<ObservedParentTenantFilterProof>? appProvenParentTenantFilters = null,
        IReadOnlySet<string>? declaredParentTenantOwnershipPaths = null)
    {
        if (ownerSnapshot.CandidateIncomingLinks is not { Count: > 0 })
        {
            return null;
        }

        bool hasDistinctTenants = !string.IsNullOrWhiteSpace(expectedVictim)
            && !string.IsNullOrWhiteSpace(normalizedAttackerTenant)
            && !string.Equals(expectedVictim, normalizedAttackerTenant, StringComparison.OrdinalIgnoreCase);

        if (!hasDistinctTenants
            || string.IsNullOrWhiteSpace(expectedVictim)
            || string.IsNullOrWhiteSpace(normalizedAttackerTenant))
        {
            return null;
        }

        string? primaryTargetKey = !string.IsNullOrWhiteSpace(targetEntityId)
            ? targetEntityId.Trim()
            : !string.IsNullOrWhiteSpace(ownerSnapshot.KeyValue)
                ? ownerSnapshot.KeyValue.Trim()
                : null;

        HashSet<string> ownerPkHints = new(StringComparer.OrdinalIgnoreCase);
        AddIfNonEmpty(ownerPkHints, targetEntityId);
        AddIfNonEmpty(ownerPkHints, ownerSnapshot.KeyValue);
        AddIfNonEmpty(ownerPkHints, ownerCreatedBaselineSnapshot?.KeyValue);
        AddIfNonEmpty(ownerPkHints, normalizedVictimUser);

        HashSet<string> attackerPkHints = new(StringComparer.OrdinalIgnoreCase);
        AddIfNonEmpty(attackerPkHints, attackerBaselineEntityId);
        AddIfNonEmpty(attackerPkHints, attackerBaselineSnapshot?.KeyValue);
        AddIfNonEmpty(attackerPkHints, normalizedAttackerUser);

        bool sharedAcrossBoth = false;
        List<(string TenantVal, string LinkPath, RowOwnershipProofSource ProofSource, string? ConfirmationEvidence)> verifiedLinkResolutions = [];

        foreach (CandidateIncomingLinkEvidence link in ownerSnapshot.CandidateIncomingLinks)
        {
            HashSet<string> targetActiveSet = new(StringComparer.OrdinalIgnoreCase);
            if (link.TargetActiveTenants is not null)
            {
                foreach (string t in link.TargetActiveTenants)
                {
                    if (!string.IsNullOrWhiteSpace(t))
                    {
                        targetActiveSet.Add(t.Trim());
                    }
                }
            }

            bool targetHasVictim = targetActiveSet.Contains(expectedVictim);
            bool targetHasAttacker = targetActiveSet.Contains(normalizedAttackerTenant);
            if (targetHasVictim && targetHasAttacker)
            {
                sharedAcrossBoth = true;
                continue;
            }

            Dictionary<string, HashSet<string>> tenantsByRefKey = new(StringComparer.OrdinalIgnoreCase);
            if (link.ActiveTargetEntityLinks is not null)
            {
                foreach (KeyValuePair<string, string> pair in link.ActiveTargetEntityLinks)
                {
                    if (string.IsNullOrWhiteSpace(pair.Key) || string.IsNullOrWhiteSpace(pair.Value))
                    {
                        continue;
                    }

                    string refKey = pair.Key.Trim();
                    string tenantVal = pair.Value.Trim();
                    if (!tenantsByRefKey.TryGetValue(refKey, out HashSet<string>? set))
                    {
                        set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        tenantsByRefKey[refKey] = set;
                    }

                    set.Add(tenantVal);
                }
            }

            if (!string.IsNullOrWhiteSpace(primaryTargetKey) && targetActiveSet.Count > 0)
            {
                if (!tenantsByRefKey.TryGetValue(primaryTargetKey, out HashSet<string>? targetSet))
                {
                    targetSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    tenantsByRefKey[primaryTargetKey] = targetSet;
                }

                foreach (string t in targetActiveSet)
                {
                    targetSet.Add(t);
                }
            }

            // Owner-side value proof: at least one verified target PK maps exclusively to expectedVictim.
            List<string> exclusiveOwnerKeys = [];
            foreach ((string refKey, HashSet<string> tenants) in tenantsByRefKey)
            {
                if (tenants.Contains(expectedVictim) && !tenants.Contains(normalizedAttackerTenant))
                {
                    exclusiveOwnerKeys.Add(refKey);
                }
            }

            if (exclusiveOwnerKeys.Count == 0)
            {
                continue;
            }

            string chosenOwnerProofKey = exclusiveOwnerKeys.FirstOrDefault(k => ownerPkHints.Contains(k))
                ?? exclusiveOwnerKeys[0];

            // Attacker-side value proof: at least one DISTINCT verified target PK maps exclusively to normalizedAttackerTenant.
            List<string> exclusiveAttackerKeys = [];
            foreach ((string refKey, HashSet<string> tenants) in tenantsByRefKey)
            {
                if (string.Equals(refKey, chosenOwnerProofKey, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(primaryTargetKey)
                    && string.Equals(refKey, primaryTargetKey, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (tenants.Contains(normalizedAttackerTenant) && !tenants.Contains(expectedVictim))
                {
                    exclusiveAttackerKeys.Add(refKey);
                }
            }

            if (exclusiveAttackerKeys.Count == 0)
            {
                continue;
            }

            // Both owner-side and attacker-side value proofs passed! Inspect THIS target row's active tenants.
            _ = exclusiveAttackerKeys.FirstOrDefault(k => attackerPkHints.Contains(k));
            if (targetActiveSet.Contains(normalizedAttackerTenant))
            {
                sharedAcrossBoth = true;
                continue;
            }

            if (targetActiveSet.Count == 0)
            {
                continue;
            }

            // L2 + Q4: Distinguish strong incoming membership/link tables from child history/audit/event/log tables
            // that either carry extra payload columns (e.g., (PriceId, TenantId, Action, At)) OR carry an append-only
            // creation/event timestamp without mutation-audit/soft-delete columns (e.g., (PriceId, TenantId, CreatedAt))
            // when no composite PK/unique index on (Ref, Tenant), no observed app SQL filtering, and no user declaration exist.
            bool isPureBinaryLink = link.DomainColumnCount <= 2
                && !link.HasAppendOnlyTimestampWithoutMutationAudit;
            bool isUniqueOrCompositeKey = link.HasUniqueOrCompositeKeyOnRefAndTenant;
            string? sqlConfirmation = FindObservedLinkTableFilterProof(
                tableLabel,
                ownerSnapshot.EntityTypeName,
                link,
                appProvenParentTenantFilters);
            bool isUserDeclared = MatchesDeclaredIncomingLinkPath(
                tableLabel,
                ownerSnapshot.EntityTypeName,
                link,
                declaredParentTenantOwnershipPaths);

            bool isStrongLinkTable = isPureBinaryLink
                || isUniqueOrCompositeKey
                || !string.IsNullOrWhiteSpace(sqlConfirmation)
                || isUserDeclared;

            RowOwnershipProofSource linkProofSource = isStrongLinkTable
                ? RowOwnershipProofSource.VerifiedLinkTable
                : RowOwnershipProofSource.IncomingLinkTableUnconfirmed;
            string? linkConfirmationEvidence = !string.IsNullOrWhiteSpace(sqlConfirmation)
                ? sqlConfirmation
                : isUserDeclared
                    ? $"DeclaredLinkOwnership={link.LinkTableName}({link.RefColumnName}->{link.TenantColumnName})"
                    : isUniqueOrCompositeKey
                        ? $"LinkUniqueKey={link.LinkTableName}({link.RefColumnName},{link.TenantColumnName})"
                        : isStrongLinkTable
                            ? null
                            : UnconfirmedIncomingLinkEvidence;

            string linkPrefix = isStrongLinkTable ? "VerifiedLinkTable" : "UnconfirmedLinkTable";
            string linkPath = $"{linkPrefix}:{link.LinkTableName}({link.RefColumnName}->{link.TenantColumnName})";
            if (targetActiveSet.Count == 1)
            {
                verifiedLinkResolutions.Add((targetActiveSet.First(), linkPath, linkProofSource, linkConfirmationEvidence));
            }
            else
            {
                foreach (string distinctTenant in targetActiveSet.OrderBy(static t => t, StringComparer.Ordinal))
                {
                    verifiedLinkResolutions.Add((distinctTenant, linkPath, linkProofSource, linkConfirmationEvidence));
                }
            }
        }

        if (sharedAcrossBoth)
        {
            return new RowOwnershipResolution(
                Kind: RowOwnershipKind.Shared,
                TenantId: null,
                OwnerUserId: resolvedOwnerUserId,
                Reason: "SharedAcrossMultipleTenants",
                ResolutionPath: $"SharedLinkTable:{tableLabel}",
                InferenceSource: SecurityFlowInferenceSources.EfModelAndSql,
                ProofSource: RowOwnershipProofSource.None);
        }

        if (verifiedLinkResolutions.Count == 0)
        {
            return null;
        }

        List<string> distinctLinkTenants = verifiedLinkResolutions
            .Select(static r => r.TenantVal)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (distinctLinkTenants.Count > 1)
        {
            string summary = string.Join(",", verifiedLinkResolutions.Select(static r => $"{r.LinkPath}={r.TenantVal}"));
            return new RowOwnershipResolution(
                Kind: RowOwnershipKind.Unknown,
                TenantId: null,
                OwnerUserId: resolvedOwnerUserId,
                Reason: "ConflictingTenantPaths",
                ResolutionPath: $"ConflictingLinkTables:[{summary}]",
                InferenceSource: SecurityFlowInferenceSources.EfModelAndSql,
                ProofSource: RowOwnershipProofSource.None);
        }

        var chosen = verifiedLinkResolutions
            .OrderByDescending(static r => r.ProofSource == RowOwnershipProofSource.VerifiedLinkTable)
            .First();

        return ClassifyResolvedStoredTenant(
            storedTenant: distinctLinkTenants[0],
            ownerUserId: resolvedOwnerUserId,
            effectiveOwnerCreatedTenant: explicitOwnerCreatedStoredTenant,
            normalizedVictimTenant: normalizedVictimTenant,
            normalizedAttackerTenant: normalizedAttackerTenant,
            attackerBaselineStoredTenant: normalizedAttackerTenant,
            successReason: chosen.ProofSource == RowOwnershipProofSource.VerifiedLinkTable
                ? "VerifiedLinkTableTenant"
                : "UnconfirmedLinkTableTenant",
            resolutionPath: chosen.LinkPath,
            successProofSource: chosen.ProofSource,
            successConfirmationEvidence: chosen.ConfirmationEvidence);
    }

    private static string? FindObservedLinkTableFilterProof(
        string tableLabel,
        string? entityTypeName,
        CandidateIncomingLinkEvidence link,
        IReadOnlyList<ObservedParentTenantFilterProof>? appProvenFilters)
    {
        if (appProvenFilters is not { Count: > 0 })
        {
            return null;
        }

        string normRootTable = NormalizeTableOrEntityName(tableLabel);
        string normRootEntity = NormalizeTableOrEntityName(entityTypeName);
        string normLinkTable = NormalizeTableOrEntityName(link.LinkTableName);
        string normTenantCol = NormalizeColumnIdentifier(link.TenantColumnName);

        foreach (ObservedParentTenantFilterProof proof in appProvenFilters)
        {
            string normChild = NormalizeTableOrEntityName(proof.ChildTableName);
            string normParent = NormalizeTableOrEntityName(proof.ParentTableName);
            bool matchesRoot = (!string.IsNullOrEmpty(normRootTable) && string.Equals(normChild, normRootTable, StringComparison.OrdinalIgnoreCase))
                || (!string.IsNullOrEmpty(normRootEntity) && string.Equals(normChild, normRootEntity, StringComparison.OrdinalIgnoreCase));
            bool matchesLink = !string.IsNullOrEmpty(normLinkTable)
                && string.Equals(normParent, normLinkTable, StringComparison.OrdinalIgnoreCase);

            if (!matchesRoot || !matchesLink)
            {
                continue;
            }

            if (!string.IsNullOrEmpty(normTenantCol)
                && !string.IsNullOrWhiteSpace(proof.ParentTenantColumnName)
                && !string.Equals(NormalizeColumnIdentifier(proof.ParentTenantColumnName), normTenantCol, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            return $"AppSqlLinkFilterProof={proof.SqlExcerpt}";
        }

        return null;
    }

    private static bool MatchesDeclaredIncomingLinkPath(
        string tableLabel,
        string? entityTypeName,
        CandidateIncomingLinkEvidence link,
        IReadOnlySet<string>? declaredPaths)
    {
        if (declaredPaths is not { Count: > 0 })
        {
            return false;
        }

        string normLink = NormalizeTableOrEntityName(link.LinkTableName);
        string normRef = NormalizeColumnIdentifier(link.RefColumnName);
        string normTenant = NormalizeColumnIdentifier(link.TenantColumnName);
        string normRoot = NormalizeTableOrEntityName(tableLabel);
        string normEntity = NormalizeTableOrEntityName(entityTypeName);

        foreach (string raw in declaredPaths)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            string trimmed = raw.Trim();
            if (trimmed.Contains(link.LinkTableName, StringComparison.OrdinalIgnoreCase)
                && (trimmed.Contains(link.RefColumnName, StringComparison.OrdinalIgnoreCase)
                    || trimmed.Contains(link.TenantColumnName, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }

            string normalized = NormalizeColumnIdentifier(trimmed);
            if (!string.IsNullOrEmpty(normLink)
                && normalized.Contains(normLink, StringComparison.OrdinalIgnoreCase)
                && (normalized.Contains(normRef, StringComparison.OrdinalIgnoreCase)
                    || normalized.Contains(normTenant, StringComparison.OrdinalIgnoreCase)
                    || (!string.IsNullOrEmpty(normRoot) && normalized.Contains(normRoot, StringComparison.OrdinalIgnoreCase))
                    || (!string.IsNullOrEmpty(normEntity) && normalized.Contains(normEntity, StringComparison.OrdinalIgnoreCase))))
            {
                return true;
            }
        }

        return false;
    }

    private static List<ResolvedParentFkPath> CollectEffectiveParentFkPaths(
        FlowEntityRowSnapshot ownerSnapshot,
        string tableLabel)
    {
        if (ownerSnapshot.ResolvedParentFkPaths is { Count: > 0 })
        {
            return ownerSnapshot.ResolvedParentFkPaths
                .OrderBy(static p => p.FkKey, StringComparer.Ordinal)
                .ToList();
        }

        // Legacy backward compatibility for direct unit tests constructing FlowEntityRowSnapshot with legacy fields.
        if (!string.IsNullOrWhiteSpace(ownerSnapshot.ResolvedParentTenantId)
            || ownerSnapshot.ResolvedParentRowValues is { Count: > 0 }
            || (ownerSnapshot.HasDbTenantScopePath && !string.IsNullOrWhiteSpace(ownerSnapshot.TenantOwnershipPath)))
        {
            string rawPath = !string.IsNullOrWhiteSpace(ownerSnapshot.TenantOwnershipPath)
                ? ownerSnapshot.TenantOwnershipPath.Trim()
                : $"RequiredFk:{tableLabel}->Parent";

            string principalTable = ExtractPrincipalTableFromLegacyPath(rawPath);
            string? tenantCol = null;
            string pathDesc = rawPath;

            if (!string.IsNullOrWhiteSpace(ownerSnapshot.ResolvedParentTenantId)
                || (ownerSnapshot.HasDbTenantScopePath && ownerSnapshot.ResolvedParentRowValues is null))
            {
                int arrowIdx = rawPath.LastIndexOf("->", StringComparison.Ordinal);
                int lastDot = rawPath.LastIndexOf('.');
                if (lastDot > arrowIdx && lastDot + 1 < rawPath.Length)
                {
                    string suffix = rawPath[(lastDot + 1)..].Trim();
                    if (IsTenantColumnNameHint(suffix))
                    {
                        tenantCol = suffix;
                        pathDesc = rawPath[..lastDot];
                    }
                }

                tenantCol ??= "TenantId";
            }

            string fkKey = ExtractFkKeyFromLegacyPath(pathDesc);
            return
            [
                new ResolvedParentFkPath(
                    FkKey: fkKey,
                    PathDescription: pathDesc,
                    PrincipalTableName: principalTable,
                    TenantColumnName: tenantCol,
                    ResolvedTenantValue: ownerSnapshot.ResolvedParentTenantId,
                    ParentRowValues: ownerSnapshot.ResolvedParentRowValues)
            ];
        }

        return [];
    }

    private static RowOwnershipResolution? ResolveFromParentFkPaths(
        FlowEntityRowSnapshot ownerSnapshot,
        List<ResolvedParentFkPath> parentPaths,
        string tableLabel,
        string? resolvedOwnerUserId,
        string? expectedVictimValueForLookup,
        string? explicitOwnerCreatedStoredTenant,
        string? normalizedVictimTenant,
        string? normalizedAttackerTenant,
        string? normalizedVictimUser,
        bool hasDistinctCallerTenants,
        FlowEntityRowSnapshot? ownerCreatedBaselineSnapshot,
        FlowEntityRowSnapshot? attackerBaselineSnapshot,
        IReadOnlyList<ObservedParentTenantFilterProof>? appProvenParentTenantFilters,
        IReadOnlySet<string>? declaredParentTenantOwnershipPaths)
    {
        Dictionary<string, ResolvedParentFkPath> attackerPathByKey = BuildParentPathMap(attackerBaselineSnapshot);
        Dictionary<string, ResolvedParentFkPath> ownerCreatedPathByKey = BuildParentPathMap(ownerCreatedBaselineSnapshot);

        List<(ResolvedParentFkPath Path, string TenantVal, string TenantCol, string FullPath)> resolvedEntries = [];
        string? firstNullTenantPath = null;

        foreach (ResolvedParentFkPath path in parentPaths)
        {
            string? resolvedVal = null;
            string? tenantColName = null;
            bool hadTenantColumn = false;

            if (!string.IsNullOrWhiteSpace(path.TenantColumnName))
            {
                hadTenantColumn = true;
                tenantColName = path.TenantColumnName.Trim();
                resolvedVal = string.IsNullOrWhiteSpace(path.ResolvedTenantValue)
                    ? null
                    : path.ResolvedTenantValue.Trim();
            }
            else if (path.ParentRowValues is { Count: > 0 }
                && !string.IsNullOrWhiteSpace(expectedVictimValueForLookup))
            {
                attackerPathByKey.TryGetValue(path.FkKey, out ResolvedParentFkPath? atkPathForRenamed);
                string? matchedRenamedCol = ResolveCorroboratedParentRenamedTenantColumn(
                    path.ParentRowValues,
                    expectedVictimValueForLookup,
                    normalizedAttackerTenant,
                    normalizedVictimUser,
                    hasDistinctCallerTenants,
                    atkPathForRenamed?.ParentRowValues);

                if (!string.IsNullOrWhiteSpace(matchedRenamedCol)
                    && path.ParentRowValues.TryGetValue(matchedRenamedCol, out string? rawParentVal))
                {
                    hadTenantColumn = true;
                    tenantColName = matchedRenamedCol;
                    resolvedVal = string.IsNullOrWhiteSpace(rawParentVal) ? null : rawParentVal.Trim();
                }
            }

            if (!hadTenantColumn || string.IsNullOrWhiteSpace(tenantColName))
            {
                continue;
            }

            string fullPath = path.PathDescription.EndsWith($".{tenantColName}", StringComparison.OrdinalIgnoreCase)
                ? path.PathDescription
                : $"{path.PathDescription}.{tenantColName}";

            if (string.IsNullOrWhiteSpace(resolvedVal))
            {
                firstNullTenantPath ??= fullPath;
                continue;
            }

            resolvedEntries.Add((path, resolvedVal, tenantColName, fullPath));
        }

        if (resolvedEntries.Count == 0)
        {
            if (!string.IsNullOrWhiteSpace(firstNullTenantPath))
            {
                return new RowOwnershipResolution(
                    Kind: RowOwnershipKind.Shared,
                    TenantId: null,
                    OwnerUserId: resolvedOwnerUserId,
                    Reason: "VictimRowNotTenantOwned",
                    ResolutionPath: $"{firstNullTenantPath}=null",
                    InferenceSource: SecurityFlowInferenceSources.EfModelAndSql,
                    ProofSource: RowOwnershipProofSource.None);
            }

            return null;
        }

        // Deterministic sort by FkKey (already sorted, enforce explicitly).
        resolvedEntries.Sort(static (a, b) => StringComparer.Ordinal.Compare(a.Path.FkKey, b.Path.FkKey));

        List<string> distinctTenantValues = resolvedEntries
            .Select(static r => r.TenantVal)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        (ResolvedParentFkPath Path, string TenantVal, string TenantCol, string FullPath) chosen;
        string? chosenAttackerBaselineTenant = null;
        string? chosenOwnerCreatedBaselineTenant = null;

        if (distinctTenantValues.Count > 1)
        {
            // K2 Req 1: Conflicting parent FK paths — disambiguate ONLY via attacker baseline tracking caller tenant across BOTH rows.
            if (attackerBaselineSnapshot is { Found: true } && hasDistinctCallerTenants && !string.IsNullOrWhiteSpace(normalizedAttackerTenant))
            {
                List<(
                    (ResolvedParentFkPath Path, string TenantVal, string TenantCol, string FullPath) Entry,
                    string AttackerTenantVal,
                    string? OwnerCreatedTenantVal)> trackingCandidates = [];

                foreach (var entry in resolvedEntries)
                {
                    if (!attackerPathByKey.TryGetValue(entry.Path.FkKey, out ResolvedParentFkPath? atkPath))
                    {
                        continue;
                    }

                    string? atkVal = ReadTenantValueFromParentPath(atkPath, entry.TenantCol);
                    if (string.IsNullOrWhiteSpace(atkVal)
                        || !string.Equals(atkVal, normalizedAttackerTenant, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(entry.TenantVal, atkVal, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    string? ownBaseVal = ownerCreatedPathByKey.TryGetValue(entry.Path.FkKey, out ResolvedParentFkPath? ownBasePath)
                        ? ReadTenantValueFromParentPath(ownBasePath, entry.TenantCol)
                        : null;

                    bool matchesExpectedVictim = (!string.IsNullOrWhiteSpace(expectedVictimValueForLookup)
                            && string.Equals(entry.TenantVal, expectedVictimValueForLookup, StringComparison.OrdinalIgnoreCase))
                        || (!string.IsNullOrWhiteSpace(ownBaseVal)
                            && string.Equals(entry.TenantVal, ownBaseVal, StringComparison.OrdinalIgnoreCase));

                    if (matchesExpectedVictim)
                    {
                        trackingCandidates.Add((entry, atkVal, ownBaseVal));
                    }
                }

                List<string> distinctTrackingTenants = trackingCandidates
                    .Select(static c => c.Entry.TenantVal)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                if (trackingCandidates.Count > 0 && distinctTrackingTenants.Count == 1)
                {
                    // Prefer a candidate confirmed by app SQL or user declaration if multiple agree on the same value.
                    var preferredTracking = SelectBestConfirmedCandidate(
                        trackingCandidates,
                        ownerSnapshot,
                        tableLabel,
                        appProvenParentTenantFilters,
                        declaredParentTenantOwnershipPaths);
                    chosen = preferredTracking.Entry;
                    chosenAttackerBaselineTenant = preferredTracking.AttackerTenantVal;
                    chosenOwnerCreatedBaselineTenant = preferredTracking.OwnerCreatedTenantVal;
                }
                else
                {
                    string conflictSummary = string.Join(",", resolvedEntries.Select(static r => $"{r.Path.FkKey}={r.TenantVal}"));
                    return new RowOwnershipResolution(
                        Kind: RowOwnershipKind.Unknown,
                        TenantId: null,
                        OwnerUserId: resolvedOwnerUserId,
                        Reason: "ConflictingTenantPaths",
                        ResolutionPath: $"ConflictingFkPaths:[{conflictSummary}]",
                        InferenceSource: SecurityFlowInferenceSources.EfModelAndSql,
                        ProofSource: RowOwnershipProofSource.None);
                }
            }
            else
            {
                string conflictSummary = string.Join(",", resolvedEntries.Select(static r => $"{r.Path.FkKey}={r.TenantVal}"));
                return new RowOwnershipResolution(
                    Kind: RowOwnershipKind.Unknown,
                    TenantId: null,
                    OwnerUserId: resolvedOwnerUserId,
                    Reason: "ConflictingTenantPaths",
                    ResolutionPath: $"ConflictingFkPaths:[{conflictSummary}]",
                    InferenceSource: SecurityFlowInferenceSources.EfModelAndSql,
                    ProofSource: RowOwnershipProofSource.None);
            }
        }
        else
        {
            // All resolved parent FK paths agree on a single tenant value; prefer a confirmed path if any.
            chosen = resolvedEntries[0];
            foreach (var candidate in resolvedEntries)
            {
                if (TryMatchAppProvenParentFilter(
                        ownerSnapshot,
                        tableLabel,
                        candidate.Path,
                        candidate.TenantCol,
                        appProvenParentTenantFilters,
                        out _)
                    || TryMatchDeclaredParentOwnership(
                        ownerSnapshot,
                        tableLabel,
                        candidate.Path,
                        candidate.TenantCol,
                        declaredParentTenantOwnershipPaths,
                        out _))
                {
                    chosen = candidate;
                    break;
                }
            }

            if (attackerPathByKey.TryGetValue(chosen.Path.FkKey, out ResolvedParentFkPath? atkPath))
            {
                chosenAttackerBaselineTenant = ReadTenantValueFromParentPath(atkPath, chosen.TenantCol);
            }

            if (ownerCreatedPathByKey.TryGetValue(chosen.Path.FkKey, out ResolvedParentFkPath? ownBasePath))
            {
                chosenOwnerCreatedBaselineTenant = ReadTenantValueFromParentPath(ownBasePath, chosen.TenantCol);
            }
        }

        // Determine K1 confirmation status BEFORE classification.
        RowOwnershipProofSource parentProofSource = RowOwnershipProofSource.ParentFkUnconfirmed;
        string confirmationEvidence = UnconfirmedParentFkEvidence;

        if (TryMatchAppProvenParentFilter(
                ownerSnapshot,
                tableLabel,
                chosen.Path,
                chosen.TenantCol,
                appProvenParentTenantFilters,
                out ObservedParentTenantFilterProof? matchedSqlProof)
            && matchedSqlProof is not null)
        {
            parentProofSource = RowOwnershipProofSource.ParentFkConfirmedByAppOrUser;
            confirmationEvidence = $"AppProvenParentTenantSql={matchedSqlProof.SqlExcerpt}";
        }
        else if (TryMatchDeclaredParentOwnership(
                ownerSnapshot,
                tableLabel,
                chosen.Path,
                chosen.TenantCol,
                declaredParentTenantOwnershipPaths,
                out string? matchedDecl)
            && !string.IsNullOrWhiteSpace(matchedDecl))
        {
            parentProofSource = RowOwnershipProofSource.ParentFkConfirmedByAppOrUser;
            confirmationEvidence = $"UserDeclaredParentOwnership={matchedDecl}";
        }

        string? effectiveOwnerCreatedForPath = !string.IsNullOrWhiteSpace(chosenOwnerCreatedBaselineTenant)
            ? chosenOwnerCreatedBaselineTenant
            : explicitOwnerCreatedStoredTenant;

        return ClassifyResolvedStoredTenant(
            storedTenant: chosen.TenantVal,
            ownerUserId: resolvedOwnerUserId,
            effectiveOwnerCreatedTenant: effectiveOwnerCreatedForPath,
            normalizedVictimTenant: normalizedVictimTenant,
            normalizedAttackerTenant: normalizedAttackerTenant,
            attackerBaselineStoredTenant: chosenAttackerBaselineTenant,
            successReason: "RequiredParentFkTenant",
            resolutionPath: chosen.FullPath,
            successProofSource: parentProofSource,
            successConfirmationEvidence: confirmationEvidence);
    }

    private static (
        (ResolvedParentFkPath Path, string TenantVal, string TenantCol, string FullPath) Entry,
        string AttackerTenantVal,
        string? OwnerCreatedTenantVal)
        SelectBestConfirmedCandidate(
            List<(
                (ResolvedParentFkPath Path, string TenantVal, string TenantCol, string FullPath) Entry,
                string AttackerTenantVal,
                string? OwnerCreatedTenantVal)> candidates,
            FlowEntityRowSnapshot ownerSnapshot,
            string tableLabel,
            IReadOnlyList<ObservedParentTenantFilterProof>? appProvenParentTenantFilters,
            IReadOnlySet<string>? declaredParentTenantOwnershipPaths)
    {
        foreach (var candidate in candidates)
        {
            if (TryMatchAppProvenParentFilter(
                    ownerSnapshot,
                    tableLabel,
                    candidate.Entry.Path,
                    candidate.Entry.TenantCol,
                    appProvenParentTenantFilters,
                    out _)
                || TryMatchDeclaredParentOwnership(
                    ownerSnapshot,
                    tableLabel,
                    candidate.Entry.Path,
                    candidate.Entry.TenantCol,
                    declaredParentTenantOwnershipPaths,
                    out _))
            {
                return candidate;
            }
        }

        return candidates[0];
    }

    private static bool TryMatchAppProvenParentFilter(
        FlowEntityRowSnapshot ownerSnapshot,
        string tableLabel,
        ResolvedParentFkPath path,
        string tenantCol,
        IReadOnlyList<ObservedParentTenantFilterProof>? proofs,
        out ObservedParentTenantFilterProof? matched)
    {
        matched = null;
        if (proofs is not { Count: > 0 } || string.IsNullOrWhiteSpace(path.PrincipalTableName))
        {
            return false;
        }

        string normChildTable = NormalizeTableOrEntityName(ownerSnapshot.TableName ?? tableLabel);
        string normChildEntity = NormalizeTableOrEntityName(ownerSnapshot.EntityTypeName);
        string normParentTable = NormalizeTableOrEntityName(path.PrincipalTableName);
        string normTenantCol = NormalizeColumnIdentifier(tenantCol);

        foreach (ObservedParentTenantFilterProof proof in proofs)
        {
            string proofChild = NormalizeTableOrEntityName(proof.ChildTableName);
            string proofParent = NormalizeTableOrEntityName(proof.ParentTableName);
            string proofCol = NormalizeColumnIdentifier(proof.ParentTenantColumnName);

            bool childMatches = (!string.IsNullOrEmpty(normChildTable)
                    && string.Equals(proofChild, normChildTable, StringComparison.OrdinalIgnoreCase))
                || (!string.IsNullOrEmpty(normChildEntity)
                    && string.Equals(proofChild, normChildEntity, StringComparison.OrdinalIgnoreCase));
            bool parentMatches = !string.IsNullOrEmpty(normParentTable)
                && string.Equals(proofParent, normParentTable, StringComparison.OrdinalIgnoreCase);
            bool colMatches = !string.IsNullOrEmpty(normTenantCol)
                && string.Equals(proofCol, normTenantCol, StringComparison.OrdinalIgnoreCase);

            if (childMatches && parentMatches && colMatches)
            {
                matched = proof;
                return true;
            }
        }

        return false;
    }

    private static bool TryMatchDeclaredParentOwnership(
        FlowEntityRowSnapshot ownerSnapshot,
        string tableLabel,
        ResolvedParentFkPath path,
        string tenantCol,
        IReadOnlySet<string>? declaredPaths,
        out string? matchedDecl)
    {
        matchedDecl = null;
        if (declaredPaths is not { Count: > 0 })
        {
            return false;
        }

        string fkCol = path.FkKey;
        int arrowIdx = fkCol.IndexOf("->", StringComparison.Ordinal);
        string firstFkCol = arrowIdx > 0 ? fkCol[..arrowIdx].Trim() : fkCol.Trim();

        HashSet<string> candidateTokens = new(StringComparer.OrdinalIgnoreCase);
        AddNormalizedDeclarationToken(candidateTokens, path.FkKey);
        AddNormalizedDeclarationToken(candidateTokens, path.PathDescription);
        AddNormalizedDeclarationToken(candidateTokens, $"{path.PathDescription}.{tenantCol}");
        if (!string.IsNullOrWhiteSpace(tableLabel) && !string.IsNullOrWhiteSpace(firstFkCol))
        {
            AddNormalizedDeclarationToken(candidateTokens, $"{tableLabel}.{firstFkCol}");
            AddNormalizedDeclarationToken(candidateTokens, $"{tableLabel}.{firstFkCol}->{path.PrincipalTableName}");
        }

        if (!string.IsNullOrWhiteSpace(ownerSnapshot.EntityTypeName) && !string.IsNullOrWhiteSpace(firstFkCol))
        {
            AddNormalizedDeclarationToken(candidateTokens, $"{ownerSnapshot.EntityTypeName}.{firstFkCol}");
            AddNormalizedDeclarationToken(candidateTokens, $"{ownerSnapshot.EntityTypeName}.{firstFkCol}->{path.PrincipalTableName}");
        }

        foreach (string decl in declaredPaths)
        {
            if (string.IsNullOrWhiteSpace(decl))
            {
                continue;
            }

            string normalizedDecl = NormalizeDeclarationToken(decl);
            if (!string.IsNullOrEmpty(normalizedDecl) && candidateTokens.Contains(normalizedDecl))
            {
                matchedDecl = decl.Trim();
                return true;
            }
        }

        return false;
    }

    private static void AddNormalizedDeclarationToken(HashSet<string> set, string? raw)
    {
        string norm = NormalizeDeclarationToken(raw);
        if (!string.IsNullOrEmpty(norm))
        {
            set.Add(norm);
        }
    }

    private static string NormalizeDeclarationToken(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        string trimmed = raw.Trim();
        const string requiredFkPrefix = "RequiredFk:";
        if (trimmed.StartsWith(requiredFkPrefix, StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[requiredFkPrefix.Length..].Trim();
        }

        return trimmed.Replace(" ", string.Empty, StringComparison.Ordinal);
    }

    internal static string NormalizeTableOrEntityName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return string.Empty;
        }

        string trimmed = name.Trim().Trim('"', '`', '[', ']');
        int dotIdx = trimmed.LastIndexOf('.');
        if (dotIdx >= 0 && dotIdx + 1 < trimmed.Length)
        {
            trimmed = trimmed[(dotIdx + 1)..].Trim('"', '`', '[', ']');
        }

        return trimmed;
    }

    private static Dictionary<string, ResolvedParentFkPath> BuildParentPathMap(FlowEntityRowSnapshot? snapshot)
    {
        Dictionary<string, ResolvedParentFkPath> map = new(StringComparer.OrdinalIgnoreCase);
        if (snapshot is not { Found: true } || snapshot.ResolvedParentFkPaths is not { Count: > 0 })
        {
            return map;
        }

        foreach (ResolvedParentFkPath p in snapshot.ResolvedParentFkPaths)
        {
            if (!string.IsNullOrWhiteSpace(p.FkKey) && !map.ContainsKey(p.FkKey))
            {
                map[p.FkKey] = p;
            }
        }

        return map;
    }

    private static string? ReadTenantValueFromParentPath(ResolvedParentFkPath path, string tenantCol)
    {
        if (!string.IsNullOrWhiteSpace(path.TenantColumnName)
            && string.Equals(path.TenantColumnName, tenantCol, StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(path.ResolvedTenantValue))
        {
            return path.ResolvedTenantValue.Trim();
        }

        if (path.ParentRowValues is { Count: > 0 }
            && path.ParentRowValues.TryGetValue(tenantCol, out string? rawVal)
            && !string.IsNullOrWhiteSpace(rawVal))
        {
            return rawVal.Trim();
        }

        if (!string.IsNullOrWhiteSpace(path.ResolvedTenantValue))
        {
            return path.ResolvedTenantValue.Trim();
        }

        return null;
    }

    private static string? ResolveCorroboratedParentRenamedTenantColumn(
        IReadOnlyDictionary<string, string?> ownerParentRow,
        string expectedVictimValue,
        string? normalizedAttackerTenant,
        string? normalizedVictimUser,
        bool hasDistinctCallerTenants,
        IReadOnlyDictionary<string, string?>? attackerParentRow)
    {
        foreach ((string colName, string? rawVal) in ownerParentRow.OrderBy(static kvp => kvp.Key, StringComparer.Ordinal))
        {
            if (string.IsNullOrWhiteSpace(rawVal) || IsAuditActorColumnName(colName))
            {
                continue;
            }

            string normalizedCol = NormalizeColumnIdentifier(colName);
            if (PrimaryIdColumnNameHintSet.Contains(normalizedCol))
            {
                continue;
            }

            string trimmedVal = rawVal.Trim();
            if (!string.Equals(trimmedVal, expectedVictimValue, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(normalizedVictimUser)
                && string.Equals(trimmedVal, normalizedVictimUser, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (attackerParentRow is { Count: > 0 } && hasDistinctCallerTenants)
            {
                if (!attackerParentRow.TryGetValue(colName, out string? rawAtkVal)
                    || string.IsNullOrWhiteSpace(rawAtkVal))
                {
                    continue;
                }

                string trimmedAtkVal = rawAtkVal.Trim();
                if (!string.Equals(trimmedAtkVal, normalizedAttackerTenant, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(trimmedAtkVal, expectedVictimValue, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
            }

            return colName;
        }

        return null;
    }

    private static string ExtractPrincipalTableFromLegacyPath(string rawPath)
    {
        int arrowIdx = rawPath.LastIndexOf("->", StringComparison.Ordinal);
        if (arrowIdx < 0 || arrowIdx + 2 >= rawPath.Length)
        {
            return string.Empty;
        }

        string tail = rawPath[(arrowIdx + 2)..].Trim();
        int dotIdx = tail.IndexOf('.');
        return dotIdx > 0 ? tail[..dotIdx].Trim() : tail;
    }

    private static string ExtractFkKeyFromLegacyPath(string pathDesc)
    {
        string stripped = NormalizeDeclarationToken(pathDesc);
        int dotIdx = stripped.IndexOf('.');
        int arrowIdx = stripped.IndexOf("->", StringComparison.Ordinal);
        if (dotIdx >= 0 && (arrowIdx < 0 || dotIdx < arrowIdx) && dotIdx + 1 < stripped.Length)
        {
            return stripped[(dotIdx + 1)..];
        }

        return string.IsNullOrWhiteSpace(stripped) ? "LegacyParentFk" : stripped;
    }

    private static void AddIfNonEmpty(HashSet<string> target, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            target.Add(value.Trim());
        }
    }

    private static HashSet<string>? MergeNormalizedColumnSet(
        IReadOnlySet<string>? primary,
        IReadOnlySet<string>? secondary)
    {
        if ((primary is null || primary.Count == 0) && (secondary is null || secondary.Count == 0))
        {
            return null;
        }

        HashSet<string> merged = new(StringComparer.OrdinalIgnoreCase);
        if (primary is not null)
        {
            foreach (string col in primary)
            {
                string norm = NormalizeColumnIdentifier(col);
                if (!string.IsNullOrEmpty(norm))
                {
                    merged.Add(norm);
                }
            }
        }

        if (secondary is not null)
        {
            foreach (string col in secondary)
            {
                string norm = NormalizeColumnIdentifier(col);
                if (!string.IsNullOrEmpty(norm))
                {
                    merged.Add(norm);
                }
            }
        }

        return merged.Count > 0 ? merged : null;
    }

    private static RowOwnershipResolution ClassifyResolvedStoredTenant(
        string? storedTenant,
        string? ownerUserId,
        string? effectiveOwnerCreatedTenant,
        string? normalizedVictimTenant,
        string? normalizedAttackerTenant,
        string? attackerBaselineStoredTenant,
        string successReason,
        string resolutionPath,
        RowOwnershipProofSource successProofSource,
        string? successConfirmationEvidence = null)
    {
        if (string.IsNullOrWhiteSpace(storedTenant))
        {
            return new RowOwnershipResolution(
                Kind: RowOwnershipKind.Shared,
                TenantId: null,
                OwnerUserId: ownerUserId,
                Reason: "VictimRowNotTenantOwned",
                ResolutionPath: $"{resolutionPath}=null",
                InferenceSource: SecurityFlowInferenceSources.EfModelAndSql,
                ProofSource: RowOwnershipProofSource.None);
        }

        string trimmedStored = storedTenant.Trim();
        string? expectedVictim = !string.IsNullOrWhiteSpace(effectiveOwnerCreatedTenant)
            ? effectiveOwnerCreatedTenant
            : normalizedVictimTenant;

        bool isSystemSentinel = Guid.TryParse(trimmedStored, out Guid parsedStoredGuid)
            && parsedStoredGuid == Guid.Empty
            && (string.IsNullOrWhiteSpace(expectedVictim)
                || !string.Equals(expectedVictim, trimmedStored, StringComparison.OrdinalIgnoreCase));
        if (isSystemSentinel)
        {
            return new RowOwnershipResolution(
                Kind: RowOwnershipKind.Shared,
                TenantId: null,
                OwnerUserId: ownerUserId,
                Reason: "VictimRowNotTenantOwned",
                ResolutionPath: $"{resolutionPath}=SystemSentinel",
                InferenceSource: SecurityFlowInferenceSources.EfModelAndSql,
                ProofSource: RowOwnershipProofSource.None);
        }

        bool matchesAttackerInsteadOfVictim = !string.IsNullOrWhiteSpace(normalizedAttackerTenant)
            && !string.IsNullOrWhiteSpace(normalizedVictimTenant)
            && !string.Equals(normalizedAttackerTenant, normalizedVictimTenant, StringComparison.OrdinalIgnoreCase)
            && string.Equals(trimmedStored, normalizedAttackerTenant, StringComparison.OrdinalIgnoreCase);

        if (matchesAttackerInsteadOfVictim)
        {
            return new RowOwnershipResolution(
                Kind: RowOwnershipKind.Unknown,
                TenantId: null,
                OwnerUserId: ownerUserId,
                Reason: "VictimRowNotTenantOwned",
                ResolutionPath: $"{resolutionPath}={trimmedStored}",
                InferenceSource: SecurityFlowInferenceSources.EfModelAndSql,
                ProofSource: RowOwnershipProofSource.None);
        }

        // K2 Req 2: A stored tenant value V that does NOT equal normalizedVictimTenant may ONLY be accepted
        // as a mapped internal tenant key if:
        // (a) effectiveOwnerCreatedTenant == V AND attackerBaselineStoredTenant != V, OR
        // (b) effectiveOwnerCreatedTenant is absent AND attackerBaselineStoredTenant proves a mapped internal
        //     key space (non-empty, differs from normalizedAttackerTenant, and differs from V).
        if (!string.IsNullOrWhiteSpace(normalizedVictimTenant)
            && !string.Equals(trimmedStored, normalizedVictimTenant, StringComparison.OrdinalIgnoreCase))
        {
            bool provenMappedByOwnerBaseline = !string.IsNullOrWhiteSpace(effectiveOwnerCreatedTenant)
                && string.Equals(trimmedStored, effectiveOwnerCreatedTenant, StringComparison.OrdinalIgnoreCase)
                && (string.IsNullOrWhiteSpace(attackerBaselineStoredTenant)
                    || !string.Equals(attackerBaselineStoredTenant, trimmedStored, StringComparison.OrdinalIgnoreCase));

            bool provenMappedByAttackerBaseline = string.IsNullOrWhiteSpace(effectiveOwnerCreatedTenant)
                && !string.IsNullOrWhiteSpace(attackerBaselineStoredTenant)
                && !string.IsNullOrWhiteSpace(normalizedAttackerTenant)
                && !string.Equals(attackerBaselineStoredTenant, normalizedAttackerTenant, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(attackerBaselineStoredTenant, trimmedStored, StringComparison.OrdinalIgnoreCase);

            if (!provenMappedByOwnerBaseline && !provenMappedByAttackerBaseline)
            {
                return new RowOwnershipResolution(
                    Kind: RowOwnershipKind.Unknown,
                    TenantId: null,
                    OwnerUserId: ownerUserId,
                    Reason: "VictimRowNotTenantOwned",
                    ResolutionPath: $"{resolutionPath}={trimmedStored}",
                    InferenceSource: SecurityFlowInferenceSources.EfModelAndSql,
                    ProofSource: RowOwnershipProofSource.None);
            }
        }
        else if (!string.IsNullOrWhiteSpace(effectiveOwnerCreatedTenant)
            && !string.Equals(trimmedStored, effectiveOwnerCreatedTenant, StringComparison.OrdinalIgnoreCase))
        {
            return new RowOwnershipResolution(
                Kind: RowOwnershipKind.Unknown,
                TenantId: null,
                OwnerUserId: ownerUserId,
                Reason: "VictimRowNotTenantOwned",
                ResolutionPath: $"{resolutionPath}={trimmedStored}",
                InferenceSource: SecurityFlowInferenceSources.EfModelAndSql,
                ProofSource: RowOwnershipProofSource.None);
        }

        return new RowOwnershipResolution(
            Kind: RowOwnershipKind.Tenant,
            TenantId: trimmedStored,
            OwnerUserId: ownerUserId,
            Reason: successReason,
            ResolutionPath: resolutionPath,
            InferenceSource: SecurityFlowInferenceSources.EfModelAndSql,
            ProofSource: successProofSource,
            ConfirmationEvidence: successConfirmationEvidence);
    }

    private static string? ResolveTenantColumnNameFromValues(
        IReadOnlyDictionary<string, string?> columnValues,
        string? keyValue,
        string? snapshotPkColumnName,
        string? expectedTenantValue,
        string? excludedUserValue,
        HashSet<string>? excludedColumns)
    {
        string? normalizedTenant = string.IsNullOrWhiteSpace(expectedTenantValue) ? null : expectedTenantValue.Trim();
        string? normalizedUser = string.IsNullOrWhiteSpace(excludedUserValue) ? null : excludedUserValue.Trim();
        string? trimmedKey = string.IsNullOrWhiteSpace(keyValue) ? null : keyValue.Trim();

        if (!string.IsNullOrWhiteSpace(normalizedTenant))
        {
            string? dataMatchedColumn = null;
            foreach ((string colName, string? colVal) in columnValues.OrderBy(static kvp => kvp.Key, StringComparer.Ordinal))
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
                if (!isTenantNamedColumn && excludedColumns is not null && excludedColumns.Contains(normalizedCol))
                {
                    continue;
                }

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

        foreach ((string colName, _) in columnValues.OrderBy(static kvp => kvp.Key, StringComparer.Ordinal))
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
