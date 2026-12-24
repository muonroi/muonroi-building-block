using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Runtime;

/// <summary>
/// Represents a single 1-at-a-time boundary or type-mismatch HTTP mutation synthesized for an API endpoint.
/// </summary>
public sealed class BoundaryMutationCase
{
    /// <summary>Gets or sets the target endpoint identifier (for example <c>POST /api/v1/orders</c>).</summary>
    public string EndpointId { get; set; } = string.Empty;

    /// <summary>Gets or sets the HTTP method used for the probe.</summary>
    public string HttpMethod { get; set; } = "GET";

    /// <summary>Gets or sets the concrete request path and query string.</summary>
    public string RequestPathAndQuery { get; set; } = "/";

    /// <summary>Gets or sets the classification of the boundary mutation (for example <c>AboveDbColumnMaxLength</c> or <c>NegativePagination</c>).</summary>
    public string MutationKind { get; set; } = string.Empty;

    /// <summary>Gets or sets the mutated DTO property path or query parameter name.</summary>
    public string TargetField { get; set; } = string.Empty;

    /// <summary>Gets or sets the parameter source (<c>Body</c>, <c>Query</c>, or <c>Route</c>).</summary>
    public string TargetSource { get; set; } = "Body";

    /// <summary>Gets or sets the serialized JSON request body, or <see langword="null"/> for bodyless requests.</summary>
    public string? JsonPayload { get; set; }

    /// <summary>Gets or sets a human-readable summary of the mutation.</summary>
    public string Description { get; set; } = string.Empty;
}

/// <summary>
/// Synthesizes valid baseline DTO payloads and 1-at-a-time boundary/type-mismatch mutations from
/// <see cref="MApiSecurityEndpointNode"/> constraints (FluentValidation, DataAnnotations, EF Core columns, and pagination parameters).
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation and SecurityAuditFailedException.")]
public sealed class FluentValidationBoundaryExtractor
{
    private static readonly Regex RouteTokenRegex = new(@"\{([^}]+)\}", RegexOptions.Compiled);

    /// <summary>
    /// Builds a valid baseline request path and query string (materializing route parameters and valid pagination /
    /// required query parameters) for <paramref name="endpoint"/>.
    /// </summary>
    internal string BuildBaselineRequestPathAndQuery(
        MApiSecurityEndpointNode endpoint,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? seededResourceIds = null,
        IReadOnlyDictionary<string, string>? seededEntityIds = null)
    {
        ArgumentNullException.ThrowIfNull(endpoint);

        string basePath = MaterializeRouteTemplate(
            endpoint.Transport.RouteTemplate,
            endpoint.Transport.Parameters,
            seededResourceIds,
            seededEntityIds);
        Dictionary<string, string> baselineQuery = BuildBaselineQueryParameters(endpoint.Transport.Parameters);
        return AppendQueryString(basePath, baselineQuery);
    }

    /// <summary>
    /// Builds a valid baseline JSON object satisfying all known field and database column constraints on <paramref name="endpoint"/>.
    /// </summary>
    /// <param name="endpoint">The target endpoint security node.</param>
    /// <returns>A populated <see cref="JsonObject"/>, or <see langword="null"/> if the endpoint accepts no JSON body.</returns>
    public JsonObject? BuildBaselinePayload(MApiSecurityEndpointNode endpoint)
    {
        ArgumentNullException.ThrowIfNull(endpoint);

        if (string.IsNullOrWhiteSpace(endpoint.Transport.RequestBodyTypeName))
        {
            return null;
        }

        HashSet<string> queryOnlyNames = endpoint.Transport.Parameters
            .Where(static p => string.Equals(p.Source, "Query", StringComparison.OrdinalIgnoreCase))
            .Select(static p => p.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        Dictionary<string, MDbColumnConstraintDescriptor> dbCols = endpoint.ValidationAndStorage.DbColumnConstraints
            .GroupBy(static c => c.PropertyName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(static g => g.Key, static g => g.First(), StringComparer.OrdinalIgnoreCase);

        JsonObject baseline = new();
        foreach (MFieldConstraintDescriptor field in endpoint.ValidationAndStorage.FieldConstraints)
        {
            if (queryOnlyNames.Contains(field.FieldPath))
            {
                continue;
            }

            dbCols.TryGetValue(ExtractLeafName(field.FieldPath), out MDbColumnConstraintDescriptor? dbCol);
            SetNestedJsonValue(baseline, field.FieldPath, CreateValidFieldValue(field, dbCol));
        }

        return baseline;
    }

    /// <summary>
    /// Extracts up to <paramref name="maxMutationsPerEndpoint"/> 1-at-a-time boundary and type-mismatch mutations
    /// for <paramref name="endpoint"/>.
    /// </summary>
    /// <param name="endpoint">The target endpoint security node.</param>
    /// <param name="maxMutationsPerEndpoint">Maximum mutations to emit for this endpoint.</param>
    /// <param name="includePairwiseAndQueryMutations">Whether to also generate 2-way pairwise multi-field combinations and non-pagination query/route mutations.</param>
    /// <returns>An ordered read-only list of <see cref="BoundaryMutationCase"/> probes.</returns>
    public IReadOnlyList<BoundaryMutationCase> ExtractMutations(
        MApiSecurityEndpointNode endpoint,
        int maxMutationsPerEndpoint = 30,
        bool includePairwiseAndQueryMutations = false)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxMutationsPerEndpoint, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxMutationsPerEndpoint, 10000);

        List<BoundaryMutationCase> mutations = [];
        string basePath = MaterializeRouteTemplate(endpoint.Transport.RouteTemplate, endpoint.Transport.Parameters);
        Dictionary<string, string> baselineQuery = BuildBaselineQueryParameters(endpoint.Transport.Parameters);
        JsonObject? baselineBody = BuildBaselinePayload(endpoint);
        string? baselineBodyJson = baselineBody?.ToJsonString();

        // 1a. Pagination query parameter boundary mutations (highest priority for pagination caps)
        foreach (MApiParameterDescriptor param in endpoint.Transport.Parameters)
        {
            if (!param.IsPaginationParameter)
            {
                continue;
            }

            (string RawValue, string Kind, string Label)[] paginationProbes =
            [
                ("0", "ZeroPagination", $"{param.Name}=0"),
                ("-1", "NegativePagination", $"{param.Name}=-1"),
                ("-5", "NegativePagination", $"{param.Name}=-5"),
                ("100000", "OverflowPagination", $"{param.Name}=100000"),
                (int.MaxValue.ToString(CultureInfo.InvariantCulture), "IntMaxPagination", $"{param.Name}={int.MaxValue}")
            ];

            foreach ((string val, string kind, string label) in paginationProbes)
            {
                if (mutations.Count >= maxMutationsPerEndpoint)
                {
                    return mutations;
                }

                Dictionary<string, string> mutatedQuery = new(baselineQuery, StringComparer.OrdinalIgnoreCase)
                {
                    [param.Name] = val
                };

                mutations.Add(new BoundaryMutationCase
                {
                    EndpointId = endpoint.EndpointId,
                    HttpMethod = endpoint.Transport.HttpMethod,
                    RequestPathAndQuery = AppendQueryString(basePath, mutatedQuery),
                    MutationKind = kind,
                    TargetField = param.Name,
                    TargetSource = "Query",
                    JsonPayload = baselineBodyJson,
                    Description = $"Query pagination boundary mutation '{label}'"
                });
            }
        }

        // 1b. Non-pagination query and route parameter mutations
        if (includePairwiseAndQueryMutations)
        {
            foreach (MApiParameterDescriptor param in endpoint.Transport.Parameters)
            {
                if (param.IsPaginationParameter)
                {
                    continue;
                }

                if (string.Equals(param.Source, "Query", StringComparison.OrdinalIgnoreCase))
                {
                    AppendNonPaginationQueryMutations(
                        endpoint,
                        basePath,
                        baselineQuery,
                        baselineBodyJson,
                        param,
                        maxMutationsPerEndpoint,
                        mutations);
                }
                else if (string.Equals(param.Source, "Route", StringComparison.OrdinalIgnoreCase))
                {
                    AppendRouteParameterMutations(
                        endpoint,
                        baselineQuery,
                        baselineBodyJson,
                        param,
                        maxMutationsPerEndpoint,
                        mutations);
                }

                if (mutations.Count >= maxMutationsPerEndpoint)
                {
                    return mutations;
                }
            }
        }

        if (baselineBody is null)
        {
            return mutations;
        }

        string defaultUrlWithQuery = AppendQueryString(basePath, baselineQuery);

        HashSet<string> queryOnlyNames = endpoint.Transport.Parameters
            .Where(static p => string.Equals(p.Source, "Query", StringComparison.OrdinalIgnoreCase))
            .Select(static p => p.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        Dictionary<string, MDbColumnConstraintDescriptor> dbCols = endpoint.ValidationAndStorage.DbColumnConstraints
            .GroupBy(static c => c.PropertyName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(static g => g.Key, static g => g.First(), StringComparer.OrdinalIgnoreCase);

        // 2. 1-at-a-time JSON body field mutations (FluentValidation/DataAnnotations + unvalidated DTO properties)
        List<MFieldConstraintDescriptor> effectiveFields = CollectEffectiveBodyFields(endpoint, queryOnlyNames);

        // 2a. 2-way Pairwise cross-field mutations (inverted ranges, discount > total, combined extremes)
        if (includePairwiseAndQueryMutations && effectiveFields.Count >= 2 && mutations.Count < maxMutationsPerEndpoint)
        {
            AppendPairwiseMultiFieldMutations(
                endpoint,
                defaultUrlWithQuery,
                baselineBody,
                effectiveFields,
                maxMutationsPerEndpoint,
                mutations);
        }

        foreach (MFieldConstraintDescriptor field in effectiveFields)
        {
            if (queryOnlyNames.Contains(field.FieldPath))
            {
                continue;
            }

            dbCols.TryGetValue(ExtractLeafName(field.FieldPath), out MDbColumnConstraintDescriptor? dbCol);
            AppendFieldMutations(
                endpoint,
                defaultUrlWithQuery,
                baselineBody,
                field,
                dbCol,
                maxMutationsPerEndpoint,
                mutations);

            if (mutations.Count >= maxMutationsPerEndpoint)
            {
                break;
            }
        }

        return mutations;
    }

    private static void AppendNonPaginationQueryMutations(
        MApiSecurityEndpointNode endpoint,
        string basePath,
        Dictionary<string, string> baselineQuery,
        string? baselineBodyJson,
        MApiParameterDescriptor param,
        int maxMutations,
        List<BoundaryMutationCase> sink)
    {
        (string Value, string Kind)[] probes;
        if (IsNumericType(param.TypeName))
        {
            probes =
            [
                ("-1", "NegativeQueryNumber"),
                ("0", "ZeroQueryNumber"),
                (int.MaxValue.ToString(CultureInfo.InvariantCulture), "IntMaxQueryNumber"),
                ("not-a-number", "TypeMismatchQueryNumber")
            ];
        }
        else if (IsGuidType(param.TypeName))
        {
            probes =
            [
                ("not-a-guid", "MalformedGuidQuery"),
                (Guid.Empty.ToString(), "EmptyGuidQuery")
            ];
        }
        else if (IsDateTimeType(param.TypeName))
        {
            probes =
            [
                ("not-a-date", "MalformedDateQuery"),
                ("0001-01-01T00:00:00Z", "MinDateQuery")
            ];
        }
        else
        {
            probes =
            [
                (string.Empty, "EmptyQueryString"),
                // Omit embedded NUL (\0) from SQL-injection boundary probes because Microsoft.Data.Sqlite's
                // sqlite3_prepare_v2 loop hangs indefinitely when CommandText contains an interior NUL byte.
                ("' OR 1=1; -- \" \\ \r\n", "SpecialCharsQueryInjection"),
                ("<script>alert(1)</script>../../etc/passwd", "XssAndTraversalQuery")
            ];
        }

        foreach ((string val, string kind) in probes)
        {
            if (sink.Count >= maxMutations)
            {
                return;
            }

            Dictionary<string, string> mutated = new(baselineQuery, StringComparer.OrdinalIgnoreCase)
            {
                [param.Name] = val
            };

            sink.Add(new BoundaryMutationCase
            {
                EndpointId = endpoint.EndpointId,
                HttpMethod = endpoint.Transport.HttpMethod,
                RequestPathAndQuery = AppendQueryString(basePath, mutated),
                MutationKind = kind,
                TargetField = param.Name,
                TargetSource = "Query",
                JsonPayload = baselineBodyJson,
                Description = $"Non-pagination query mutation '{param.Name}' ({kind})"
            });
        }
    }

    private static void AppendRouteParameterMutations(
        MApiSecurityEndpointNode endpoint,
        Dictionary<string, string> baselineQuery,
        string? baselineBodyJson,
        MApiParameterDescriptor param,
        int maxMutations,
        List<BoundaryMutationCase> sink)
    {
        string rawTemplate = endpoint.Transport.RouteTemplate ?? "/";
        if (!rawTemplate.Contains($"{{{param.Name}", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        (string Value, string Kind)[] probes = IsNumericType(param.TypeName)
            ? [("-1", "NegativeRouteId"), ("0", "ZeroRouteId"), (int.MaxValue.ToString(CultureInfo.InvariantCulture), "IntMaxRouteId")]
            : IsGuidType(param.TypeName)
                ? [("not-a-guid", "MalformedRouteGuid"), (Guid.Empty.ToString(), "EmptyRouteGuid")]
                : [("' OR 1=1--", "SpecialCharsRouteInjection"), ("..%2F..%2Fetc%2Fpasswd", "PathTraversalRoute")];

        foreach ((string val, string kind) in probes)
        {
            if (sink.Count >= maxMutations)
            {
                return;
            }

            string mutatedRoute = RouteTokenRegex.Replace(rawTemplate, match =>
            {
                string raw = match.Groups[1].Value;
                int sepIdx = raw.IndexOfAny([':', '?', '=']);
                string tokenName = (sepIdx >= 0 ? raw[..sepIdx] : raw).TrimStart('*');
                if (string.Equals(tokenName, param.Name, StringComparison.OrdinalIgnoreCase))
                {
                    return Uri.EscapeDataString(val);
                }

                return "1";
            });

            if (!mutatedRoute.StartsWith('/'))
            {
                mutatedRoute = "/" + mutatedRoute;
            }

            sink.Add(new BoundaryMutationCase
            {
                EndpointId = endpoint.EndpointId,
                HttpMethod = endpoint.Transport.HttpMethod,
                RequestPathAndQuery = AppendQueryString(mutatedRoute, baselineQuery),
                MutationKind = kind,
                TargetField = param.Name,
                TargetSource = "Route",
                JsonPayload = baselineBodyJson,
                Description = $"Route parameter mutation '{param.Name}' ({kind})"
            });
        }
    }

    private static void AppendPairwiseMultiFieldMutations(
        MApiSecurityEndpointNode endpoint,
        string requestUrl,
        JsonObject baselineBody,
        List<MFieldConstraintDescriptor> fields,
        int maxMutations,
        List<BoundaryMutationCase> sink)
    {
        int pairwiseCap = Math.Min(4, Math.Max(1, maxMutations - sink.Count));
        int added = 0;

        void TryAddPair(string kind, string fieldA, string fieldB, Action<JsonObject> mutator, string desc)
        {
            if (added >= pairwiseCap || sink.Count >= maxMutations)
            {
                return;
            }

            JsonObject clone = CloneJsonObject(baselineBody);
            mutator(clone);
            sink.Add(new BoundaryMutationCase
            {
                EndpointId = endpoint.EndpointId,
                HttpMethod = endpoint.Transport.HttpMethod,
                RequestPathAndQuery = requestUrl,
                MutationKind = kind,
                TargetField = $"{fieldA}+{fieldB}",
                TargetSource = "Body",
                JsonPayload = clone.ToJsonString(),
                Description = desc
            });
            added++;
        }

        // 1. Detect inverted DateTime pairs (From*/Start* > To*/End*)
        List<MFieldConstraintDescriptor> dateFields = fields.Where(static f => IsDateTimeType(f.TypeName)).ToList();
        MFieldConstraintDescriptor? startDate = dateFields.FirstOrDefault(static f =>
            f.FieldPath.Contains("From", StringComparison.OrdinalIgnoreCase)
            || f.FieldPath.Contains("Start", StringComparison.OrdinalIgnoreCase));
        MFieldConstraintDescriptor? endDate = dateFields.FirstOrDefault(static f =>
            f.FieldPath.Contains("To", StringComparison.OrdinalIgnoreCase)
            || f.FieldPath.Contains("End", StringComparison.OrdinalIgnoreCase));
        if (startDate is not null && endDate is not null && !ReferenceEquals(startDate, endDate))
        {
            TryAddPair(
                "PairwiseInvertedDateRange",
                startDate.FieldPath,
                endDate.FieldPath,
                obj =>
                {
                    SetNestedJsonValue(obj, startDate.FieldPath, JsonValue.Create("2030-12-31T00:00:00Z"));
                    SetNestedJsonValue(obj, endDate.FieldPath, JsonValue.Create("2020-01-01T00:00:00Z"));
                },
                $"Pairwise inverted date range: '{startDate.FieldPath}' > '{endDate.FieldPath}'");
        }

        // 2. Detect inverted numeric pairs (Min* > Max* or Discount > Amount/Total/Price)
        List<MFieldConstraintDescriptor> numericFields = fields.Where(static f => IsNumericType(f.TypeName)).ToList();
        if (numericFields.Count >= 2)
        {
            MFieldConstraintDescriptor? minField = numericFields.FirstOrDefault(static f =>
                f.FieldPath.Contains("Min", StringComparison.OrdinalIgnoreCase)
                || f.FieldPath.Contains("Discount", StringComparison.OrdinalIgnoreCase)
                || f.FieldPath.Contains("From", StringComparison.OrdinalIgnoreCase));
            MFieldConstraintDescriptor? maxField = numericFields.FirstOrDefault(f =>
                !ReferenceEquals(f, minField)
                && (f.FieldPath.Contains("Max", StringComparison.OrdinalIgnoreCase)
                    || f.FieldPath.Contains("Total", StringComparison.OrdinalIgnoreCase)
                    || f.FieldPath.Contains("Amount", StringComparison.OrdinalIgnoreCase)
                    || f.FieldPath.Contains("Price", StringComparison.OrdinalIgnoreCase)
                    || f.FieldPath.Contains("To", StringComparison.OrdinalIgnoreCase)));

            if (minField is not null && maxField is not null)
            {
                TryAddPair(
                    "PairwiseInvertedNumericRange",
                    minField.FieldPath,
                    maxField.FieldPath,
                    obj =>
                    {
                        SetNestedJsonValue(obj, minField.FieldPath, CreateNumericJsonNode(999999m, IsIntegralNumericType(minField.TypeName)));
                        SetNestedJsonValue(obj, maxField.FieldPath, CreateNumericJsonNode(1m, IsIntegralNumericType(maxField.TypeName)));
                    },
                    $"Pairwise inverted numeric range: '{minField.FieldPath}' (999999) > '{maxField.FieldPath}' (1)");
            }
            else
            {
                MFieldConstraintDescriptor n1 = numericFields[0];
                MFieldConstraintDescriptor n2 = numericFields[1];
                TryAddPair(
                    "PairwiseNumericExtremeCombo",
                    n1.FieldPath,
                    n2.FieldPath,
                    obj =>
                    {
                        SetNestedJsonValue(obj, n1.FieldPath, CreateNumericJsonNode(-1m, IsIntegralNumericType(n1.TypeName)));
                        SetNestedJsonValue(obj, n2.FieldPath, CreateNumericJsonNode(int.MaxValue, IsIntegralNumericType(n2.TypeName)));
                    },
                    $"Pairwise numeric extremes: '{n1.FieldPath}'=-1 and '{n2.FieldPath}'={int.MaxValue}");
            }
        }

        // 3. Cross-field string + numeric extreme combo (validates interaction between string and numeric gates)
        MFieldConstraintDescriptor? firstString = fields.FirstOrDefault(static f => IsStringType(f.TypeName));
        MFieldConstraintDescriptor? firstNumeric = numericFields.FirstOrDefault();
        if (firstString is not null && firstNumeric is not null)
        {
            TryAddPair(
                "PairwiseStringAndNumericExtreme",
                firstString.FieldPath,
                firstNumeric.FieldPath,
                obj =>
                {
                    SetNestedJsonValue(obj, firstString.FieldPath, JsonValue.Create("' OR 1=1; -- \0"));
                    SetNestedJsonValue(obj, firstNumeric.FieldPath, CreateNumericJsonNode(int.MaxValue, IsIntegralNumericType(firstNumeric.TypeName)));
                },
                $"Pairwise string injection + numeric max: '{firstString.FieldPath}' + '{firstNumeric.FieldPath}'");
        }
    }

    private static bool IsDateTimeType(string? typeName)
        => !string.IsNullOrWhiteSpace(typeName)
            && typeName.Contains("DateTime", StringComparison.OrdinalIgnoreCase);

    private static List<MFieldConstraintDescriptor> CollectEffectiveBodyFields(
        MApiSecurityEndpointNode endpoint,
        HashSet<string> queryOnlyNames)
    {
        List<MFieldConstraintDescriptor> fields = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);

        foreach (MFieldConstraintDescriptor existing in endpoint.ValidationAndStorage.FieldConstraints)
        {
            if (!queryOnlyNames.Contains(existing.FieldPath) && seen.Add(existing.FieldPath))
            {
                fields.Add(existing);
            }
        }

        // Reflect public writable DTO properties that lack FluentValidation/DataAnnotations rules so
        // single-API null, empty, special-character, injection, and numeric-boundary mutations still cover them.
        if (!string.IsNullOrWhiteSpace(endpoint.Transport.RequestBodyTypeName))
        {
            Type? bodyType = IlBranchSeedExtractor.ResolveTypeByFullName(endpoint.Transport.RequestBodyTypeName);
            if (bodyType is not null)
            {
                foreach (PropertyInfo prop in bodyType.GetProperties(BindingFlags.Public | BindingFlags.Instance))
                {
                    if (!prop.CanWrite || prop.GetIndexParameters().Length > 0)
                    {
                        continue;
                    }

                    if (queryOnlyNames.Contains(prop.Name) || !seen.Add(prop.Name))
                    {
                        continue;
                    }

                    Type unwrapped = Nullable.GetUnderlyingType(prop.PropertyType) ?? prop.PropertyType;
                    if (unwrapped == typeof(string)
                        || unwrapped == typeof(Guid)
                        || unwrapped == typeof(int)
                        || unwrapped == typeof(long)
                        || unwrapped == typeof(short)
                        || unwrapped == typeof(decimal)
                        || unwrapped == typeof(double)
                        || unwrapped == typeof(float))
                    {
                        fields.Add(new MFieldConstraintDescriptor
                        {
                            FieldPath = prop.Name,
                            TypeName = unwrapped.FullName ?? unwrapped.Name
                        });
                    }
                }
            }
        }

        return fields;
    }

    private static void AppendFieldMutations(
        MApiSecurityEndpointNode endpoint,
        string requestUrl,
        JsonObject baselineBody,
        MFieldConstraintDescriptor field,
        MDbColumnConstraintDescriptor? dbCol,
        int maxMutations,
        List<BoundaryMutationCase> sink)
    {
        bool isString = IsStringType(field.TypeName);
        bool isNumeric = IsNumericType(field.TypeName);
        bool isGuid = IsGuidType(field.TypeName);
        bool dbRequiresNonNull = dbCol is { IsNullable: false, IsPrimaryKey: false };

        void AddBodyMutation(string kind, Action<JsonObject> mutator, string description)
        {
            if (sink.Count >= maxMutations)
            {
                return;
            }

            JsonObject clone = CloneJsonObject(baselineBody);
            mutator(clone);
            sink.Add(new BoundaryMutationCase
            {
                EndpointId = endpoint.EndpointId,
                HttpMethod = endpoint.Transport.HttpMethod,
                RequestPathAndQuery = requestUrl,
                MutationKind = kind,
                TargetField = field.FieldPath,
                TargetSource = "Body",
                JsonPayload = clone.ToJsonString(),
                Description = description
            });
        }

        if (field.IsNotNull || field.IsNotEmpty || dbRequiresNonNull)
        {
            AddBodyMutation(
                "NullRequiredField",
                obj => SetNestedJsonValue(obj, field.FieldPath, null),
                $"Set '{field.FieldPath}' to null");

            AddBodyMutation(
                "OmittedRequiredField",
                obj => RemoveNestedJsonProperty(obj, field.FieldPath),
                $"Omit '{field.FieldPath}' from JSON payload");
        }
        else if (isString)
        {
            AddBodyMutation(
                "NullInput",
                obj => SetNestedJsonValue(obj, field.FieldPath, null),
                $"Set unvalidated '{field.FieldPath}' to null");
        }

        if (isString)
        {
            if (field.IsNotEmpty || dbRequiresNonNull)
            {
                AddBodyMutation(
                    "EmptyString",
                    obj => SetNestedJsonValue(obj, field.FieldPath, JsonValue.Create(string.Empty)),
                    $"Set '{field.FieldPath}' to empty string");

                AddBodyMutation(
                    "WhitespaceString",
                    obj => SetNestedJsonValue(obj, field.FieldPath, JsonValue.Create("   ")),
                    $"Set '{field.FieldPath}' to whitespace-only string");
            }
            else
            {
                AddBodyMutation(
                    "EmptyString",
                    obj => SetNestedJsonValue(obj, field.FieldPath, JsonValue.Create(string.Empty)),
                    $"Set unvalidated '{field.FieldPath}' to empty string");
            }

            AddBodyMutation(
                "SpecialCharsAndSqlInjection",
                obj => SetNestedJsonValue(obj, field.FieldPath, JsonValue.Create("' OR 1=1; -- \" \\ \0\r\n")),
                $"Inject SQL/control special characters into '{field.FieldPath}'");

            AddBodyMutation(
                "SpecialCharsXssAndPathTraversal",
                obj => SetNestedJsonValue(obj, field.FieldPath, JsonValue.Create("<script>alert(1)</script>\u202E../../etc/passwd")),
                $"Inject XSS, Unicode BiDi, and path-traversal characters into '{field.FieldPath}'");

            if (field.MinLength is > 0)
            {
                int belowLen = field.MinLength.Value - 1;
                string belowSample = new('a', belowLen);
                AddBodyMutation(
                    "BelowMinLength",
                    obj => SetNestedJsonValue(obj, field.FieldPath, JsonValue.Create(belowSample)),
                    $"Set '{field.FieldPath}' length to {belowLen} (MinLength={field.MinLength.Value})");
            }

            int? dtoOverLen = field.MaxLength is > 0 ? Math.Min(field.MaxLength.Value + 1, 65536) : null;
            if (dtoOverLen.HasValue)
            {
                string overDtoSample = new('a', dtoOverLen.Value);
                AddBodyMutation(
                    "AboveMaxLength",
                    obj => SetNestedJsonValue(obj, field.FieldPath, JsonValue.Create(overDtoSample)),
                    $"Set '{field.FieldPath}' length to {dtoOverLen.Value} (DTO MaxLength={field.MaxLength})");
            }

            if (dbCol?.MaxLength is > 0)
            {
                int dbOverLen = Math.Min(dbCol.MaxLength.Value + 1, 65536);
                if (dbOverLen != dtoOverLen)
                {
                    string overDbSample = new('x', dbOverLen);
                    AddBodyMutation(
                        "AboveDbColumnMaxLength",
                        obj => SetNestedJsonValue(obj, field.FieldPath, JsonValue.Create(overDbSample)),
                        $"Set '{field.FieldPath}' length to {dbOverLen} (DB Column MaxLength={dbCol.MaxLength.Value})");
                }
            }
        }

        if (isNumeric)
        {
            bool integral = IsIntegralNumericType(field.TypeName);

            if (field.GreaterThan.HasValue)
            {
                decimal exactBoundary = field.GreaterThan.Value;
                AddBodyMutation(
                    "ExactExclusiveLowerBound",
                    obj => SetNestedJsonValue(obj, field.FieldPath, CreateNumericJsonNode(exactBoundary, integral)),
                    $"Set '{field.FieldPath}' to exclusive GreaterThan boundary ({exactBoundary})");
            }

            if (field.GreaterThanOrEqual.HasValue)
            {
                decimal belowInclusive = field.GreaterThanOrEqual.Value - 1m;
                AddBodyMutation(
                    "BelowInclusiveLowerBound",
                    obj => SetNestedJsonValue(obj, field.FieldPath, CreateNumericJsonNode(belowInclusive, integral)),
                    $"Set '{field.FieldPath}' below GreaterThanOrEqual ({belowInclusive})");
            }

            if (field.LessThan.HasValue)
            {
                decimal exactUpper = field.LessThan.Value;
                AddBodyMutation(
                    "ExactExclusiveUpperBound",
                    obj => SetNestedJsonValue(obj, field.FieldPath, CreateNumericJsonNode(exactUpper, integral)),
                    $"Set '{field.FieldPath}' to exclusive LessThan boundary ({exactUpper})");
            }

            if (field.LessThanOrEqual.HasValue)
            {
                decimal aboveInclusive = field.LessThanOrEqual.Value + 1m;
                AddBodyMutation(
                    "AboveInclusiveUpperBound",
                    obj => SetNestedJsonValue(obj, field.FieldPath, CreateNumericJsonNode(aboveInclusive, integral)),
                    $"Set '{field.FieldPath}' above LessThanOrEqual ({aboveInclusive})");
            }

            AddBodyMutation(
                "NegativeNumber",
                obj => SetNestedJsonValue(obj, field.FieldPath, CreateNumericJsonNode(-1m, integral)),
                $"Set numeric '{field.FieldPath}' to -1");

            AddBodyMutation(
                "ZeroNumber",
                obj => SetNestedJsonValue(obj, field.FieldPath, CreateNumericJsonNode(0m, integral)),
                $"Set numeric '{field.FieldPath}' to 0");

            AddBodyMutation(
                "IntMaxBoundary",
                obj => SetNestedJsonValue(obj, field.FieldPath, CreateNumericJsonNode(int.MaxValue, integral)),
                $"Set numeric '{field.FieldPath}' to int.MaxValue ({int.MaxValue})");

            AddBodyMutation(
                "TypeMismatchNumber",
                obj => SetNestedJsonValue(obj, field.FieldPath, JsonValue.Create("not-a-number")),
                $"Set numeric '{field.FieldPath}' to string token 'not-a-number'");
        }

        if (isGuid)
        {
            AddBodyMutation(
                "TypeMismatchGuid",
                obj => SetNestedJsonValue(obj, field.FieldPath, JsonValue.Create("not-a-guid")),
                $"Set Guid '{field.FieldPath}' to malformed string 'not-a-guid'");
        }
    }

    private static string MaterializeRouteTemplate(
        string routeTemplate,
        IReadOnlyList<MApiParameterDescriptor> parameters,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? seededResourceIds = null,
        IReadOnlyDictionary<string, string>? seededEntityIds = null)
    {
        Dictionary<string, MApiParameterDescriptor> routeParams = parameters
            .Where(static p => string.Equals(p.Source, "Route", StringComparison.OrdinalIgnoreCase))
            .GroupBy(static p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(static g => g.Key, static g => g.First(), StringComparer.OrdinalIgnoreCase);

        return RouteTokenRegex.Replace(routeTemplate, match =>
        {
            string inner = match.Groups[1].Value;
            string[] segments = inner.Split(':', 2);
            string rawName = segments[0].TrimStart('*').TrimEnd('?');
            string constraint = segments.Length > 1 ? segments[1] : string.Empty;

            if (string.Equals(constraint, "apiVersion", StringComparison.OrdinalIgnoreCase)
                || string.Equals(rawName, "version", StringComparison.OrdinalIgnoreCase))
            {
                return "1";
            }

            routeParams.TryGetValue(rawName, out MApiParameterDescriptor? desc);
            string typeName = desc?.TypeName ?? string.Empty;

            if (constraint.Contains("int", StringComparison.OrdinalIgnoreCase)
                || constraint.Contains("long", StringComparison.OrdinalIgnoreCase)
                || IsNumericType(typeName))
            {
                string? seededNumeric = TryResolveSeededRouteValue(rawName, routeTemplate, seededResourceIds, seededEntityIds, requireGuid: false);
                if (!string.IsNullOrWhiteSpace(seededNumeric) && long.TryParse(seededNumeric, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
                {
                    return seededNumeric;
                }

                return "1";
            }

            bool isGuidLike = constraint.Contains("guid", StringComparison.OrdinalIgnoreCase)
                || IsGuidType(typeName)
                || IsGuidLikeRouteParameterName(rawName);

            if (isGuidLike)
            {
                string? seededGuid = TryResolveSeededRouteValue(rawName, routeTemplate, seededResourceIds, seededEntityIds, requireGuid: true);
                if (!string.IsNullOrWhiteSpace(seededGuid))
                {
                    return seededGuid;
                }

                return "11111111-1111-1111-1111-111111111111";
            }

            string? seededAny = TryResolveSeededRouteValue(rawName, routeTemplate, seededResourceIds, seededEntityIds, requireGuid: false);
            if (!string.IsNullOrWhiteSpace(seededAny))
            {
                return Uri.EscapeDataString(seededAny);
            }

            return "sample-id";
        });
    }

    internal static bool IsGuidLikeRouteParameterName(string? paramName)
    {
        if (string.IsNullOrWhiteSpace(paramName))
        {
            return false;
        }

        string trimmed = paramName.Trim();
        return string.Equals(trimmed, "id", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "guid", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "uuid", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "identifier", StringComparison.OrdinalIgnoreCase)
            || trimmed.EndsWith("Id", StringComparison.OrdinalIgnoreCase)
            || trimmed.EndsWith("_id", StringComparison.OrdinalIgnoreCase)
            || trimmed.EndsWith("Guid", StringComparison.OrdinalIgnoreCase)
            || trimmed.EndsWith("Uuid", StringComparison.OrdinalIgnoreCase)
            || trimmed.EndsWith("Identifier", StringComparison.OrdinalIgnoreCase);
    }

    private static string? TryResolveSeededRouteValue(
        string paramName,
        string routeTemplate,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? seededResourceIds,
        IReadOnlyDictionary<string, string>? seededEntityIds,
        bool requireGuid)
    {
        bool IsAcceptable(string? candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate))
            {
                return false;
            }

            return !requireGuid || Guid.TryParse(candidate.Trim(), out _);
        }

        if (seededEntityIds is not null)
        {
            if (seededEntityIds.TryGetValue(paramName, out string? direct) && IsAcceptable(direct))
            {
                return direct.Trim();
            }

            if (seededEntityIds.TryGetValue(routeTemplate, out string? byRoute) && IsAcceptable(byRoute))
            {
                return byRoute.Trim();
            }
        }

        if (seededResourceIds is not null)
        {
            if (seededResourceIds.TryGetValue(paramName, out IReadOnlyList<string>? directList))
            {
                string? hit = directList.FirstOrDefault(IsAcceptable);
                if (!string.IsNullOrWhiteSpace(hit))
                {
                    return hit.Trim();
                }
            }

            string stem = paramName;
            foreach (string suffix in new[] { "Identifier", "Guid", "Uuid", "Id", "_id" })
            {
                if (stem.Length > suffix.Length && stem.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                {
                    stem = stem[..^suffix.Length];
                    break;
                }
            }

            foreach ((string key, IReadOnlyList<string> values) in seededResourceIds)
            {
                if (string.Equals(key, stem, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(ResourceFlowGraphBuilder.SingularizeResourceName(key), stem, StringComparison.OrdinalIgnoreCase))
                {
                    string? hit = values.FirstOrDefault(IsAcceptable);
                    if (!string.IsNullOrWhiteSpace(hit))
                    {
                        return hit.Trim();
                    }
                }
            }
        }

        return null;
    }

    private static Dictionary<string, string> BuildBaselineQueryParameters(
        IReadOnlyList<MApiParameterDescriptor> parameters)
    {
        Dictionary<string, string> query = new(StringComparer.OrdinalIgnoreCase);
        foreach (MApiParameterDescriptor param in parameters)
        {
            if (!string.Equals(param.Source, "Query", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (param.IsPaginationParameter)
            {
                query[param.Name] = param.Name.Contains("size", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(param.Name, "limit", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(param.Name, "take", StringComparison.OrdinalIgnoreCase)
                        ? "10"
                        : "1";
            }
            else if (!param.IsOptional)
            {
                query[param.Name] = SynthesizeScalarQueryValue(param.TypeName);
            }
        }

        return query;
    }

    private static string SynthesizeScalarQueryValue(string typeName)
    {
        if (IsGuidType(typeName))
        {
            return "11111111-1111-1111-1111-111111111111";
        }

        if (IsNumericType(typeName))
        {
            return "1";
        }

        if (string.Equals(typeName, typeof(bool).FullName, StringComparison.Ordinal))
        {
            return "true";
        }

        return "sample";
    }

    private static string AppendQueryString(string basePath, Dictionary<string, string> query)
    {
        if (query.Count == 0)
        {
            return basePath;
        }

        string qs = string.Join(
            "&",
            query.Select(static kvp => $"{Uri.EscapeDataString(kvp.Key)}={Uri.EscapeDataString(kvp.Value)}"));
        return basePath.Contains('?', StringComparison.Ordinal) ? $"{basePath}&{qs}" : $"{basePath}?{qs}";
    }

    private static JsonNode? CreateValidFieldValue(
        MFieldConstraintDescriptor field,
        MDbColumnConstraintDescriptor? dbCol)
    {
        if (IsStringType(field.TypeName))
        {
            return JsonValue.Create(SynthesizeValidString(field, dbCol));
        }

        if (IsNumericType(field.TypeName))
        {
            decimal val = SynthesizeValidDecimal(field);
            return CreateNumericJsonNode(val, IsIntegralNumericType(field.TypeName));
        }

        if (IsGuidType(field.TypeName))
        {
            return JsonValue.Create("22222222-2222-2222-2222-222222222222");
        }

        if (string.Equals(field.TypeName, typeof(bool).FullName, StringComparison.Ordinal))
        {
            return JsonValue.Create(true);
        }

        if (string.Equals(field.TypeName, typeof(DateTime).FullName, StringComparison.Ordinal)
            || string.Equals(field.TypeName, typeof(DateTimeOffset).FullName, StringComparison.Ordinal))
        {
            return JsonValue.Create("2026-01-15T10:30:00Z");
        }

        if (string.Equals(field.TypeName, typeof(DateOnly).FullName, StringComparison.Ordinal))
        {
            return JsonValue.Create("2026-01-15");
        }

        if (string.Equals(field.TypeName, typeof(TimeOnly).FullName, StringComparison.Ordinal))
        {
            return JsonValue.Create("10:30:00");
        }

        if (string.Equals(field.TypeName, typeof(Uri).FullName, StringComparison.Ordinal))
        {
            return JsonValue.Create("https://example.invalid/resource");
        }

        if (field.TypeName.EndsWith("[]", StringComparison.Ordinal)
            || field.TypeName.Contains("System.Collections.Generic.", StringComparison.Ordinal))
        {
            return new JsonArray();
        }

        return new JsonObject();
    }

    private static string SynthesizeValidString(
        MFieldConstraintDescriptor field,
        MDbColumnConstraintDescriptor? dbCol)
    {
        int minLen = Math.Max(field.MinLength ?? 1, 1);
        int effectiveMax = int.MaxValue;
        if (field.MaxLength is > 0)
        {
            effectiveMax = Math.Min(effectiveMax, field.MaxLength.Value);
        }

        if (dbCol?.MaxLength is > 0)
        {
            effectiveMax = Math.Min(effectiveMax, dbCol.MaxLength.Value);
        }

        if (effectiveMax < minLen)
        {
            effectiveMax = minLen;
        }

        if (field.IsEmail)
        {
            const string baseEmail = "user@example.com";
            if (baseEmail.Length >= minLen && baseEmail.Length <= effectiveMax)
            {
                return baseEmail;
            }

            if (effectiveMax >= 6)
            {
                int pad = Math.Max(1, Math.Min(minLen, effectiveMax) - "@a.co".Length);
                return new string('u', pad) + "@a.co";
            }
        }

        if (!string.IsNullOrWhiteSpace(field.RegexPattern))
        {
            if (string.Equals(field.RegexPattern, @"^\d+$", StringComparison.Ordinal))
            {
                int len = Math.Clamp(6, minLen, effectiveMax);
                return new string('1', len);
            }

            if (string.Equals(field.RegexPattern, @"^[A-Z]+$", StringComparison.Ordinal))
            {
                int len = Math.Clamp(4, minLen, effectiveMax);
                return new string('A', len);
            }
        }

        int targetLen = Math.Clamp(8, minLen, effectiveMax);
        const string seed = "ValidSampleValue";
        if (targetLen <= seed.Length)
        {
            return seed[..targetLen];
        }

        return seed + new string('a', targetLen - seed.Length);
    }

    private static decimal SynthesizeValidDecimal(MFieldConstraintDescriptor field)
    {
        decimal lower = 1m;
        if (field.GreaterThan.HasValue)
        {
            lower = Math.Max(lower, field.GreaterThan.Value + 1m);
        }

        if (field.GreaterThanOrEqual.HasValue)
        {
            lower = Math.Max(lower, field.GreaterThanOrEqual.Value);
        }

        if (field.LessThan.HasValue && lower >= field.LessThan.Value)
        {
            lower = field.LessThan.Value - 1m;
        }

        if (field.LessThanOrEqual.HasValue && lower > field.LessThanOrEqual.Value)
        {
            lower = field.LessThanOrEqual.Value;
        }

        return lower;
    }

    private static JsonNode CreateNumericJsonNode(decimal value, bool integral)
    {
        if (integral)
        {
            long clamped = value switch
            {
                > long.MaxValue => long.MaxValue,
                < long.MinValue => long.MinValue,
                _ => (long)Math.Truncate(value)
            };
            return JsonValue.Create(clamped);
        }

        return JsonValue.Create(value);
    }

    private static JsonObject CloneJsonObject(JsonObject source)
    {
        JsonNode? parsed = JsonNode.Parse(source.ToJsonString());
        return parsed as JsonObject ?? new JsonObject();
    }

    private static void SetNestedJsonValue(JsonObject root, string fieldPath, JsonNode? value)
    {
        string[] parts = fieldPath.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
        {
            return;
        }

        JsonObject current = root;
        for (int i = 0; i < parts.Length - 1; i++)
        {
            string segment = ToCamelCase(parts[i]);
            if (current[segment] is not JsonObject childObj)
            {
                childObj = new JsonObject();
                current[segment] = childObj;
            }

            current = childObj;
        }

        string leaf = ToCamelCase(parts[^1]);
        current[leaf] = value;
    }

    private static void RemoveNestedJsonProperty(JsonObject root, string fieldPath)
    {
        string[] parts = fieldPath.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
        {
            return;
        }

        JsonObject current = root;
        for (int i = 0; i < parts.Length - 1; i++)
        {
            string segment = ToCamelCase(parts[i]);
            if (current[segment] is not JsonObject childObj)
            {
                return;
            }

            current = childObj;
        }

        current.Remove(ToCamelCase(parts[^1]));
    }

    private static string ToCamelCase(string name)
    {
        if (string.IsNullOrEmpty(name) || char.IsLower(name[0]))
        {
            return name;
        }

        return char.ToLowerInvariant(name[0]) + name[1..];
    }

    private static string ExtractLeafName(string path)
    {
        int dot = path.LastIndexOf('.');
        return dot >= 0 ? path[(dot + 1)..] : path;
    }

    private static bool IsStringType(string typeName)
        => string.Equals(typeName, typeof(string).FullName, StringComparison.Ordinal)
           || string.Equals(typeName, "String", StringComparison.OrdinalIgnoreCase);

    private static bool IsGuidType(string typeName)
        => string.Equals(typeName, typeof(Guid).FullName, StringComparison.Ordinal)
           || string.Equals(typeName, "Guid", StringComparison.OrdinalIgnoreCase);

    private static bool IsNumericType(string typeName)
        => IsIntegralNumericType(typeName)
           || string.Equals(typeName, typeof(decimal).FullName, StringComparison.Ordinal)
           || string.Equals(typeName, typeof(double).FullName, StringComparison.Ordinal)
           || string.Equals(typeName, typeof(float).FullName, StringComparison.Ordinal);

    private static bool IsIntegralNumericType(string typeName)
        => string.Equals(typeName, typeof(int).FullName, StringComparison.Ordinal)
           || string.Equals(typeName, typeof(long).FullName, StringComparison.Ordinal)
           || string.Equals(typeName, typeof(short).FullName, StringComparison.Ordinal)
           || string.Equals(typeName, typeof(byte).FullName, StringComparison.Ordinal)
           || string.Equals(typeName, typeof(uint).FullName, StringComparison.Ordinal)
           || string.Equals(typeName, typeof(ulong).FullName, StringComparison.Ordinal);
}
