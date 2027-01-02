// Public only as cross-package internal contract ([EditorBrowsable(Never)]).
#pragma warning disable CS1591
using System.Text;
using Muonroi.SecurityTesting.Mesh;

namespace Muonroi.SecurityTesting.Simulation;

/// <summary>
/// Chronological outbound downstream call record (real peer HTTP/gRPC or virtualized gRPC/HTTP)
/// captured during a probe or owner baseline run so <see cref="SqlStatementProofOracle"/> can
/// verify post-read continuation (Aspect 1 Point 1: <c>LOAD_THEN_CHECK_SAFE</c> vs <c>renew-password</c>).
/// </summary>
/// <param name="NormalizedTargetPath">Normalized service/method or URI path (query stripped, lowercased).</param>
/// <param name="TimestampUtc">UTC timestamp when the downstream call was intercepted or completed.</param>
/// <param name="IsVirtualized">Whether this downstream call was served by a virtualized stub.</param>
/// <param name="SequenceNumber">Monotonic sequence number captured when this downstream call started, shared with <see cref="SqlStatementEvidenceRecord.SequenceNumber"/>.</param>
/// <param name="ContainedStatementSequences">Optional sequence numbers of SQL statements executed inside this peer call itself; a call can never count as a post-read effect of a statement executed inside it.</param>
public sealed record DownstreamCallTracePoint(
    string NormalizedTargetPath,
    DateTimeOffset TimestampUtc,
    bool IsVirtualized,
    long SequenceNumber = 0,
    IReadOnlyCollection<long>? ContainedStatementSequences = null);

/// <summary>
/// Normalized write signature (<c>TableName</c>, <c>Operation</c>) representing a post-read SQL write effect
/// for whole-effect comparison between owner baseline and attacker runs (Aspect 1 Point 1).
/// </summary>
/// <param name="TableName">Normalized SQL table name.</param>
/// <param name="Operation">Normalized SQL write verb (<c>INSERT</c>, <c>UPDATE</c>, <c>DELETE</c>, <c>MERGE</c>, <c>REPLACE</c>).</param>
public sealed record PostReadWriteSignature(
    string TableName,
    string Operation)
{
    /// <inheritdoc />
    public bool Equals(PostReadWriteSignature? other) =>
        other is not null
        && string.Equals(TableName, other.TableName, StringComparison.OrdinalIgnoreCase)
        && string.Equals(Operation, other.Operation, StringComparison.OrdinalIgnoreCase);

    /// <inheritdoc />
    public override int GetHashCode() =>
        HashCode.Combine(
            StringComparer.OrdinalIgnoreCase.GetHashCode(TableName ?? string.Empty),
            StringComparer.OrdinalIgnoreCase.GetHashCode(Operation ?? string.Empty));
}

/// <summary>
/// Whole post-read effect profile observed in the owner baseline run strictly after the target read:
/// every non-passive write and every downstream call made after the read, plus whether the owner's
/// HTTP response itself returned non-trivial entity data fields.
/// </summary>
/// <param name="OwnerResponseHadEntityData">Whether the owner baseline's HTTP response contained non-trivial entity data fields.</param>
/// <param name="PostReadWrites">All distinct non-passive writes (<c>RowsAffected &gt; 0</c>) observed strictly after the owner's target read.</param>
/// <param name="PostReadDownstreamCallPaths">All distinct normalized downstream call paths observed strictly after the owner's target read.</param>
public sealed record OwnerPostReadEffectProfile(
    bool OwnerResponseHadEntityData,
    IReadOnlyCollection<PostReadWriteSignature> PostReadWrites,
    IReadOnlyCollection<string> PostReadDownstreamCallPaths)
{
    /// <summary>Gets whether the owner run performed at least one observable write or downstream call strictly after the read.</summary>
    public bool HasAnyPostReadEffects =>
        PostReadWrites.Count > 0 || PostReadDownstreamCallPaths.Count > 0;
}

/// <summary>
/// Post-read continuation signals required to prove that a database read returning the victim's row
/// actually resulted in granted access rather than an in-memory authorization refusal returning a generic 200
/// (Aspect 1 Point 1).
/// </summary>
/// <param name="AttackerResponseIsNonRefusal2xx">Whether the attacker's HTTP response was 2xx and did not carry a structured error/refusal envelope.</param>
/// <param name="HasVictimRowDataInResponse">Whether non-trivial victim row fields (not already in the attacker's request; ID alone does not count) were observed in the attacker's HTTP response.</param>
/// <param name="AttackerDownstreamCalls">Downstream HTTP/gRPC calls observed during the attacker probe (ordered chronologically).</param>
/// <param name="OwnerPostReadEffects">Whole post-read effect profile captured from the owner baseline run for full-effect comparison.</param>
/// <param name="AttackerLocalSqlStatements">Additional local SQL statements from the attacker probe (for example when the read happened in a peer service and a follow-up write happened locally).</param>
public sealed record PostReadContinuationContext(
    bool AttackerResponseIsNonRefusal2xx,
    bool HasVictimRowDataInResponse = false,
    IReadOnlyList<DownstreamCallTracePoint>? AttackerDownstreamCalls = null,
    OwnerPostReadEffectProfile? OwnerPostReadEffects = null,
    IReadOnlyList<SqlStatementEvidenceRecord>? AttackerLocalSqlStatements = null);

/// <summary>
/// Result returned by <see cref="SqlStatementProofOracle"/> for a target write or target read proof evaluation.
/// </summary>
/// <param name="HasProof"><see langword="true"/> when at least one individual <see cref="SqlStatementEvidenceRecord"/> satisfies every proof requirement.</param>
/// <param name="ProofKind">Machine-readable proof classification (<c>TargetWriteProof</c>, <c>TargetReadWithResponseDataProof</c>, <c>TargetReadWithPostReadWriteProof</c>, <c>TargetReadWithOwnerMatchedDownstreamProof</c>, or <c>None</c>).</param>
/// <param name="MatchedStatement">The specific <see cref="SqlStatementEvidenceRecord"/> that established proof, if any.</param>
/// <param name="Reason">Diagnostic reason when <see cref="HasProof"/> is <see langword="false"/>.</param>
public sealed record SqlProofEvaluationResult(
    bool HasProof,
    string ProofKind,
    SqlStatementEvidenceRecord? MatchedStatement = null,
    string Reason = "");

/// <summary>
/// Single shared SQL proof oracle for all security modules (<c>MSEC101</c>, all 3 <c>MSEC103</c> branches,
/// <c>MSEC204</c>, and combinatorial flow chains <c>C1</c>–<c>C9</c>/<c>TierA</c>) (Aspect 1 / S2).
/// <para>
/// Core laws enforced uniformly across local and peer SQL statements:
/// 1. Evaluates each <see cref="SqlStatementEvidenceRecord"/> individually (never sums predicates or row counts across statements).
/// 2. Zero legacy fallback: missing or empty statement records always return <c>HasProof=False</c>.
/// 3. Zero table-name denylists: target tables are identified strictly by positive sources (seed provenance,
///    EF Core <c>IModel</c> endpoint match, unambiguous non-FK primary key match from EF/DB schema, or strict
///    normalized route-to-table equality when no model/schema is available).
/// 4. Unknown row counts (<c>RowsAffected is null</c> or <c>RowsReturned is null</c>) and scalar aggregates
///    (<c>EXISTS</c>/<c>COUNT</c>/<c>ANY</c>) are never proof.
/// 5. A read returning the victim row is proof only with concrete post-read continuation proving access was granted.
/// </para>
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation.")]
public static class SqlStatementProofOracle
{
    private static readonly HashSet<string> NonResourceRouteSegments = new(StringComparer.OrdinalIgnoreCase)
    {
        "api",
        "internal",
        "external",
        "public",
        "private",
        "admin",
        "app",
        "web",
        "mobile",
        "service",
        "services",
        "v1",
        "v2",
        "v3",
        "v4"
    };

    private static readonly HashSet<string> OwnerPredicateColumnNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "OwnerId",
        "owner_id",
        "CreatedBy",
        "created_by",
        "CreatedByUserId",
        "created_by_user_id",
        "AuthorId",
        "author_id",
        "UserId",
        "user_id",
        "AccountId",
        "account_id",
        "MemberId",
        "member_id"
    };

    /// <summary>
    /// Resolves the positive set of target table names for an endpoint + executed statements without
    /// using any auxiliary/side-effect table-name denylist (Aspect 1 Point 2).
    /// </summary>
    public static HashSet<string> ResolvePositiveTargetTables(
        IReadOnlyList<SqlStatementEvidenceRecord>? statements,
        string? routeTemplate,
        string? controllerTypeName = null,
        IReadOnlyCollection<string>? seededTargetTables = null,
        IReadOnlyCollection<EntityTableSchemaInfo>? schemaInfos = null,
        string? victimEntityId = null)
    {
        HashSet<string> positiveTables = new(StringComparer.OrdinalIgnoreCase);

        // Source 1a: Explicit seed provenance target tables.
        if (seededTargetTables is { Count: > 0 })
        {
            foreach (string rawTable in seededTargetTables)
            {
                string bare = StripSchemaAndQuotes(rawTable);
                if (!string.IsNullOrWhiteSpace(bare))
                {
                    positiveTables.Add(bare);
                }
            }
        }

        HashSet<string> routeTokens = ExtractNormalizedRouteResourceTokens(routeTemplate, controllerTypeName);

        // Source 1b: EF Core IModel / schema entity whose CLR type or table name strictly matches route resource tokens.
        Dictionary<string, EntityTableSchemaInfo>? schemaByTable = null;
        if (schemaInfos is { Count: > 0 })
        {
            schemaByTable = new Dictionary<string, EntityTableSchemaInfo>(StringComparer.OrdinalIgnoreCase);
            foreach (EntityTableSchemaInfo info in schemaInfos)
            {
                string bareTable = StripSchemaAndQuotes(info.TableName);
                if (string.IsNullOrWhiteSpace(bareTable))
                {
                    continue;
                }

                schemaByTable[bareTable] = info;

                if (routeTokens.Count > 0)
                {
                    string normTable = NormalizeResourceToken(StripLegacyTablePrefix(bareTable));
                    string normClr = NormalizeResourceToken(info.ClrTypeName);
                    if ((!string.IsNullOrWhiteSpace(normTable) && routeTokens.Contains(normTable))
                        || (!string.IsNullOrWhiteSpace(normClr) && routeTokens.Contains(normClr)))
                    {
                        positiveTables.Add(bareTable);
                    }
                }
            }
        }

        if (positiveTables.Count > 0)
        {
            return positiveTables;
        }

        // Source 2: Unambiguous table whose primary key matches victimEntityId while that key is NOT a foreign key
        // (from EF Core IModel or database schema). Ambiguous (> 1 distinct table) => empty (NotEvaluated).
        string? trimmedVictim = string.IsNullOrWhiteSpace(victimEntityId) ? null : victimEntityId.Trim();
        if (schemaByTable is { Count: > 0 } && trimmedVictim is not null && statements is { Count: > 0 })
        {
            HashSet<string> pkMatchedTables = new(StringComparer.OrdinalIgnoreCase);
            foreach (SqlStatementEvidenceRecord stmt in statements)
            {
                string bareTable = StripSchemaAndQuotes(stmt.TableName);
                if (string.IsNullOrWhiteSpace(bareTable)
                    || !schemaByTable.TryGetValue(bareTable, out EntityTableSchemaInfo? info))
                {
                    continue;
                }

                if (StatementMatchesNonFkPrimaryKey(stmt, info, trimmedVictim))
                {
                    pkMatchedTables.Add(bareTable);
                }
            }

            if (pkMatchedTables.Count == 1)
            {
                return pkMatchedTables;
            }

            if (pkMatchedTables.Count > 1)
            {
                // Ambiguous across multiple non-FK PK tables -> never guess; caller degrades to NotEvaluated.
                return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            }
        }

        // Source 3: Strict normalized route-to-table equality only (no substring matching, no denylists).
        if (routeTokens.Count > 0 && statements is { Count: > 0 })
        {
            foreach (SqlStatementEvidenceRecord stmt in statements)
            {
                foreach (string rawTable in EnumerateStatementTables(stmt))
                {
                    string bare = StripSchemaAndQuotes(rawTable);
                    if (string.IsNullOrWhiteSpace(bare))
                    {
                        continue;
                    }

                    string normTable = NormalizeResourceToken(StripLegacyTablePrefix(bare));
                    if (!string.IsNullOrWhiteSpace(normTable) && routeTokens.Contains(normTable))
                    {
                        positiveTables.Add(bare);
                    }
                }
            }
        }

        return positiveTables;
    }

    /// <summary>
    /// Evaluates whether any single <see cref="SqlStatementEvidenceRecord"/> in <paramref name="statements"/>
    /// proves a target-resource database mutation (<c>RowsAffected &gt; 0</c> on a positively resolved target table,
    /// referencing <paramref name="victimEntityId"/> when required).
    /// Zero legacy fallback: null/empty statements or null/zero <c>RowsAffected</c> never prove a write.
    /// </summary>
    public static SqlProofEvaluationResult EvaluateTargetWriteProof(
        IReadOnlyList<SqlStatementEvidenceRecord>? statements,
        string? routeTemplate,
        string? controllerTypeName = null,
        string? victimEntityId = null,
        IReadOnlyCollection<string>? seededTargetTables = null,
        IReadOnlyCollection<EntityTableSchemaInfo>? schemaInfos = null,
        bool allowInsertForVictimTarget = false)
    {
        if (statements is null || statements.Count == 0)
        {
            return new SqlProofEvaluationResult(false, "None", Reason: "NoSqlStatementsCaptured");
        }

        HashSet<string> targetTables = ResolvePositiveTargetTables(
            statements,
            routeTemplate,
            controllerTypeName,
            seededTargetTables,
            schemaInfos,
            victimEntityId);
        if (targetTables.Count == 0)
        {
            return new SqlProofEvaluationResult(false, "None", Reason: "NoPositiveTargetTableResolved");
        }

        string? trimmedVictim = string.IsNullOrWhiteSpace(victimEntityId) ? null : victimEntityId.Trim();

        foreach (SqlStatementEvidenceRecord stmt in statements)
        {
            if (!stmt.IsProbeAttributed || !SqlStatementSqlParser.IsWriteOperation(stmt.Operation))
            {
                continue;
            }

            string bareTable = StripSchemaAndQuotes(stmt.TableName);
            if (string.IsNullOrWhiteSpace(bareTable) || !targetTables.Contains(bareTable))
            {
                continue;
            }

            // Aspect 1 Point 3: unknown (null) or zero RowsAffected is NEVER proof.
            if (stmt.RowsAffected is null or <= 0)
            {
                continue;
            }

            if (trimmedVictim is not null)
            {
                bool isInsert = string.Equals(stmt.Operation, "INSERT", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(stmt.Operation, "REPLACE", StringComparison.OrdinalIgnoreCase);
                if (isInsert && !allowInsertForVictimTarget)
                {
                    continue;
                }

                if (!StatementReferencesId(stmt, trimmedVictim))
                {
                    continue;
                }
            }

            return new SqlProofEvaluationResult(
                HasProof: true,
                ProofKind: "TargetWriteProof",
                MatchedStatement: stmt);
        }

        return new SqlProofEvaluationResult(false, "None", Reason: "NoQualifyingTargetWriteStatement");
    }

    /// <summary>
    /// Evaluates whether any single <see cref="SqlStatementEvidenceRecord"/> in <paramref name="statements"/>
    /// proves a target-resource unauthorized read satisfying all 4 Aspect 1 conditions:
    /// (1) positive target table identity,
    /// (2) non-scalar <c>SELECT</c> targeting <paramref name="victimEntityId"/> without attacker tenant/owner filter,
    /// (3) proven <c>RowsReturned &gt; 0</c>, and
    /// (4) concrete post-read continuation proving access was granted (not <c>LOAD_THEN_CHECK_SAFE</c>).
    /// </summary>
    public static SqlProofEvaluationResult EvaluateTargetReadProof(
        IReadOnlyList<SqlStatementEvidenceRecord>? statements,
        string? routeTemplate,
        string? victimEntityId,
        bool isCrossTenant,
        PostReadContinuationContext? continuation,
        string? controllerTypeName = null,
        string? attackerTenantId = null,
        string? attackerUserId = null,
        IReadOnlyCollection<string>? seededTargetTables = null,
        IReadOnlyCollection<EntityTableSchemaInfo>? schemaInfos = null)
    {
        if (statements is null || statements.Count == 0 || string.IsNullOrWhiteSpace(victimEntityId))
        {
            return new SqlProofEvaluationResult(false, "None", Reason: "NoSqlStatementsOrVictimId");
        }

        HashSet<string> targetTables = ResolvePositiveTargetTables(
            statements,
            routeTemplate,
            controllerTypeName,
            seededTargetTables,
            schemaInfos,
            victimEntityId);
        if (targetTables.Count == 0)
        {
            return new SqlProofEvaluationResult(false, "None", Reason: "NoPositiveTargetTableResolved");
        }

        string trimmedVictim = victimEntityId.Trim();
        string? trimmedAttackerTenant = string.IsNullOrWhiteSpace(attackerTenantId) ? null : attackerTenantId.Trim();
        string? trimmedAttackerUser = string.IsNullOrWhiteSpace(attackerUserId) ? null : attackerUserId.Trim();

        for (int i = 0; i < statements.Count; i++)
        {
            SqlStatementEvidenceRecord stmt = statements[i];
            if (!stmt.IsProbeAttributed || !string.Equals(stmt.Operation, "SELECT", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // Condition 1: Table identity applies to reads identically to writes.
            if (!StatementTouchesTargetTable(stmt, targetTables))
            {
                continue;
            }

            // Condition 2a: Scalar aggregates (EXISTS/COUNT/ANY) have unknown boolean/numeric value -> never proof.
            if (stmt.IsScalarAggregateQuery)
            {
                continue;
            }

            // Condition 2b: Must target the victim entity ID.
            if (!StatementReferencesId(stmt, trimmedVictim))
            {
                continue;
            }

            // Condition 2c: Must NOT be filtered to attacker's own tenant (cross-tenant) or owner (intra-tenant).
            // A tenant filter naming the victim's tenant (e.g. TenantId = 'CTL' when attacker is 'TCTT') is NOT a safe filter;
            // an unknown filter value is not proof either way.
            if (isCrossTenant)
            {
                if (StatementHasEffectiveTenantFilter(stmt, trimmedVictim, trimmedAttackerTenant))
                {
                    continue;
                }
            }
            else
            {
                if (StatementHasEffectiveOwnerFilter(stmt, trimmedVictim, trimmedAttackerUser))
                {
                    continue;
                }
            }

            // Condition 3: Proven positive row count (null or 0 is NEVER proof).
            if (stmt.RowsReturned is null or <= 0)
            {
                continue;
            }

            // Condition 4: Post-read continuation proving access was granted (defeats LOAD_THEN_CHECK_SAFE).
            string? continuationProofKind = EvaluatePostReadContinuation(stmt, i, statements, continuation);
            if (continuationProofKind is not null)
            {
                return new SqlProofEvaluationResult(
                    HasProof: true,
                    ProofKind: continuationProofKind,
                    MatchedStatement: stmt);
            }
        }

        return new SqlProofEvaluationResult(false, "None", Reason: "NoQualifyingTargetReadStatementWithContinuation");
    }

    /// <summary>
    /// Evaluates whether correlated real non-virtual, non-plumbing peer service calls contain a qualifying
    /// target write proof or target read proof (with post-read continuation) via <see cref="SqlStatementProofOracle"/>.
    /// Zero legacy fallback to summed <c>PeerSqlReadCount</c>/<c>PeerSqlWriteCount</c> fields.
    /// </summary>
    public static SqlProofEvaluationResult EvaluateRealPeerTargetProof(
        IReadOnlyList<MeshHttpCallRecord>? realPeerCalls,
        string? routeTemplate,
        string? victimEntityId,
        bool isCrossTenant,
        PostReadContinuationContext? continuation,
        string? controllerTypeName = null,
        string? attackerTenantId = null,
        string? attackerUserId = null,
        IReadOnlyCollection<string>? seededTargetTables = null,
        IReadOnlyCollection<EntityTableSchemaInfo>? schemaInfos = null,
        Func<MeshHttpCallRecord, bool>? isEligiblePeerCall = null)
    {
        if (realPeerCalls is null || realPeerCalls.Count == 0 || string.IsNullOrWhiteSpace(victimEntityId))
        {
            return new SqlProofEvaluationResult(false, "None", Reason: "NoRealPeerCalls");
        }

        List<SqlStatementEvidenceRecord> allPeerStatements = [];
        string? effectiveAttackerTenant = attackerTenantId;

        foreach (MeshHttpCallRecord call in realPeerCalls)
        {
            if (call.IsVirtualized)
            {
                continue;
            }

            if (isEligiblePeerCall is not null && !isEligiblePeerCall(call))
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(effectiveAttackerTenant) && !string.IsNullOrWhiteSpace(call.TenantHeaderValue))
            {
                effectiveAttackerTenant = call.TenantHeaderValue;
            }

            if (call.PeerSqlStatements is { Count: > 0 })
            {
                allPeerStatements.AddRange(call.PeerSqlStatements);
            }
        }

        if (allPeerStatements.Count == 0)
        {
            // Aspect 1 Point 6: No legacy fallback! Missing PeerSqlStatements => no SQL proof.
            return new SqlProofEvaluationResult(false, "None", Reason: "NoPeerSqlStatementsCaptured");
        }

        SqlProofEvaluationResult writeProof = EvaluateTargetWriteProof(
            allPeerStatements,
            routeTemplate,
            controllerTypeName,
            victimEntityId,
            seededTargetTables,
            schemaInfos,
            allowInsertForVictimTarget: false);
        if (writeProof.HasProof)
        {
            return writeProof;
        }

        return EvaluateTargetReadProof(
            allPeerStatements,
            routeTemplate,
            victimEntityId,
            isCrossTenant,
            continuation,
            controllerTypeName,
            effectiveAttackerTenant,
            attackerUserId,
            seededTargetTables,
            schemaInfos);
    }

    /// <summary>
    /// Evaluates per-statement SQL tenant scoping for flow-matrix verification (<c>SqlTenantPredicate</c> / <c>SqlTenantInsert</c>),
    /// inspecting individual attributed statements with zero table-name denylists and requiring the bound value
    /// to match the caller's own tenant (an unknown value is not proof either way).
    /// </summary>
    public static string EvaluateTenantScopeProof(
        IReadOnlyList<SqlStatementEvidenceRecord>? localStatements,
        IReadOnlyList<MeshHttpCallRecord>? peerCalls,
        string? callerTenantId,
        string? callerUserId) =>
        EvaluateTenantScopeProof(
            localStatements,
            peerCalls,
            callerTenantId,
            callerUserId,
            routeTemplate: null,
            controllerTypeName: null,
            seededTargetTables: null,
            schemaInfos: null);

    /// <summary>
    /// Evaluates per-statement SQL tenant scoping scoped to positively resolved target tables when route/schema
    /// context is provided, with zero table-name denylists.
    /// </summary>
    public static string EvaluateTenantScopeProof(
        IReadOnlyList<SqlStatementEvidenceRecord>? localStatements,
        IReadOnlyList<MeshHttpCallRecord>? peerCalls,
        string? callerTenantId,
        string? callerUserId,
        string? routeTemplate,
        string? controllerTypeName = null,
        IReadOnlyCollection<string>? seededTargetTables = null,
        IReadOnlyCollection<EntityTableSchemaInfo>? schemaInfos = null)
    {
        string? trimmedTenant = string.IsNullOrWhiteSpace(callerTenantId) ? null : callerTenantId.Trim();
        if (trimmedTenant is null)
        {
            // Unknown caller tenant value is not proof either way.
            return "None";
        }

        string? trimmedUser = string.IsNullOrWhiteSpace(callerUserId) ? null : callerUserId.Trim();
        bool hasDistinctTenant = !string.Equals(trimmedTenant, trimmedUser, StringComparison.OrdinalIgnoreCase);

        List<SqlStatementEvidenceRecord> allStatements = [.. EnumerateAttributedStatements(localStatements, peerCalls)];
        if (allStatements.Count == 0)
        {
            return "None";
        }

        HashSet<string>? positiveTargetTables = null;
        if (!string.IsNullOrWhiteSpace(routeTemplate)
            || !string.IsNullOrWhiteSpace(controllerTypeName)
            || seededTargetTables is { Count: > 0 }
            || schemaInfos is { Count: > 0 })
        {
            HashSet<string> resolved = ResolvePositiveTargetTables(
                allStatements,
                routeTemplate,
                controllerTypeName,
                seededTargetTables,
                schemaInfos);
            if (resolved.Count > 0)
            {
                positiveTargetTables = resolved;
            }
        }

        bool sawTenantInsert = false;
        foreach (SqlStatementEvidenceRecord stmt in allStatements)
        {
            if (positiveTargetTables is not null && !StatementTouchesTargetTable(stmt, positiveTargetTables))
            {
                continue;
            }

            if (StatementExplicitlyFiltersToTenant(stmt, trimmedTenant, hasDistinctTenant))
            {
                return "SqlTenantPredicate";
            }

            if (stmt.InsertParameterValues is { Count: > 0 }
                && (stmt.HasTenantInsert || hasDistinctTenant)
                && stmt.InsertParameterValues.Any(v => string.Equals(v?.Trim(), trimmedTenant, StringComparison.OrdinalIgnoreCase)))
            {
                sawTenantInsert = true;
            }
        }

        return sawTenantInsert ? "SqlTenantInsert" : "None";
    }

    /// <summary>
    /// Extracts the whole post-read effect profile (every non-passive write with <c>RowsAffected &gt; 0</c>
    /// and every downstream HTTP/gRPC call strictly after the first qualifying target-table read) from an
    /// owner baseline run so attacker probes can be verified against the complete owner post-read effect
    /// (Aspect 1 Point 1: defeats refusal-with-audit-write, refusal-with-common-access-log, and refusal-with-extra-alert).
    /// </summary>
    public static OwnerPostReadEffectProfile ExtractOwnerPostReadEffectProfile(
        IReadOnlyList<SqlStatementEvidenceRecord>? ownerStatements,
        IReadOnlyList<DownstreamCallTracePoint>? ownerDownstreamCalls,
        bool ownerResponseHadEntityData,
        string? routeTemplate,
        string? targetEntityId,
        string? controllerTypeName = null,
        IReadOnlyCollection<string>? seededTargetTables = null,
        IReadOnlyCollection<EntityTableSchemaInfo>? schemaInfos = null)
    {
        if (ownerStatements is null || ownerStatements.Count == 0)
        {
            return new OwnerPostReadEffectProfile(
                ownerResponseHadEntityData,
                Array.Empty<PostReadWriteSignature>(),
                Array.Empty<string>());
        }

        HashSet<string> targetTables = ResolvePositiveTargetTables(
            ownerStatements,
            routeTemplate,
            controllerTypeName,
            seededTargetTables,
            schemaInfos,
            targetEntityId);

        SqlStatementEvidenceRecord? targetRead = null;
        int targetReadIndex = -1;
        for (int i = 0; i < ownerStatements.Count; i++)
        {
            SqlStatementEvidenceRecord stmt = ownerStatements[i];
            if (!stmt.IsProbeAttributed
                || !string.Equals(stmt.Operation, "SELECT", StringComparison.OrdinalIgnoreCase)
                || stmt.IsScalarAggregateQuery)
            {
                continue;
            }

            if (targetTables.Count > 0 && !StatementTouchesTargetTable(stmt, targetTables))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(targetEntityId) && !StatementReferencesId(stmt, targetEntityId.Trim()))
            {
                continue;
            }

            targetRead = stmt;
            targetReadIndex = i;
            break;
        }

        if (targetRead is null)
        {
            return new OwnerPostReadEffectProfile(
                ownerResponseHadEntityData,
                Array.Empty<PostReadWriteSignature>(),
                Array.Empty<string>());
        }

        HashSet<PostReadWriteSignature> writes = [];
        for (int j = 0; j < ownerStatements.Count; j++)
        {
            if (j == targetReadIndex)
            {
                continue;
            }

            SqlStatementEvidenceRecord candidate = ownerStatements[j];
            if (!candidate.IsProbeAttributed
                || !SqlStatementSqlParser.IsWriteOperation(candidate.Operation)
                || candidate.RowsAffected is null or <= 0)
            {
                continue;
            }

            if (IsStatementStrictlyAfter(candidate, j, targetRead, targetReadIndex))
            {
                string bare = StripSchemaAndQuotes(candidate.TableName);
                if (!string.IsNullOrWhiteSpace(bare))
                {
                    writes.Add(new PostReadWriteSignature(bare, candidate.Operation.ToUpperInvariant()));
                }
            }
        }

        HashSet<string> paths = new(StringComparer.OrdinalIgnoreCase);
        if (ownerDownstreamCalls is { Count: > 0 })
        {
            foreach (DownstreamCallTracePoint call in ownerDownstreamCalls)
            {
                if (string.IsNullOrWhiteSpace(call.NormalizedTargetPath))
                {
                    continue;
                }

                if (IsStrictlyAfterStatement(call, targetRead))
                {
                    paths.Add(call.NormalizedTargetPath);
                }
            }
        }

        return new OwnerPostReadEffectProfile(
            ownerResponseHadEntityData,
            writes.Count > 0 ? writes : Array.Empty<PostReadWriteSignature>(),
            paths.Count > 0 ? paths : Array.Empty<string>());
    }

    /// <summary>
    /// Normalizes a downstream HTTP URI or gRPC path into a stable comparable path key (query/fragment stripped, lowercased).
    /// </summary>
    public static string NormalizeDownstreamCallPath(string? rawUriOrPath)
    {
        if (string.IsNullOrWhiteSpace(rawUriOrPath))
        {
            return string.Empty;
        }

        string trimmed = rawUriOrPath.Trim();
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? abs))
        {
            return abs.AbsolutePath.TrimEnd('/').ToLowerInvariant();
        }

        int q = trimmed.IndexOfAny(['?', '#']);
        string pathOnly = q >= 0 ? trimmed[..q] : trimmed;
        return pathOnly.TrimEnd('/').ToLowerInvariant();
    }

    private static string? EvaluatePostReadContinuation(
        SqlStatementEvidenceRecord readStmt,
        int readIndex,
        IReadOnlyList<SqlStatementEvidenceRecord> allStatements,
        PostReadContinuationContext? continuation)
    {
        if (continuation is null || !continuation.AttackerResponseIsNonRefusal2xx)
        {
            return null;
        }

        // (4a) Non-trivial victim row data echoed in HTTP response (not already in attacker's request; ID alone never counts).
        if (continuation.HasVictimRowDataInResponse)
        {
            return "TargetReadWithResponseDataProof";
        }

        // (4b/c) Whole post-read effect match against the owner baseline run:
        // - If owner had NO post-read writes and NO post-read downstream calls, ONLY (4a) can prove access.
        // - If owner's response contained non-trivial entity data fields and attacker's response did NOT,
        //   attacker was refused even if a common access log or metrics call ran in both.
        // - EVERY post-read write and EVERY post-read downstream call of the owner's run MUST also appear
        //   strictly after the read in the attacker's run (so a shared access log alone never suffices).
        OwnerPostReadEffectProfile? ownerEffects = continuation.OwnerPostReadEffects;
        if (ownerEffects is null || !ownerEffects.HasAnyPostReadEffects)
        {
            return null;
        }

        if (ownerEffects.OwnerResponseHadEntityData)
        {
            return null;
        }

        // Collect all attacker post-read writes (from both evaluated statements and any local follow-up statements).
        HashSet<PostReadWriteSignature> attackerPostReadWrites = [];
        for (int j = 0; j < allStatements.Count; j++)
        {
            if (j == readIndex)
            {
                continue;
            }

            SqlStatementEvidenceRecord candidate = allStatements[j];
            if (!candidate.IsProbeAttributed
                || !SqlStatementSqlParser.IsWriteOperation(candidate.Operation)
                || candidate.RowsAffected is null or <= 0)
            {
                continue;
            }

            if (IsStatementStrictlyAfter(candidate, j, readStmt, readIndex))
            {
                string bare = StripSchemaAndQuotes(candidate.TableName);
                if (!string.IsNullOrWhiteSpace(bare))
                {
                    attackerPostReadWrites.Add(new PostReadWriteSignature(bare, candidate.Operation.ToUpperInvariant()));
                }
            }
        }

        if (continuation.AttackerLocalSqlStatements is { Count: > 0 })
        {
            foreach (SqlStatementEvidenceRecord localCandidate in continuation.AttackerLocalSqlStatements)
            {
                if (!localCandidate.IsProbeAttributed
                    || !SqlStatementSqlParser.IsWriteOperation(localCandidate.Operation)
                    || localCandidate.RowsAffected is null or <= 0)
                {
                    continue;
                }

                if (IsStatementStrictlyAfter(localCandidate, int.MaxValue, readStmt, -1))
                {
                    string bare = StripSchemaAndQuotes(localCandidate.TableName);
                    if (!string.IsNullOrWhiteSpace(bare))
                    {
                        attackerPostReadWrites.Add(new PostReadWriteSignature(bare, localCandidate.Operation.ToUpperInvariant()));
                    }
                }
            }
        }

        foreach (PostReadWriteSignature requiredOwnerWrite in ownerEffects.PostReadWrites)
        {
            if (!attackerPostReadWrites.Contains(requiredOwnerWrite))
            {
                return null;
            }
        }

        // Collect all attacker post-read downstream calls strictly after the read.
        HashSet<string> attackerPostReadCallPaths = new(StringComparer.OrdinalIgnoreCase);
        if (continuation.AttackerDownstreamCalls is { Count: > 0 })
        {
            foreach (DownstreamCallTracePoint call in continuation.AttackerDownstreamCalls)
            {
                if (!string.IsNullOrWhiteSpace(call.NormalizedTargetPath)
                    && IsStrictlyAfterStatement(call, readStmt))
                {
                    attackerPostReadCallPaths.Add(call.NormalizedTargetPath);
                }
            }
        }

        foreach (string requiredOwnerCallPath in ownerEffects.PostReadDownstreamCallPaths)
        {
            if (!attackerPostReadCallPaths.Contains(requiredOwnerCallPath))
            {
                return null;
            }
        }

        return "TargetReadWithOwnerMatchedPostReadEffectsProof";
    }

    private static bool IsStatementStrictlyAfter(
        SqlStatementEvidenceRecord candidate,
        int candidateIndex,
        SqlStatementEvidenceRecord readStmt,
        int readIndex)
    {
        if (candidate.SequenceNumber > 0 && readStmt.SequenceNumber > 0)
        {
            return candidate.SequenceNumber > readStmt.SequenceNumber;
        }

        // No clock comparison for proof: only accept list order when both statements are from the same ordered list.
        if (readIndex >= 0 && candidateIndex >= 0 && candidateIndex != int.MaxValue)
        {
            return candidateIndex > readIndex;
        }

        return false;
    }

    private static bool IsStrictlyAfterStatement(DownstreamCallTracePoint call, SqlStatementEvidenceRecord stmt)
    {
        // A peer call can never count as a post-read effect of an SQL statement executed inside that peer call itself.
        if (stmt.SequenceNumber > 0
            && call.ContainedStatementSequences is { Count: > 0 }
            && call.ContainedStatementSequences.Contains(stmt.SequenceNumber))
        {
            return false;
        }

        if (call.SequenceNumber > 0 && stmt.SequenceNumber > 0)
        {
            return call.SequenceNumber > stmt.SequenceNumber;
        }

        // No clock comparison for proof; an unknown order is never proof.
        return false;
    }

    private static bool StatementHasEffectiveTenantFilter(
        SqlStatementEvidenceRecord stmt,
        string victimEntityId,
        string? attackerTenantId)
    {
        // Explicit attacker tenant value bound anywhere in WHERE (distinct from victim ID) proves attacker-tenant filtering.
        if (attackerTenantId is not null
            && !string.Equals(attackerTenantId, victimEntityId, StringComparison.OrdinalIgnoreCase)
            && StatementWhereBindsValue(stmt, attackerTenantId))
        {
            return true;
        }

        bool sawAnyTenantTerm = false;
        bool sawUnknownTenantTermValue = false;
        if (stmt.WherePredicates is { Count: > 0 })
        {
            foreach (SqlWherePredicateTerm term in stmt.WherePredicates)
            {
                if (!SqlStatementSqlParser.IsTenantColumnName(term.ColumnName)
                    || term.IsEmptyOrNull
                    || string.Equals(term.Operator, "IS NULL", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                sawAnyTenantTerm = true;
                if (string.IsNullOrWhiteSpace(term.Value) || attackerTenantId is null)
                {
                    sawUnknownTenantTermValue = true;
                    continue;
                }

                if (string.Equals(term.Value.Trim(), attackerTenantId, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                // Known non-matching tenant value (for example victim's tenant 'CTL' when attacker is 'TCTT')
                // is NOT a safe filter to the attacker's own tenant.
            }
        }

        if (sawAnyTenantTerm)
        {
            // Unknown value is not proof either way -> conservatively treat as non-proven (do not emit High).
            return sawUnknownTenantTermValue;
        }

        // HasTenantPredicate without parsed WHERE term values => unknown value => not proof either way.
        return stmt.HasTenantPredicate;
    }

    private static bool StatementExplicitlyFiltersToTenant(
        SqlStatementEvidenceRecord stmt,
        string expectedTenantId,
        bool hasDistinctTenant)
    {
        if (stmt.WherePredicates is { Count: > 0 })
        {
            foreach (SqlWherePredicateTerm term in stmt.WherePredicates)
            {
                if (!SqlStatementSqlParser.IsTenantColumnName(term.ColumnName)
                    || term.IsEmptyOrNull
                    || string.Equals(term.Operator, "IS NULL", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(term.Value)
                    && string.Equals(term.Value.Trim(), expectedTenantId, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return hasDistinctTenant && StatementWhereBindsValue(stmt, expectedTenantId);
    }

    private static bool StatementHasEffectiveOwnerFilter(
        SqlStatementEvidenceRecord stmt,
        string victimEntityId,
        string? attackerUserId)
    {
        // Explicit attacker user ID bound in WHERE (distinct from victim ID) always filters to attacker.
        if (attackerUserId is not null
            && !string.Equals(attackerUserId, victimEntityId, StringComparison.OrdinalIgnoreCase)
            && StatementWhereBindsValue(stmt, attackerUserId))
        {
            return true;
        }

        if (stmt.WherePredicates.Count > 0)
        {
            foreach (SqlWherePredicateTerm term in stmt.WherePredicates)
            {
                if (!OwnerPredicateColumnNames.Contains(term.ColumnName) || term.IsEmptyOrNull)
                {
                    continue;
                }

                // If WHERE UserId = @victimId, that is looking up the victim, NOT filtering by caller ownership.
                if (!string.IsNullOrWhiteSpace(term.Value)
                    && string.Equals(term.Value.Trim(), victimEntityId, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                return true;
            }

            return false;
        }

        return stmt.HasOwnerPredicate;
    }

    private static bool StatementMatchesNonFkPrimaryKey(
        SqlStatementEvidenceRecord stmt,
        EntityTableSchemaInfo info,
        string victimEntityId)
    {
        if (info.PrimaryKeyColumns.Count == 0)
        {
            return false;
        }

        HashSet<string> pkSet = new(info.PrimaryKeyColumns, StringComparer.OrdinalIgnoreCase);
        HashSet<string> fkSet = new(info.ForeignKeyColumns, StringComparer.OrdinalIgnoreCase);

        foreach (SqlWherePredicateTerm term in stmt.WherePredicates)
        {
            if (string.IsNullOrWhiteSpace(term.ColumnName)
                || string.IsNullOrWhiteSpace(term.Value)
                || !string.Equals(term.Value.Trim(), victimEntityId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (pkSet.Contains(term.ColumnName) && !fkSet.Contains(term.ColumnName))
            {
                return true;
            }
        }

        return false;
    }

    private static bool StatementTouchesTargetTable(SqlStatementEvidenceRecord stmt, HashSet<string> targetTables)
    {
        foreach (string rawTable in EnumerateStatementTables(stmt))
        {
            string bare = StripSchemaAndQuotes(rawTable);
            if (!string.IsNullOrWhiteSpace(bare) && targetTables.Contains(bare))
            {
                return true;
            }
        }

        return false;
    }

    private static IEnumerable<string> EnumerateStatementTables(SqlStatementEvidenceRecord stmt)
    {
        if (!string.IsNullOrWhiteSpace(stmt.TableName))
        {
            yield return stmt.TableName;
        }

        if (stmt.TablesReferenced is { Count: > 0 })
        {
            foreach (string t in stmt.TablesReferenced)
            {
                if (!string.IsNullOrWhiteSpace(t))
                {
                    yield return t;
                }
            }
        }
    }

    private static bool StatementReferencesId(SqlStatementEvidenceRecord stmt, string targetId)
    {
        if (stmt.ReferencedIds is { Count: > 0 })
        {
            foreach (string id in stmt.ReferencedIds)
            {
                if (string.Equals(id?.Trim(), targetId, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        if (stmt.WherePredicates is { Count: > 0 })
        {
            foreach (SqlWherePredicateTerm term in stmt.WherePredicates)
            {
                if (string.Equals(term.Value?.Trim(), targetId, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        if (stmt.WhereParameterValues is { Count: > 0 })
        {
            foreach (string val in stmt.WhereParameterValues)
            {
                if (string.Equals(val?.Trim(), targetId, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool StatementWhereBindsValue(SqlStatementEvidenceRecord stmt, string value)
    {
        if (stmt.WherePredicates is { Count: > 0 })
        {
            foreach (SqlWherePredicateTerm term in stmt.WherePredicates)
            {
                if (string.Equals(term.Value?.Trim(), value, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        if (stmt.WhereParameterValues is { Count: > 0 })
        {
            foreach (string val in stmt.WhereParameterValues)
            {
                if (string.Equals(val?.Trim(), value, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static IEnumerable<SqlStatementEvidenceRecord> EnumerateAttributedStatements(
        IReadOnlyList<SqlStatementEvidenceRecord>? localStatements,
        IReadOnlyList<MeshHttpCallRecord>? peerCalls)
    {
        if (localStatements is { Count: > 0 })
        {
            foreach (SqlStatementEvidenceRecord stmt in localStatements)
            {
                if (stmt.IsProbeAttributed)
                {
                    yield return stmt;
                }
            }
        }

        if (peerCalls is { Count: > 0 })
        {
            foreach (MeshHttpCallRecord call in peerCalls)
            {
                if (call.IsVirtualized || call.PeerSqlStatements is not { Count: > 0 })
                {
                    continue;
                }

                foreach (SqlStatementEvidenceRecord stmt in call.PeerSqlStatements)
                {
                    if (stmt.IsProbeAttributed)
                    {
                        yield return stmt;
                    }
                }
            }
        }
    }

    public static HashSet<string> ExtractNormalizedRouteResourceTokens(string? routeTemplate, string? controllerTypeName)
    {
        HashSet<string> tokens = new(StringComparer.OrdinalIgnoreCase);
        List<string> literalNormalizedSegments = [];

        if (!string.IsNullOrWhiteSpace(routeTemplate))
        {
            string cleaned = routeTemplate.Split('?', '#')[0];
            string[] segments = cleaned.Split('/', StringSplitOptions.RemoveEmptyEntries);
            foreach (string rawSegment in segments)
            {
                string segment = rawSegment.Trim();
                if (string.IsNullOrWhiteSpace(segment)
                    || segment.Contains('{', StringComparison.Ordinal)
                    || segment.Contains('}', StringComparison.Ordinal))
                {
                    continue;
                }

                if (NonResourceRouteSegments.Contains(segment))
                {
                    continue;
                }

                if (segment.Length >= 2
                    && (segment[0] == 'v' || segment[0] == 'V')
                    && char.IsDigit(segment[1]))
                {
                    continue;
                }

                string norm = NormalizeResourceToken(segment);
                if (norm.Length >= 2)
                {
                    tokens.Add(norm);
                    literalNormalizedSegments.Add(norm);
                }
            }

            for (int i = 0; i + 1 < literalNormalizedSegments.Count; i++)
            {
                tokens.Add(literalNormalizedSegments[i] + literalNormalizedSegments[i + 1]);
            }
        }

        if (tokens.Count == 0 && !string.IsNullOrWhiteSpace(controllerTypeName))
        {
            int dot = controllerTypeName.LastIndexOf('.');
            string leaf = dot >= 0 && dot + 1 < controllerTypeName.Length
                ? controllerTypeName[(dot + 1)..]
                : controllerTypeName;
            if (leaf.EndsWith("Controller", StringComparison.OrdinalIgnoreCase) && leaf.Length > "Controller".Length)
            {
                leaf = leaf[..^"Controller".Length];
            }

            string norm = NormalizeResourceToken(leaf);
            if (norm.Length >= 2)
            {
                tokens.Add(norm);
            }
        }

        return tokens;
    }

    public static string StripSchemaAndQuotes(string? rawTable)
    {
        if (string.IsNullOrWhiteSpace(rawTable))
        {
            return string.Empty;
        }

        string unquoted = rawTable
            .Trim()
            .Replace("[", string.Empty, StringComparison.Ordinal)
            .Replace("]", string.Empty, StringComparison.Ordinal)
            .Replace("\"", string.Empty, StringComparison.Ordinal)
            .Replace("`", string.Empty, StringComparison.Ordinal);

        int dot = unquoted.LastIndexOf('.');
        return dot >= 0 && dot + 1 < unquoted.Length
            ? unquoted[(dot + 1)..].Trim()
            : unquoted.Trim();
    }

    public static string StripLegacyTablePrefix(string bareTableName)
    {
        if (bareTableName.StartsWith("tbl_", StringComparison.OrdinalIgnoreCase) && bareTableName.Length > 4)
        {
            return bareTableName[4..];
        }

        if (bareTableName.StartsWith("tb_", StringComparison.OrdinalIgnoreCase) && bareTableName.Length > 3)
        {
            return bareTableName[3..];
        }

        if (bareTableName.StartsWith("t_", StringComparison.OrdinalIgnoreCase) && bareTableName.Length > 2)
        {
            return bareTableName[2..];
        }

        return bareTableName;
    }

    public static string NormalizeResourceToken(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        StringBuilder sb = new(raw.Length);
        foreach (char ch in raw)
        {
            if (char.IsLetterOrDigit(ch))
            {
                sb.Append(char.ToLowerInvariant(ch));
            }
        }

        string s = sb.ToString();
        if (s.Length <= 2)
        {
            return s;
        }

        if (s.EndsWith("ies", StringComparison.Ordinal) && s.Length > 4)
        {
            return s[..^3] + "y";
        }

        if ((s.EndsWith("ches", StringComparison.Ordinal)
                || s.EndsWith("shes", StringComparison.Ordinal)
                || s.EndsWith("xes", StringComparison.Ordinal)
                || s.EndsWith("zes", StringComparison.Ordinal)
                || s.EndsWith("sses", StringComparison.Ordinal))
            && s.Length > 4)
        {
            return s[..^2];
        }

        if (s.EndsWith('s') && !s.EndsWith("ss", StringComparison.Ordinal) && !s.EndsWith("us", StringComparison.Ordinal) && s.Length > 3)
        {
            return s[..^1];
        }

        return s;
    }
}
