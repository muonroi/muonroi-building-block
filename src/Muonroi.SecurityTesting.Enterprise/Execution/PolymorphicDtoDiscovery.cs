using System.Runtime.Serialization;
using System.Text.Json.Serialization.Metadata;
using Muonroi.SecurityTesting.Enterprise.Iast;
using Muonroi.SecurityTesting.Enterprise.Options;

namespace Muonroi.SecurityTesting.Enterprise.Execution;

/// <summary>
/// A concrete polymorphic or nested DTO mutation target discovered from an endpoint's request body CLR type
/// for server-side input probes (Aspect 4 / A4-2).
/// </summary>
/// <param name="FieldPath">Dot-separated JSON field path (e.g. <c>action.url</c> or <c>action[Webhook].url</c>).</param>
/// <param name="LeafFieldName">Leaf property name (e.g. <c>url</c>).</param>
/// <param name="SubtypeName">Concrete polymorphic subtype CLR name, or <see langword="null"/> for non-polymorphic nested objects.</param>
/// <param name="IsUriOrUrlLike">Whether the leaf property is a <see cref="Uri"/> or matches URL-like hints.</param>
/// <param name="IsPathLike">Whether the leaf property looks like a file/path input.</param>
/// <param name="BuildMutatedBody">Factory producing the full JSON body with the given canary string injected at this target.</param>
internal sealed record PolymorphicBodyMutationTarget(
    string FieldPath,
    string LeafFieldName,
    string? SubtypeName,
    bool IsUriOrUrlLike,
    bool IsPathLike,
    Func<string, string> BuildMutatedBody);

/// <summary>
/// Discovers concrete subtypes of polymorphic DTO properties (via <c>[JsonDerivedType]</c>,
/// <c>[JsonPolymorphic]</c>, <c>JsonSerializerOptions.TypeInfoResolver</c>, <c>[KnownType]</c>,
/// custom discriminator attributes/converters, and assembly subtype scanning) as well as nested
/// object <see cref="string"/>/<see cref="Uri"/> properties so server-side input probes reach
/// URL, path, SQL, and template fields inside nested and polymorphic request bodies (Aspect 4 / A4-2).
/// </summary>
internal static class PolymorphicDtoDiscovery
{
    private const int MaxDepth = 4;
    private const int MaxSubtypesPerSlot = 24;
    private const int MaxTargetsPerEndpoint = 48;

    private static readonly ConcurrentDictionary<Type, IReadOnlyList<DiscoveredSubtype>> SubtypeCache = new();

    private static readonly string[] DefaultDiscriminatorPropertyCandidates =
    [
        "$type",
        "actionType",
        "triggerType",
        "type",
        "kind",
        "discriminator"
    ];

    private static readonly string[] PathFieldHints =
    [
        "path",
        "file",
        "filename",
        "filepath",
        "folder",
        "directory",
        "dir",
        "template",
        "location",
        "source",
        "destination"
    ];

    internal sealed record DiscoveredSubtype(
        Type ConcreteType,
        string DiscriminatorPropertyName,
        IReadOnlyList<string> DiscriminatorValues);

    /// <summary>
    /// Enumerates nested concrete object and polymorphic subtype string/<see cref="Uri"/> targets
    /// for <paramref name="endpoint"/>, anchored onto <paramref name="baseOwnerBodyJson"/> when available.
    /// </summary>
    public static IReadOnlyList<PolymorphicBodyMutationTarget> DiscoverTargets(
        MApiSecurityEndpointNode endpoint,
        EnterpriseSecurityAuditOptions options,
        IServiceProvider? hostServices,
        string? baseOwnerBodyJson,
        IReadOnlyDictionary<string, string>? disposableTargetEntityIds = null,
        IReadOnlySet<string>? protectedPersonaIds = null,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? harvestedFieldValues = null,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? discoveredResourceIds = null,
        ILogger? logger = null,
        string? effectiveTenantAId = null)
    {
        if (!EndpointPayloadSynthesizer.MethodSupportsBody(endpoint.Transport.HttpMethod))
        {
            return [];
        }

        Type? rootType = EndpointPayloadSynthesizer.ResolveClrType(endpoint.Transport.RequestBodyTypeName);
        if (rootType is null)
        {
            return [];
        }

        JsonObject? baseRootObj = TryParseJsonObject(baseOwnerBodyJson, logger);
        List<PolymorphicBodyMutationTarget> targets = [];
        HashSet<string> dedupKeys = new(StringComparer.OrdinalIgnoreCase);

        WalkType(
            currentType: rootType,
            currentPathSegments: [],
            currentBaseNode: baseRootObj,
            depth: 0,
            visitedTypes: [rootType],
            endpoint,
            options,
            hostServices,
            baseRootObj,
            disposableTargetEntityIds,
            protectedPersonaIds,
            harvestedFieldValues,
            discoveredResourceIds,
            logger,
            effectiveTenantAId,
            targets,
            dedupKeys);

        // Prioritize Uri/URL-like polymorphic fields first, then path-like, then general strings.
        return targets
            .OrderByDescending(static t => t.SubtypeName is not null)
            .ThenByDescending(static t => t.IsUriOrUrlLike)
            .ThenByDescending(static t => t.IsPathLike)
            .Take(MaxTargetsPerEndpoint)
            .ToList();
    }

    private static void WalkType(
        Type currentType,
        List<PathStep> currentPathSegments,
        JsonNode? currentBaseNode,
        int depth,
        HashSet<Type> visitedTypes,
        MApiSecurityEndpointNode endpoint,
        EnterpriseSecurityAuditOptions options,
        IServiceProvider? hostServices,
        JsonObject? baseRootObj,
        IReadOnlyDictionary<string, string>? disposableTargetEntityIds,
        IReadOnlySet<string>? protectedPersonaIds,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? harvestedFieldValues,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? discoveredResourceIds,
        ILogger? logger,
        string? effectiveTenantAId,
        List<PolymorphicBodyMutationTarget> targets,
        HashSet<string> dedupKeys)
    {
        if (depth >= MaxDepth || targets.Count >= MaxTargetsPerEndpoint * 2)
        {
            return;
        }

        JsonObject? currentBaseObj = currentBaseNode as JsonObject;

        foreach (PropertyInfo prop in currentType.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (!prop.CanRead || prop.GetIndexParameters().Length > 0)
            {
                continue;
            }

            if (prop.GetCustomAttribute<JsonIgnoreAttribute>(inherit: true) is { Condition: JsonIgnoreCondition.Always })
            {
                continue;
            }

            Type propType = Nullable.GetUnderlyingType(prop.PropertyType) ?? prop.PropertyType;
            string jsonPropName = ResolveJsonPropertyName(prop);

            // Top-level string/Uri properties are already probed by standard Phase 5; we focus on depth >= 1
            // OR polymorphic slots at any depth (depth >= 0).
            if (propType == typeof(string) || propType == typeof(Uri))
            {
                if (depth == 0)
                {
                    continue;
                }

                List<PathStep> leafPath = [.. currentPathSegments, new PathStep(jsonPropName, IsArrayElement: false)];
                string fieldPath = FormatPath(leafPath);
                if (!dedupKeys.Add($"nested|{fieldPath}"))
                {
                    continue;
                }

                bool isUriOrUrl = propType == typeof(Uri) || EndpointPayloadSynthesizer.LooksLikeUrlField(prop.Name);
                bool isPath = LooksLikePathField(prop.Name);

                targets.Add(new PolymorphicBodyMutationTarget(
                    FieldPath: fieldPath,
                    LeafFieldName: jsonPropName,
                    SubtypeName: null,
                    IsUriOrUrlLike: isUriOrUrl,
                    IsPathLike: isPath,
                    BuildMutatedBody: canary => BuildNestedMutatedBody(
                        endpoint,
                        options,
                        baseRootObj,
                        leafPath,
                        canary,
                        disposableTargetEntityIds,
                        protectedPersonaIds,
                        harvestedFieldValues,
                        discoveredResourceIds,
                        logger,
                        effectiveTenantAId)));
                continue;
            }

            if (IsScalarOrIgnoredType(propType))
            {
                continue;
            }

            // Handle collections whose element type is a complex or polymorphic type (e.g. List<RuleActionDto>).
            bool isCollection = false;
            Type targetObjectType = propType;
            if (typeof(System.Collections.IEnumerable).IsAssignableFrom(propType)
                && !IsDictionaryType(propType))
            {
                Type? elemType = ResolveEnumerableElementType(propType);
                if (elemType is null || IsScalarOrIgnoredType(elemType) || elemType == typeof(string) || elemType == typeof(Uri))
                {
                    continue;
                }

                isCollection = true;
                targetObjectType = Nullable.GetUnderlyingType(elemType) ?? elemType;
            }
            else if (IsDictionaryType(propType))
            {
                continue;
            }

            JsonNode? childBaseNode = TryGetPropertyCaseInsensitive(currentBaseObj, jsonPropName);
            JsonNode? elementBaseNode = isCollection && childBaseNode is JsonArray arr && arr.Count > 0
                ? arr[0]
                : childBaseNode;

            // 1. Check whether targetObjectType is polymorphic (abstract, interface, [JsonPolymorphic], [JsonDerivedType], or has concrete subclasses).
            IReadOnlyList<DiscoveredSubtype> subtypes = DiscoverConcreteSubtypes(
                targetObjectType,
                prop,
                elementBaseNode as JsonObject,
                hostServices,
                logger);

            if (subtypes.Count > 0)
            {
                List<PathStep> slotPath = [.. currentPathSegments, new PathStep(jsonPropName, IsArrayElement: isCollection)];
                foreach (DiscoveredSubtype subtype in subtypes.Take(MaxSubtypesPerSlot))
                {
                    AddPolymorphicSubtypeTargets(
                        slotPath,
                        subtype,
                        endpoint,
                        options,
                        baseRootObj,
                        disposableTargetEntityIds,
                        protectedPersonaIds,
                        harvestedFieldValues,
                        discoveredResourceIds,
                        logger,
                        effectiveTenantAId,
                        targets,
                        dedupKeys);
                }

                continue;
            }

            // 2. Non-polymorphic nested concrete class/struct: recurse to find nested string/Uri or deeper polymorphic slots.
            if (!targetObjectType.IsAbstract && !targetObjectType.IsInterface && visitedTypes.Add(targetObjectType))
            {
                try
                {
                    List<PathStep> nextPath = [.. currentPathSegments, new PathStep(jsonPropName, IsArrayElement: isCollection)];
                    WalkType(
                        targetObjectType,
                        nextPath,
                        elementBaseNode,
                        depth + 1,
                        visitedTypes,
                        endpoint,
                        options,
                        hostServices,
                        baseRootObj,
                        disposableTargetEntityIds,
                        protectedPersonaIds,
                        harvestedFieldValues,
                        discoveredResourceIds,
                        logger,
                        effectiveTenantAId,
                        targets,
                        dedupKeys);
                }
                finally
                {
                    visitedTypes.Remove(targetObjectType);
                }
            }
        }
    }

    private static void AddPolymorphicSubtypeTargets(
        IReadOnlyList<PathStep> slotPath,
        DiscoveredSubtype subtype,
        MApiSecurityEndpointNode endpoint,
        EnterpriseSecurityAuditOptions options,
        JsonObject? baseRootObj,
        IReadOnlyDictionary<string, string>? disposableTargetEntityIds,
        IReadOnlySet<string>? protectedPersonaIds,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? harvestedFieldValues,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? discoveredResourceIds,
        ILogger? logger,
        string? effectiveTenantAId,
        List<PolymorphicBodyMutationTarget> targets,
        HashSet<string> dedupKeys)
    {
        List<PropertyInfo> stringOrUriProps = [];
        foreach (PropertyInfo subProp in subtype.ConcreteType.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (!subProp.CanRead || subProp.GetIndexParameters().Length > 0)
            {
                continue;
            }

            if (subProp.GetCustomAttribute<JsonIgnoreAttribute>(inherit: true) is { Condition: JsonIgnoreCondition.Always })
            {
                continue;
            }

            Type unwrapped = Nullable.GetUnderlyingType(subProp.PropertyType) ?? subProp.PropertyType;
            if (unwrapped == typeof(string) || unwrapped == typeof(Uri))
            {
                string propJsonName = ResolveJsonPropertyName(subProp);
                if (string.Equals(propJsonName, subtype.DiscriminatorPropertyName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                stringOrUriProps.Add(subProp);
            }
        }

        // Prioritize Uri / URL-like / path-like properties on each subtype.
        IOrderedEnumerable<PropertyInfo> orderedProps = stringOrUriProps
            .OrderByDescending(static p => (Nullable.GetUnderlyingType(p.PropertyType) ?? p.PropertyType) == typeof(Uri))
            .ThenByDescending(static p => EndpointPayloadSynthesizer.LooksLikeUrlField(p.Name))
            .ThenByDescending(static p => LooksLikePathField(p.Name));

        foreach (PropertyInfo subProp in orderedProps)
        {
            Type unwrapped = Nullable.GetUnderlyingType(subProp.PropertyType) ?? subProp.PropertyType;
            bool isUriOrUrl = unwrapped == typeof(Uri) || EndpointPayloadSynthesizer.LooksLikeUrlField(subProp.Name);
            bool isPath = LooksLikePathField(subProp.Name);
            string leafJsonName = ResolveJsonPropertyName(subProp);

            // Emit at most 2 discriminator variants for URL/Uri fields (primary + fallback if ambiguous),
            // and 1 variant for general string fields to keep probe count bounded.
            int maxDiscVariants = isUriOrUrl || isPath ? Math.Min(2, subtype.DiscriminatorValues.Count) : 1;
            for (int d = 0; d < maxDiscVariants; d++)
            {
                string discValue = subtype.DiscriminatorValues[d];
                string slotPathStr = FormatPath(slotPath);
                string fieldPath = $"{slotPathStr}[{discValue}].{leafJsonName}";
                if (!dedupKeys.Add($"poly|{subtype.ConcreteType.FullName}|{discValue}|{leafJsonName}"))
                {
                    continue;
                }

                string capturedDiscProp = subtype.DiscriminatorPropertyName;
                string capturedDiscVal = discValue;
                Type capturedSubtype = subtype.ConcreteType;

                targets.Add(new PolymorphicBodyMutationTarget(
                    FieldPath: fieldPath,
                    LeafFieldName: leafJsonName,
                    SubtypeName: capturedSubtype.Name,
                    IsUriOrUrlLike: isUriOrUrl,
                    IsPathLike: isPath,
                    BuildMutatedBody: canary => BuildPolymorphicMutatedBody(
                        endpoint,
                        options,
                        baseRootObj,
                        slotPath,
                        capturedSubtype,
                        capturedDiscProp,
                        capturedDiscVal,
                        leafJsonName,
                        canary,
                        disposableTargetEntityIds,
                        protectedPersonaIds,
                        harvestedFieldValues,
                        discoveredResourceIds,
                        logger,
                        effectiveTenantAId)));
            }
        }
    }

    internal static IReadOnlyList<DiscoveredSubtype> DiscoverConcreteSubtypes(
        Type baseType,
        PropertyInfo? declaringProperty,
        JsonObject? observedBaseObject,
        IServiceProvider? hostServices,
        ILogger? logger = null)
    {
        if (baseType == typeof(object)
            || baseType == typeof(string)
            || baseType == typeof(Uri)
            || baseType.IsPrimitive
            || baseType.IsEnum
            || baseType.IsValueType)
        {
            return [];
        }

        string? observedDiscriminatorProp = InferDiscriminatorPropertyNameFromBaseline(observedBaseObject);

        IReadOnlyList<DiscoveredSubtype> cached = SubtypeCache.GetOrAdd(
            baseType,
            t => DiscoverConcreteSubtypesUncached(t, hostServices, logger));

        if (cached.Count == 0)
        {
            return [];
        }

        // If the declaring property itself carries a custom [JsonConverter(..., "discriminatorProp")] or
        // the live owner baseline revealed the exact discriminator property name, prefer that property name!
        string? propConverterDisc = TryExtractDiscriminatorPropertyFromAttributes(declaringProperty);
        string? overrideDiscProp = !string.IsNullOrWhiteSpace(observedDiscriminatorProp)
            ? observedDiscriminatorProp
            : propConverterDisc;

        if (string.IsNullOrWhiteSpace(overrideDiscProp))
        {
            return cached;
        }

        return cached
            .Select(s => string.Equals(s.DiscriminatorPropertyName, overrideDiscProp, StringComparison.OrdinalIgnoreCase)
                ? s
                : s with { DiscriminatorPropertyName = overrideDiscProp })
            .ToList();
    }

    private static IReadOnlyList<DiscoveredSubtype> DiscoverConcreteSubtypesUncached(
        Type baseType,
        IServiceProvider? hostServices,
        ILogger? logger)
    {
        bool isPolymorphicCandidate = baseType.IsAbstract
            || baseType.IsInterface
            || baseType.GetCustomAttribute<JsonPolymorphicAttribute>(inherit: true) is not null
            || baseType.GetCustomAttributes<JsonDerivedTypeAttribute>(inherit: true).Any()
            || baseType.GetCustomAttributes<KnownTypeAttribute>(inherit: true).Any()
            || HasPolymorphicConverterOrSubTypeAttribute(baseType);

        if (!isPolymorphicCandidate)
        {
            return [];
        }

        string discriminatorProp = ResolveDiscriminatorPropertyName(baseType, hostServices, logger);
        Dictionary<Type, List<string>> derivedDiscriminators = [];

        void AddDerived(Type derivedType, string? explicitDiscriminator)
        {
            if (derivedType.IsAbstract || derivedType.IsInterface || derivedType.ContainsGenericParameters)
            {
                return;
            }

            if (!baseType.IsAssignableFrom(derivedType) || derivedType == baseType)
            {
                return;
            }

            if (!derivedDiscriminators.TryGetValue(derivedType, out List<string>? values))
            {
                values = [];
                derivedDiscriminators[derivedType] = values;
            }

            if (!string.IsNullOrWhiteSpace(explicitDiscriminator)
                && !values.Contains(explicitDiscriminator, StringComparer.Ordinal))
            {
                values.Insert(0, explicitDiscriminator);
            }
        }

        // 1. Standard System.Text.Json [JsonDerivedType] attributes.
        foreach (JsonDerivedTypeAttribute attr in baseType.GetCustomAttributes<JsonDerivedTypeAttribute>(inherit: true))
        {
            AddDerived(attr.DerivedType, attr.TypeDiscriminator?.ToString());
        }

        // 2. System.Text.Json JsonTypeInfo.PolymorphismOptions from DI JsonOptions if registered.
        TryCollectFromJsonSerializerOptions(baseType, hostServices, logger, ref discriminatorProp, AddDerived);

        // 3. [KnownType(typeof(...))] attributes.
        foreach (KnownTypeAttribute attr in baseType.GetCustomAttributes<KnownTypeAttribute>(inherit: true))
        {
            if (attr.Type is not null)
            {
                AddDerived(attr.Type, explicitDiscriminator: null);
            }
        }

        // 4. Custom subtype attributes (e.g. JsonSubtypes.KnownSubTypeAttribute, NJsonSchema KnownType, etc.).
        CollectFromCustomSubTypeAttributes(baseType, AddDerived);

        // 5. Reflection scan across declaring assembly & same-prefix application assemblies.
        string? baseAssemblyPrefix = GetAssemblyPrefix(baseType.Assembly.GetName().Name);
        foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            string? asmName = asm.GetName().Name;
            if (asm != baseType.Assembly
                && (string.IsNullOrWhiteSpace(baseAssemblyPrefix)
                    || string.IsNullOrWhiteSpace(asmName)
                    || !asmName.StartsWith(baseAssemblyPrefix, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            Type[] exportedTypes;
            try
            {
                exportedTypes = asm.GetTypes();
            }
            catch (ReflectionTypeLoadException rtle)
            {
                exportedTypes = rtle.Types.Where(static t => t is not null).Cast<Type>().ToArray();
            }
            catch (Exception ex)
            {
                logger?.Debug("[PolymorphicDtoDiscovery] Skipping assembly '{AssemblyName}' during subtype scan: {Message}", asmName, ex.Message);
                continue;
            }

            foreach (Type candidate in exportedTypes)
            {
                if (candidate.IsPublic && !candidate.IsAbstract && !candidate.IsInterface
                    && !candidate.ContainsGenericParameters
                    && candidate != baseType
                    && baseType.IsAssignableFrom(candidate))
                {
                    AddDerived(candidate, TryReadTypeDiscriminatorFromSubtype(candidate, discriminatorProp, logger));
                }
            }
        }

        List<DiscoveredSubtype> results = [];
        foreach ((Type concreteType, List<string> explicitValues) in derivedDiscriminators)
        {
            List<string> candidateValues = [.. explicitValues];

            string? attrOrPropValue = TryReadTypeDiscriminatorFromSubtype(concreteType, discriminatorProp, logger);
            if (!string.IsNullOrWhiteSpace(attrOrPropValue)
                && !candidateValues.Contains(attrOrPropValue, StringComparer.Ordinal))
            {
                candidateValues.Add(attrOrPropValue);
            }

            // Compute suffix-stripped name relative to baseType (e.g. WebhookRuleActionDto - RuleActionDto = Webhook).
            string? stripped = StripCommonBaseSuffix(baseType.Name, concreteType.Name);
            if (!string.IsNullOrWhiteSpace(stripped)
                && !candidateValues.Contains(stripped, StringComparer.Ordinal))
            {
                candidateValues.Add(stripped);
            }

            if (!candidateValues.Contains(concreteType.Name, StringComparer.Ordinal))
            {
                candidateValues.Add(concreteType.Name);
            }

            results.Add(new DiscoveredSubtype(concreteType, discriminatorProp, candidateValues));
        }

        // Prioritize subtypes that declare Uri or URL-like string fields!
        return results
            .OrderByDescending(static s => HasUriOrUrlProperty(s.ConcreteType))
            .ThenByDescending(static s => HasPathProperty(s.ConcreteType))
            .ThenBy(static s => s.ConcreteType.Name, StringComparer.Ordinal)
            .ToList();
    }

    private static string BuildNestedMutatedBody(
        MApiSecurityEndpointNode endpoint,
        EnterpriseSecurityAuditOptions options,
        JsonObject? baseRootObj,
        IReadOnlyList<PathStep> leafPath,
        string canary,
        IReadOnlyDictionary<string, string>? disposableTargetEntityIds,
        IReadOnlySet<string>? protectedPersonaIds,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? harvestedFieldValues,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? discoveredResourceIds,
        ILogger? logger,
        string? effectiveTenantAId)
    {
        JsonObject root = CloneOrBuildBaseRoot(
            endpoint,
            options,
            baseRootObj,
            disposableTargetEntityIds,
            protectedPersonaIds,
            harvestedFieldValues,
            discoveredResourceIds,
            logger,
            effectiveTenantAId);

        SetNodeAtPath(root, leafPath, JsonValue.Create(canary));
        return root.ToJsonString();
    }

    private static string BuildPolymorphicMutatedBody(
        MApiSecurityEndpointNode endpoint,
        EnterpriseSecurityAuditOptions options,
        JsonObject? baseRootObj,
        IReadOnlyList<PathStep> slotPath,
        Type concreteSubtype,
        string discriminatorPropName,
        string discriminatorValue,
        string targetLeafJsonName,
        string canary,
        IReadOnlyDictionary<string, string>? disposableTargetEntityIds,
        IReadOnlySet<string>? protectedPersonaIds,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? harvestedFieldValues,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? discoveredResourceIds,
        ILogger? logger,
        string? effectiveTenantAId)
    {
        JsonObject root = CloneOrBuildBaseRoot(
            endpoint,
            options,
            baseRootObj,
            disposableTargetEntityIds,
            protectedPersonaIds,
            harvestedFieldValues,
            discoveredResourceIds,
            logger,
            effectiveTenantAId);

        SensitiveLeakLogSpy scratchSpy = new(null, new SecurityProbeCaptureContext());
        JsonObject subtypeNode = EndpointPayloadSynthesizer.BuildJsonObjectForSubtype(
            concreteSubtype,
            endpoint,
            options,
            scratchSpy,
            disposableTargetEntityIds,
            protectedPersonaIds,
            harvestedFieldValues,
            discoveredResourceIds,
            logger,
            effectiveTenantAId);

        // Place discriminator property FIRST (System.Text.Json requires $type / discriminator before other properties!).
        JsonObject orderedSubtype = new()
        {
            [discriminatorPropName] = discriminatorValue
        };

        foreach (KeyValuePair<string, JsonNode?> kvp in subtypeNode)
        {
            if (string.Equals(kvp.Key, discriminatorPropName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (string.Equals(kvp.Key, targetLeafJsonName, StringComparison.OrdinalIgnoreCase))
            {
                orderedSubtype[kvp.Key] = canary;
            }
            else
            {
                orderedSubtype[kvp.Key] = kvp.Value?.DeepClone();
            }
        }

        if (!orderedSubtype.Any(k => string.Equals(k.Key, targetLeafJsonName, StringComparison.OrdinalIgnoreCase)))
        {
            orderedSubtype[targetLeafJsonName] = canary;
        }

        SetNodeAtPath(root, slotPath, orderedSubtype);
        return root.ToJsonString();
    }

    private static JsonObject CloneOrBuildBaseRoot(
        MApiSecurityEndpointNode endpoint,
        EnterpriseSecurityAuditOptions options,
        JsonObject? baseRootObj,
        IReadOnlyDictionary<string, string>? disposableTargetEntityIds,
        IReadOnlySet<string>? protectedPersonaIds,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? harvestedFieldValues,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? discoveredResourceIds,
        ILogger? logger,
        string? effectiveTenantAId)
    {
        if (baseRootObj is not null)
        {
            return (JsonObject)baseRootObj.DeepClone();
        }

        SensitiveLeakLogSpy scratchSpy = new(null, new SecurityProbeCaptureContext());
        return EndpointPayloadSynthesizer.BuildJsonPayload(
            endpoint,
            options,
            scratchSpy,
            propertyOverrides: null,
            disposableTargetEntityIds,
            protectedPersonaIds,
            harvestedFieldValues,
            discoveredResourceIds,
            logger,
            effectiveTenantAId) ?? new JsonObject();
    }

    private static void SetNodeAtPath(JsonObject root, IReadOnlyList<PathStep> path, JsonNode? value)
    {
        if (path.Count == 0)
        {
            return;
        }

        JsonObject current = root;
        for (int i = 0; i < path.Count - 1; i++)
        {
            PathStep step = path[i];
            JsonNode? existing = TryGetPropertyCaseInsensitive(current, step.PropertyName, out string? existingKey);
            string key = existingKey ?? step.PropertyName;

            if (step.IsArrayElement)
            {
                if (existing is not JsonArray arr)
                {
                    arr = new JsonArray();
                    current[key] = arr;
                }

                if (arr.Count == 0 || arr[0] is not JsonObject existingElem)
                {
                    JsonObject elem = new();
                    if (arr.Count == 0)
                    {
                        arr.Add(elem);
                    }
                    else
                    {
                        arr[0] = elem;
                    }

                    current = elem;
                }
                else
                {
                    current = existingElem;
                }
            }
            else
            {
                if (existing is not JsonObject child)
                {
                    child = new JsonObject();
                    current[key] = child;
                }

                current = child;
            }
        }

        PathStep last = path[^1];
        _ = TryGetPropertyCaseInsensitive(current, last.PropertyName, out string? lastExistingKey);
        string lastKey = lastExistingKey ?? last.PropertyName;
        if (last.IsArrayElement)
        {
            JsonArray arr = new();
            if (value is not null)
            {
                arr.Add(value);
            }

            current[lastKey] = arr;
        }
        else
        {
            current[lastKey] = value;
        }
    }

    private static void TryCollectFromJsonSerializerOptions(
        Type baseType,
        IServiceProvider? hostServices,
        ILogger? logger,
        ref string discriminatorProp,
        Action<Type, string?> addDerived)
    {
        if (hostServices is null)
        {
            return;
        }

        try
        {
            IOptions<Microsoft.AspNetCore.Mvc.JsonOptions>? mvcJsonOptions =
                hostServices.GetService<IOptions<Microsoft.AspNetCore.Mvc.JsonOptions>>();
            JsonSerializerOptions? serializerOptions = mvcJsonOptions?.Value?.JsonSerializerOptions;
            if (serializerOptions?.TypeInfoResolver is null)
            {
                return;
            }

            JsonTypeInfo? typeInfo = serializerOptions.TypeInfoResolver.GetTypeInfo(baseType, serializerOptions);
            JsonPolymorphismOptions? poly = typeInfo?.PolymorphismOptions;
            if (poly is null)
            {
                return;
            }

            if (!string.IsNullOrWhiteSpace(poly.TypeDiscriminatorPropertyName))
            {
                discriminatorProp = poly.TypeDiscriminatorPropertyName;
            }

            foreach (JsonDerivedType dt in poly.DerivedTypes)
            {
                addDerived(dt.DerivedType, dt.TypeDiscriminator?.ToString());
            }
        }
        catch (Exception ex)
        {
            // Ignore apps whose JsonSerializerOptions are not resolvable outside request scope.
            logger?.Debug("[PolymorphicDtoDiscovery] Could not inspect JsonSerializerOptions for '{TypeName}': {Message}", baseType.Name, ex.Message);
        }
    }

    private static void CollectFromCustomSubTypeAttributes(Type baseType, Action<Type, string?> addDerived)
    {
        foreach (CustomAttributeData attrData in baseType.GetCustomAttributesData())
        {
            string attrName = attrData.AttributeType.Name;
            if (!attrName.Contains("SubType", StringComparison.OrdinalIgnoreCase)
                && !attrName.Contains("DerivedType", StringComparison.OrdinalIgnoreCase)
                && !attrName.Contains("KnownType", StringComparison.OrdinalIgnoreCase)
                && !attrName.Contains("Polymorphic", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            Type? subType = null;
            string? disc = null;
            foreach (CustomAttributeTypedArgument arg in attrData.ConstructorArguments)
            {
                if (arg.Value is Type t)
                {
                    subType ??= t;
                }
                else if (arg.Value is string s && !string.IsNullOrWhiteSpace(s))
                {
                    disc ??= s;
                }
            }

            if (subType is not null)
            {
                addDerived(subType, disc);
            }
        }
    }

    private static string ResolveDiscriminatorPropertyName(Type baseType, IServiceProvider? hostServices, ILogger? logger)
    {
        JsonPolymorphicAttribute? polyAttr = baseType.GetCustomAttribute<JsonPolymorphicAttribute>(inherit: true);
        if (!string.IsNullOrWhiteSpace(polyAttr?.TypeDiscriminatorPropertyName))
        {
            return polyAttr.TypeDiscriminatorPropertyName;
        }

        string? fromCustomAttr = TryExtractDiscriminatorPropertyFromAttributes(baseType);
        if (!string.IsNullOrWhiteSpace(fromCustomAttr))
        {
            return fromCustomAttr;
        }

        if (hostServices is not null)
        {
            try
            {
                IOptions<Microsoft.AspNetCore.Mvc.JsonOptions>? mvcJsonOptions =
                    hostServices.GetService<IOptions<Microsoft.AspNetCore.Mvc.JsonOptions>>();
                JsonSerializerOptions? serializerOptions = mvcJsonOptions?.Value?.JsonSerializerOptions;
                JsonTypeInfo? typeInfo = serializerOptions?.TypeInfoResolver?.GetTypeInfo(baseType, serializerOptions);
                if (!string.IsNullOrWhiteSpace(typeInfo?.PolymorphismOptions?.TypeDiscriminatorPropertyName))
                {
                    return typeInfo.PolymorphismOptions.TypeDiscriminatorPropertyName;
                }
            }
            catch (Exception ex)
            {
                // Non-fatal: fall back to default discriminator property name.
                logger?.Debug("[PolymorphicDtoDiscovery] Could not read discriminator property from JsonSerializerOptions for '{TypeName}': {Message}", baseType.Name, ex.Message);
            }
        }

        // Check if baseType declares an explicit discriminator-named string property (e.g. ActionType, Type, Kind).
        foreach (string candidate in DefaultDiscriminatorPropertyCandidates)
        {
            if (candidate.StartsWith('$'))
            {
                continue;
            }

            PropertyInfo? matchingProp = baseType
                .GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .FirstOrDefault(p => p.PropertyType == typeof(string)
                    && string.Equals(ResolveJsonPropertyName(p), candidate, StringComparison.OrdinalIgnoreCase));
            if (matchingProp is not null)
            {
                return ResolveJsonPropertyName(matchingProp);
            }
        }

        return "$type";
    }

    private static string? TryExtractDiscriminatorPropertyFromAttributes(MemberInfo? member)
    {
        if (member is null)
        {
            return null;
        }

        foreach (CustomAttributeData attrData in member.GetCustomAttributesData())
        {
            string attrName = attrData.AttributeType.Name;
            if (!attrName.Contains("Converter", StringComparison.OrdinalIgnoreCase)
                && !attrName.Contains("Polymorphic", StringComparison.OrdinalIgnoreCase)
                && !attrName.Contains("Discriminator", StringComparison.OrdinalIgnoreCase)
                && !attrName.Contains("Inheritance", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            foreach (CustomAttributeNamedArgument named in attrData.NamedArguments)
            {
                if (named.TypedValue.Value is string s
                    && !string.IsNullOrWhiteSpace(s)
                    && (named.MemberName.Contains("Discriminator", StringComparison.OrdinalIgnoreCase)
                        || named.MemberName.Contains("PropertyName", StringComparison.OrdinalIgnoreCase)))
                {
                    return s;
                }
            }

            foreach (CustomAttributeTypedArgument arg in attrData.ConstructorArguments)
            {
                if (arg.Value is string s && !string.IsNullOrWhiteSpace(s) && s.Length <= 40 && !s.Contains(' '))
                {
                    return s;
                }

                if (arg.Value is IReadOnlyCollection<CustomAttributeTypedArgument> paramsArgs)
                {
                    foreach (CustomAttributeTypedArgument elem in paramsArgs)
                    {
                        if (elem.Value is string ps && !string.IsNullOrWhiteSpace(ps) && ps.Length <= 40 && !ps.Contains(' '))
                        {
                            return ps;
                        }
                    }
                }
            }
        }

        return null;
    }

    private static string? InferDiscriminatorPropertyNameFromBaseline(JsonObject? obj)
    {
        if (obj is null)
        {
            return null;
        }

        foreach (string candidate in DefaultDiscriminatorPropertyCandidates)
        {
            foreach (KeyValuePair<string, JsonNode?> kvp in obj)
            {
                if (string.Equals(kvp.Key, candidate, StringComparison.OrdinalIgnoreCase)
                    && kvp.Value is JsonValue jv
                    && jv.TryGetValue(out string? strVal)
                    && !string.IsNullOrWhiteSpace(strVal))
                {
                    return kvp.Key;
                }
            }
        }

        foreach (KeyValuePair<string, JsonNode?> kvp in obj)
        {
            if (kvp.Key.EndsWith("Type", StringComparison.OrdinalIgnoreCase)
                && kvp.Value is JsonValue jv
                && jv.TryGetValue(out string? strVal)
                && !string.IsNullOrWhiteSpace(strVal))
            {
                return kvp.Key;
            }
        }

        return null;
    }

    private static string? TryReadTypeDiscriminatorFromSubtype(Type concreteType, string discriminatorPropName, ILogger? logger)
    {
        // 1. Check attributes on concreteType (e.g. [TypeName("Webhook")], [Discriminator("Webhook")]).
        foreach (CustomAttributeData attrData in concreteType.GetCustomAttributesData())
        {
            string name = attrData.AttributeType.Name;
            if (!name.Contains("TypeName", StringComparison.OrdinalIgnoreCase)
                && !name.Contains("Discriminator", StringComparison.OrdinalIgnoreCase)
                && !name.Contains("RuleAction", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            foreach (CustomAttributeTypedArgument arg in attrData.ConstructorArguments)
            {
                if (arg.Value is string s && !string.IsNullOrWhiteSpace(s))
                {
                    return s;
                }
            }
        }

        // 2. Check if the concrete type defines a string property matching discriminatorPropName with a default value.
        PropertyInfo? discProp = concreteType
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .FirstOrDefault(p => p.PropertyType == typeof(string)
                && string.Equals(ResolveJsonPropertyName(p), discriminatorPropName, StringComparison.OrdinalIgnoreCase));
        if (discProp is not null && discProp.CanRead && concreteType.GetConstructor(Type.EmptyTypes) is not null)
        {
            try
            {
                object? instance = Activator.CreateInstance(concreteType);
                if (instance is not null && discProp.GetValue(instance) is string val && !string.IsNullOrWhiteSpace(val))
                {
                    return val;
                }
            }
            catch (Exception ex)
            {
                // Non-fatal: fall through to name-derived discriminator.
                logger?.Debug("[PolymorphicDtoDiscovery] Could not instantiate '{TypeName}' to read default discriminator: {Message}", concreteType.Name, ex.Message);
            }
        }

        return null;
    }

    private static string? StripCommonBaseSuffix(string baseName, string derivedName)
    {
        if (string.IsNullOrWhiteSpace(baseName) || string.IsNullOrWhiteSpace(derivedName))
        {
            return null;
        }

        if (derivedName.EndsWith(baseName, StringComparison.Ordinal) && derivedName.Length > baseName.Length)
        {
            return derivedName[..^baseName.Length];
        }

        // Handle abstract base named "IRuleAction" vs derived "WebhookRuleAction".
        if (baseName.Length > 1 && baseName[0] == 'I' && char.IsUpper(baseName[1]))
        {
            string trimmedBase = baseName[1..];
            if (derivedName.EndsWith(trimmedBase, StringComparison.Ordinal) && derivedName.Length > trimmedBase.Length)
            {
                return derivedName[..^trimmedBase.Length];
            }
        }

        if (derivedName.EndsWith("Dto", StringComparison.Ordinal) && derivedName.Length > 3)
        {
            return derivedName[..^3];
        }

        return null;
    }

    private static bool HasPolymorphicConverterOrSubTypeAttribute(Type type)
    {
        foreach (CustomAttributeData attr in type.GetCustomAttributesData())
        {
            string name = attr.AttributeType.Name;
            if (name.Contains("Converter", StringComparison.OrdinalIgnoreCase)
                || name.Contains("SubType", StringComparison.OrdinalIgnoreCase)
                || name.Contains("Polymorphic", StringComparison.OrdinalIgnoreCase)
                || name.Contains("Inheritance", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasUriOrUrlProperty(Type type)
    {
        foreach (PropertyInfo p in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            Type unwrapped = Nullable.GetUnderlyingType(p.PropertyType) ?? p.PropertyType;
            if (unwrapped == typeof(Uri)
                || (unwrapped == typeof(string) && EndpointPayloadSynthesizer.LooksLikeUrlField(p.Name)))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasPathProperty(Type type)
    {
        foreach (PropertyInfo p in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            Type unwrapped = Nullable.GetUnderlyingType(p.PropertyType) ?? p.PropertyType;
            if (unwrapped == typeof(string) && LooksLikePathField(p.Name))
            {
                return true;
            }
        }

        return false;
    }

    private static bool LooksLikePathField(string name) =>
        PathFieldHints.Any(hint => name.Contains(hint, StringComparison.OrdinalIgnoreCase));

    private static string ResolveJsonPropertyName(PropertyInfo prop)
    {
        JsonPropertyNameAttribute? attr = prop.GetCustomAttribute<JsonPropertyNameAttribute>(inherit: true);
        if (!string.IsNullOrWhiteSpace(attr?.Name))
        {
            return attr.Name;
        }

        return JsonNamingPolicy.CamelCase.ConvertName(prop.Name);
    }

    private static string? GetAssemblyPrefix(string? assemblyName)
    {
        if (string.IsNullOrWhiteSpace(assemblyName))
        {
            return null;
        }

        int dot = assemblyName.IndexOf('.', StringComparison.Ordinal);
        return dot > 0 ? assemblyName[..dot] : assemblyName;
    }

    private static bool IsScalarOrIgnoredType(Type type) =>
        type.IsPrimitive
        || type.IsEnum
        || type == typeof(decimal)
        || type == typeof(Guid)
        || type == typeof(DateTime)
        || type == typeof(DateTimeOffset)
        || type == typeof(DateOnly)
        || type == typeof(TimeOnly)
        || type == typeof(TimeSpan)
        || type == typeof(byte[])
        || type == typeof(JsonNode)
        || type == typeof(JsonElement)
        || type == typeof(JsonDocument)
        || typeof(IFormFile).IsAssignableFrom(type)
        || typeof(IFormFileCollection).IsAssignableFrom(type);

    private static bool IsDictionaryType(Type type)
    {
        if (typeof(System.Collections.IDictionary).IsAssignableFrom(type))
        {
            return true;
        }

        return type.IsGenericType && type.GetGenericTypeDefinition() is var def &&
               (def == typeof(IDictionary<,>) || def == typeof(IReadOnlyDictionary<,>) || def == typeof(Dictionary<,>));
    }

    private static Type? ResolveEnumerableElementType(Type type)
    {
        if (type.IsArray)
        {
            return type.GetElementType();
        }

        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IEnumerable<>))
        {
            return type.GetGenericArguments()[0];
        }

        foreach (Type iface in type.GetInterfaces())
        {
            if (iface.IsGenericType && iface.GetGenericTypeDefinition() == typeof(IEnumerable<>))
            {
                return iface.GetGenericArguments()[0];
            }
        }

        return null;
    }

    private static JsonObject? TryParseJsonObject(string? json, ILogger? logger)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return JsonNode.Parse(json) as JsonObject;
        }
        catch (JsonException ex)
        {
            logger?.Debug("[PolymorphicDtoDiscovery] Could not parse baseline JSON object: {Message}", ex.Message);
            return null;
        }
    }

    private static JsonNode? TryGetPropertyCaseInsensitive(JsonObject? obj, string name) =>
        TryGetPropertyCaseInsensitive(obj, name, out _);

    private static JsonNode? TryGetPropertyCaseInsensitive(JsonObject? obj, string name, out string? actualKey)
    {
        actualKey = null;
        if (obj is null)
        {
            return null;
        }

        foreach (KeyValuePair<string, JsonNode?> kvp in obj)
        {
            if (string.Equals(kvp.Key, name, StringComparison.OrdinalIgnoreCase))
            {
                actualKey = kvp.Key;
                return kvp.Value;
            }
        }

        return null;
    }

    private static string FormatPath(IReadOnlyList<PathStep> steps) =>
        string.Join(".", steps.Select(static s => s.IsArrayElement ? $"{s.PropertyName}[0]" : s.PropertyName));

    private readonly record struct PathStep(string PropertyName, bool IsArrayElement);
}
