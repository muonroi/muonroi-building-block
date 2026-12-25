using System.Runtime.CompilerServices;
using Muonroi.SecurityTesting.Enterprise.Iast;

namespace Muonroi.SecurityTesting.Enterprise.Execution;

/// <summary>
/// Built-in <see cref="ISecurityDataSeeder"/> that inspects registered EF Core <see cref="DbContext"/> models,
/// topologically sorts domain entity types by foreign-key dependencies, and seeds minimal valid dummy rows owned
/// by <c>TenantA</c>/<c>UserA</c> into empty tables so downstream BOLA (<c>MSEC103</c>), Update, Delete, and
/// Flow Matrix probes operate against genuine persisted rows rather than empty-table 404s.
/// </summary>
internal sealed class AutoEntityDatabaseSeeder(IMLog<AutoEntityDatabaseSeeder>? logger = null) : ISecurityDataSeeder
{
    private readonly IMLog<AutoEntityDatabaseSeeder>? _logger = logger;

    private static readonly HashSet<string> SkippedEntityTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "ApiLog",
        "ApiLogs",
        "ObservabilityEntity",
        "ObservabilityLog",
        "RequestLog",
        "HttpLog",
        "GatewayLog",
        "AuditLog",
        "RefreshToken",
        "MRefreshToken",
        "EventOutbox",
        "RuleAudit",
        "MigrationHistory"
    };

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<string, string>> SeedAsync(
        IServiceProvider serviceProvider,
        string tenantAId,
        string userAId,
        CancellationToken cancellationToken = default)
    {
        MGuard.NotNull(serviceProvider);

        Dictionary<string, string> seeded = new(StringComparer.OrdinalIgnoreCase);
        RegisteredDbContextRegistry? registry = serviceProvider.GetService<RegisteredDbContextRegistry>();
        if (registry is null || registry.DbContextTypes.Count == 0)
        {
            return seeded;
        }

        Dictionary<Type, object> seededPrimaryKeysByClrType = [];
        Guid deterministicUserGuid = Guid.TryParse(userAId, out Guid parsedUser)
            ? parsedUser
            : CreateDeterministicGuid(userAId);

        foreach (Type dbContextType in registry.DbContextTypes)
        {
            cancellationToken.ThrowIfCancellationRequested();

            DbContext? db;
            try
            {
                db = serviceProvider.GetService(dbContextType) as DbContext;
            }
            catch (Exception ex)
            {
                _logger?.Debug(
                    "[AutoEntityDatabaseSeeder] Could not resolve DbContext '{DbContextType}': {Message}",
                    dbContextType.Name,
                    ex.Message);
                continue;
            }

            if (db is null)
            {
                continue;
            }

            List<IEntityType> orderedEntities = TopologicalSortEntityTypes(db.Model.GetEntityTypes());
            foreach (IEntityType entityType in orderedEntities)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!ShouldAttemptSeed(entityType))
                {
                    continue;
                }

                // 1. Check if table already contains a row (e.g., from app seeders); harvest its PK directly.
                object? existingPk = TryReadExistingPrimaryKey(db, entityType);
                if (existingPk is not null)
                {
                    seededPrimaryKeysByClrType[entityType.ClrType] = existingPk;
                    RecordSeededKey(seeded, entityType, existingPk);
                    continue;
                }

                // 2. Otherwise try to construct and persist 1 minimal valid dummy entity owned by TenantA/UserA.
                object? entity = TryConstructMinimalEntity(
                    entityType,
                    tenantAId,
                    userAId,
                    deterministicUserGuid,
                    seededPrimaryKeysByClrType);
                if (entity is null)
                {
                    continue;
                }

                try
                {
                    db.Add(entity);
                    await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

                    object? pkValue = ExtractPrimaryKeyValue(entity, entityType);
                    if (pkValue is not null)
                    {
                        seededPrimaryKeysByClrType[entityType.ClrType] = pkValue;
                        RecordSeededKey(seeded, entityType, pkValue);
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    // Safely detach failed entity so subsequent independent tables can still seed cleanly.
                    db.ChangeTracker.Clear();
                    _logger?.Debug(
                        "[AutoEntityDatabaseSeeder] Skipped entity '{EntityType}' due to schema/constraint requirement: {Message}",
                        entityType.ClrType.Name,
                        ex.Message);
                }
            }
        }

        return seeded;
    }

    /// <summary>
    /// Seeds a single synthetic valid row into an empty EF Core entity table (for example a read-only reference/lookup
    /// table with no POST creator API), supporting private primary-key constructors and EF Core MaxLength constraints.
    /// </summary>
    internal async Task<object?> TrySeedSingleEmptyEntityAsync(
        DbContext db,
        IEntityType entityType,
        string tenantAId,
        string userAId,
        IReadOnlySet<string>? routeParameterHints,
        CancellationToken cancellationToken)
    {
        MGuard.NotNull(db);
        MGuard.NotNull(entityType);

        if (!ShouldAttemptSeed(entityType, allowNonParameterlessConstructor: true))
        {
            return null;
        }

        Guid deterministicUserGuid = Guid.TryParse(userAId, out Guid parsedUser)
            ? parsedUser
            : CreateDeterministicGuid(userAId);

        Dictionary<Type, object> existingPrincipalPks = [];
        foreach (IForeignKey fk in entityType.GetForeignKeys())
        {
            if (fk.PrincipalEntityType == entityType || fk.Properties.Count != 1)
            {
                continue;
            }

            object? principalPk = TryReadExistingPrimaryKey(db, fk.PrincipalEntityType);
            if (principalPk is not null)
            {
                existingPrincipalPks[fk.PrincipalEntityType.ClrType] = principalPk;
            }
            else if (fk.IsRequired)
            {
                return null;
            }
        }

        object? entity = TryConstructMinimalEntity(
            entityType,
            tenantAId,
            userAId,
            deterministicUserGuid,
            existingPrincipalPks,
            routeParameterHints);
        if (entity is null)
        {
            return null;
        }

        try
        {
            db.Add(entity);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return entity;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            db.ChangeTracker.Clear();
            _logger?.Debug(
                "[AutoEntityDatabaseSeeder] Synthetic empty-table seed skipped for '{EntityType}': {Message}",
                entityType.ClrType.Name,
                ex.Message);
            return null;
        }
    }

    private static bool ShouldAttemptSeed(IEntityType entityType, bool allowNonParameterlessConstructor = false)
    {
        Type clr = entityType.ClrType;
        if (clr.IsAbstract || clr.IsValueType || entityType.IsOwned())
        {
            return false;
        }

        if (typeof(IDictionary<string, object>).IsAssignableFrom(clr))
        {
            return false;
        }

        IKey? pk = entityType.FindPrimaryKey();
        if (pk is null || pk.Properties.Count != 1)
        {
            return false;
        }

        foreach (string token in SkippedEntityTokens)
        {
            if (clr.Name.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        if (allowNonParameterlessConstructor)
        {
            return true;
        }

        return clr.GetConstructor(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, Type.EmptyTypes) is not null;
    }

    private static List<IEntityType> TopologicalSortEntityTypes(IEnumerable<IEntityType> rawEntities)
    {
        List<IEntityType> all = [.. rawEntities.Where(static e => !e.IsOwned() && !e.ClrType.IsAbstract)];
        HashSet<IEntityType> visited = [];
        HashSet<IEntityType> visiting = [];
        List<IEntityType> sorted = [];

        void Visit(IEntityType current)
        {
            if (visited.Contains(current) || visiting.Contains(current))
            {
                return;
            }

            visiting.Add(current);
            foreach (IForeignKey fk in current.GetForeignKeys())
            {
                if (fk.PrincipalEntityType != current)
                {
                    Visit(fk.PrincipalEntityType);
                }
            }

            visiting.Remove(current);
            visited.Add(current);
            sorted.Add(current);
        }

        foreach (IEntityType entity in all)
        {
            Visit(entity);
        }

        return sorted;
    }

    private object? TryReadExistingPrimaryKey(DbContext db, IEntityType entityType)
    {
        try
        {
            MethodInfo? setMethod = typeof(DbContext)
                .GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .FirstOrDefault(static m => m.Name == nameof(DbContext.Set) && m.IsGenericMethodDefinition && m.GetParameters().Length == 0);
            if (setMethod is null)
            {
                return null;
            }

            object? dbSet = setMethod.MakeGenericMethod(entityType.ClrType).Invoke(db, null);
            if (dbSet is not System.Collections.IEnumerable enumerable)
            {
                return null;
            }

            foreach (object? row in enumerable)
            {
                if (row is not null)
                {
                    return ExtractPrimaryKeyValue(row, entityType);
                }
            }
        }
        catch (Exception ex)
        {
            _logger?.Debug(
                "[AutoEntityDatabaseSeeder] Could not read existing row for '{EntityType}': {Message}",
                entityType.ClrType.Name,
                ex.Message);
        }

        return null;
    }

    private object? TryConstructMinimalEntity(
        IEntityType entityType,
        string tenantAId,
        string userAId,
        Guid userAGuid,
        Dictionary<Type, object> seededPks,
        IReadOnlySet<string>? routeParameterHints = null)
    {
        object? instance = null;
        Type clr = entityType.ClrType;
        IKey? pk = entityType.FindPrimaryKey();
        IProperty? singlePkProp = pk is { Properties.Count: 1 } ? pk.Properties[0] : null;

        try
        {
            ConstructorInfo? parameterlessCtor = clr.GetConstructor(
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                Type.EmptyTypes);
            if (parameterlessCtor is not null)
            {
                instance = parameterlessCtor.Invoke(null);
            }
            else if (singlePkProp is not null)
            {
                Type pkType = Nullable.GetUnderlyingType(singlePkProp.ClrType) ?? singlePkProp.ClrType;
                ConstructorInfo? pkCtor = clr.GetConstructor(
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                    [pkType]);
                if (pkCtor is not null)
                {
                    object? pkArg = BuildSafePropertyValue(singlePkProp, pkType, clr.Name);
                    if (pkArg is not null)
                    {
                        instance = pkCtor.Invoke([pkArg]);
                    }
                }
            }

            if (instance is null)
            {
                instance = RuntimeHelpers.GetUninitializedObject(clr);
                InitializeNullCollectionFields(instance, clr);
            }
        }
        catch (Exception ex)
        {
            _logger?.Debug(
                "[AutoEntityDatabaseSeeder] Failed to instantiate '{EntityType}': {Message}",
                clr.Name,
                ex.Message);
            return null;
        }

        if (instance is null)
        {
            return null;
        }

        // Map FK properties to already-seeded principal primary keys when available.
        Dictionary<string, object> fkValues = new(StringComparer.OrdinalIgnoreCase);
        foreach (IForeignKey fk in entityType.GetForeignKeys())
        {
            if (fk.Properties.Count == 1 && seededPks.TryGetValue(fk.PrincipalEntityType.ClrType, out object? principalPk))
            {
                fkValues[fk.Properties[0].Name] = principalPk;
            }
            else if (fk.IsRequired)
            {
                // Required FK has no seeded principal row — skip this entity cleanly.
                return null;
            }
        }

        HashSet<string> pkNames = pk is not null
            ? new HashSet<string>(pk.Properties.Select(static p => p.Name), StringComparer.OrdinalIgnoreCase)
            : [];

        foreach (IProperty prop in entityType.GetProperties())
        {
            PropertyInfo? clrProp = prop.PropertyInfo;
            if (clrProp is null || !clrProp.CanWrite || clrProp.GetIndexParameters().Length > 0)
            {
                continue;
            }

            // Skip DB-generated numeric identity PKs so PostgreSQL/SQL Server assigns them automatically.
            if (pkNames.Contains(prop.Name) && prop.ValueGenerated == ValueGenerated.OnAdd
                && (prop.ClrType == typeof(int) || prop.ClrType == typeof(long)))
            {
                continue;
            }

            if (fkValues.TryGetValue(prop.Name, out object? fkVal))
            {
                TrySetConverted(clrProp, instance, fkVal);
                continue;
            }

            string propName = prop.Name;
            Type targetType = Nullable.GetUnderlyingType(prop.ClrType) ?? prop.ClrType;

            if (propName.Equals("TenantId", StringComparison.OrdinalIgnoreCase))
            {
                TrySetConverted(clrProp, instance, tenantAId);
                continue;
            }

            if (propName.Equals("IsDeleted", StringComparison.OrdinalIgnoreCase))
            {
                TrySetConverted(clrProp, instance, false);
                continue;
            }

            if (propName.Equals("CreatorUserId", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("OwnerId", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("OwnerUserId", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("UserId", StringComparison.OrdinalIgnoreCase)
                || propName.Equals("AssignedToUserId", StringComparison.OrdinalIgnoreCase))
            {
                TrySetConverted(clrProp, instance, targetType == typeof(Guid) ? userAGuid : userAId);
                continue;
            }

            // Populate required/non-nullable properties, PKs, EntityId, AND nullable natural-key/indexed short strings
            // referenced by GET route parameters (e.g. {listKey}, {code}, {vesCd}) so lookup endpoints resolve cleanly.
            bool isRouteMatchedOrIndexedLookupString = targetType == typeof(string)
                && (prop.IsIndex()
                    || prop.IsUniqueIndex()
                    || (routeParameterHints is not null && routeParameterHints.Contains(propName))
                    || propName.EndsWith("Code", StringComparison.OrdinalIgnoreCase)
                    || propName.EndsWith("Key", StringComparison.OrdinalIgnoreCase)
                    || propName.EndsWith("Cd", StringComparison.OrdinalIgnoreCase));
            bool shouldPopulate = !prop.IsNullable
                || pkNames.Contains(propName)
                || propName.Equals("EntityId", StringComparison.OrdinalIgnoreCase)
                || isRouteMatchedOrIndexedLookupString;
            if (!shouldPopulate)
            {
                continue;
            }

            object? currentVal = clrProp.GetValue(instance);
            if (currentVal is not null && !IsDefaultValue(currentVal, targetType))
            {
                continue;
            }

            object? sampleVal = BuildSafePropertyValue(prop, targetType, entityType.ClrType.Name);
            if (sampleVal is not null)
            {
                TrySetConverted(clrProp, instance, sampleVal);
            }
        }

        return instance;
    }

    private void InitializeNullCollectionFields(object instance, Type clr)
    {
        for (Type? current = clr; current is not null && current != typeof(object); current = current.BaseType)
        {
            foreach (FieldInfo field in current.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            {
                if (field.GetValue(instance) is not null)
                {
                    continue;
                }

                Type ft = field.FieldType;
                if (!ft.IsAbstract && !ft.IsInterface && ft != typeof(string) &&
                    typeof(System.Collections.IEnumerable).IsAssignableFrom(ft) &&
                    ft.GetConstructor(Type.EmptyTypes) is not null)
                {
                    try
                    {
                        field.SetValue(instance, Activator.CreateInstance(ft));
                    }
                    catch (Exception ex)
                    {
                        _logger?.Debug(
                            "[AutoEntityDatabaseSeeder] Could not initialize collection field '{FieldName}' on '{TypeName}': {Message}",
                            field.Name,
                            clr.Name,
                            ex.Message);
                    }
                }
            }
        }
    }

    private static object? BuildSafePropertyValue(IProperty prop, Type targetType, string entityName)
    {
        if (targetType == typeof(string))
        {
            int maxLen = prop.GetMaxLength() ?? 32;
            string name = prop.Name;
            string raw = name.Contains("Email", StringComparison.OrdinalIgnoreCase) ? "seed-a@eval.local"
                : name.Contains("Phone", StringComparison.OrdinalIgnoreCase) ? "0901000001"
                : name.Contains("Code", StringComparison.OrdinalIgnoreCase) ? $"SC{Guid.NewGuid().ToString("N")[..6].ToUpperInvariant()}"
                : $"seed-{entityName.ToLowerInvariant()}-{Guid.NewGuid().ToString("N")[..6]}";
            return raw.Length > maxLen ? raw[..Math.Max(1, maxLen)] : raw;
        }

        if (targetType == typeof(Guid))
        {
            return Guid.NewGuid();
        }

        if (targetType == typeof(DateTime))
        {
            return DateTime.UtcNow;
        }

        if (targetType == typeof(DateTimeOffset))
        {
            return DateTimeOffset.UtcNow;
        }

        if (targetType == typeof(bool))
        {
            return true;
        }

        if (targetType == typeof(int) || targetType == typeof(long) || targetType == typeof(short) || targetType == typeof(decimal) || targetType == typeof(double))
        {
            return Convert.ChangeType(1, targetType, CultureInfo.InvariantCulture);
        }

        if (targetType.IsEnum)
        {
            Array values = Enum.GetValues(targetType);
            return values.Length > 0 ? values.GetValue(0) : null;
        }

        return null;
    }

    private static bool IsDefaultValue(object value, Type targetType)
    {
        if (value is string s)
        {
            return string.IsNullOrWhiteSpace(s);
        }

        if (value is Guid g)
        {
            return g == Guid.Empty;
        }

        if (value is DateTime dt)
        {
            return dt == default;
        }

        if (value is DateTimeOffset dto)
        {
            return dto == default;
        }

        return targetType.IsValueType && value.Equals(Activator.CreateInstance(targetType));
    }

    private void TrySetConverted(PropertyInfo prop, object target, object value)
    {
        try
        {
            Type dest = Nullable.GetUnderlyingType(prop.PropertyType) ?? prop.PropertyType;
            if (dest.IsInstanceOfType(value))
            {
                prop.SetValue(target, value);
                return;
            }

            if (dest == typeof(string))
            {
                prop.SetValue(target, value.ToString());
                return;
            }

            if (dest == typeof(Guid) && value is string str && Guid.TryParse(str, out Guid g))
            {
                prop.SetValue(target, g);
                return;
            }

            object converted = Convert.ChangeType(value, dest, CultureInfo.InvariantCulture);
            prop.SetValue(target, converted);
        }
        catch (Exception ex)
        {
            _logger?.Debug(
                "[AutoEntityDatabaseSeeder] Could not assign '{PropName}' on '{TargetType}': {Message}",
                prop.Name,
                target.GetType().Name,
                ex.Message);
        }
    }

    private static object? ExtractPrimaryKeyValue(object entity, IEntityType entityType)
    {
        IProperty? pkProp = entityType.FindPrimaryKey()?.Properties.FirstOrDefault();
        if (pkProp?.PropertyInfo is null)
        {
            return null;
        }

        object? val = pkProp.PropertyInfo.GetValue(entity);
        if (val is null)
        {
            return null;
        }

        if (val is Guid g && g == Guid.Empty)
        {
            return null;
        }

        string? text = val.ToString();
        return string.IsNullOrWhiteSpace(text) || text == "0" ? null : val;
    }

    private static void RecordSeededKey(Dictionary<string, string> seeded, IEntityType entityType, object pkValue)
    {
        string idText = pkValue is Guid g ? g.ToString("D") : pkValue.ToString() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(idText))
        {
            return;
        }

        string clrName = entityType.ClrType.Name;
        seeded.TryAdd(clrName, idText);

        string stripped = clrName.EndsWith("Entity", StringComparison.OrdinalIgnoreCase) && clrName.Length > 6
            ? clrName[..^6]
            : clrName;
        seeded.TryAdd(stripped, idText);

        if (stripped.StartsWith("Crm", StringComparison.OrdinalIgnoreCase) && stripped.Length > 3)
        {
            string shortName = stripped[3..];
            seeded.TryAdd(shortName, idText);
            seeded.TryAdd($"crm/{shortName.ToLowerInvariant()}", idText);
        }

        string? tableName = entityType.GetTableName();
        if (!string.IsNullOrWhiteSpace(tableName))
        {
            seeded.TryAdd(tableName, idText);
        }
    }

    private static Guid CreateDeterministicGuid(string input)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes($"muonroi-sec-seed:{input}"));
        byte[] guidBytes = new byte[16];
        Array.Copy(hash, guidBytes, 16);
        guidBytes[6] = (byte)((guidBytes[6] & 0x0F) | 0x50);
        guidBytes[8] = (byte)((guidBytes[8] & 0x3F) | 0x80);
        return new Guid(guidBytes);
    }
}
