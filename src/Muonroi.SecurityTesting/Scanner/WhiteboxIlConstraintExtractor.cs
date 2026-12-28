using System.Collections.Concurrent;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace Muonroi.SecurityTesting.Scanner;

/// <summary>
/// Whitebox IL code-constraint extractor (Workstream B-4).
/// Inspects controller actions, service implementations, handlers, and helper methods that read
/// request DTO properties to extract code-only validation constraints that do not appear in
/// DataAnnotations or FluentValidation metadata:
/// <list type="bullet">
/// <item><c>string.Length</c> exact and range comparisons (<c>==</c>, <c>!=</c>, <c>&lt;</c>, <c>&gt;</c>)</item>
/// <item>Character predicates (<c>char.IsDigit</c>, <c>char.IsAsciiDigit</c>, <c>char.IsLetter</c>, <c>char.IsAsciiLetter</c>)</item>
/// <item><c>DateTime</c>/<c>DateOnly</c>/<c>DateTimeOffset</c> <c>TryParseExact</c>/<c>ParseExact</c> format strings</item>
/// <item><c>Regex</c> constructor / <c>Regex.IsMatch</c> / static <c>Regex</c> field patterns</item>
/// <item><c>Enum.IsDefined</c> / <c>Enum.TryParse</c> / <c>Enum.Parse</c> enum member lists</item>
/// </list>
/// </summary>
public static class WhiteboxIlConstraintExtractor
{
    private static readonly Lazy<(OpCode[] SingleByte, OpCode[] MultiByte)> IlOpCodeTables = new(BuildIlOpCodeTables);

    private static readonly ConcurrentDictionary<Type, IReadOnlyList<MFieldConstraintDescriptor>> CacheByDtoType = new();

    private sealed class ExtractedConstraintBucket
    {
        public int? ExactLength { get; set; }
        public int? MinLength { get; set; }
        public int? MaxLength { get; set; }
        public bool DigitsOnly { get; set; }
        public bool LettersOnly { get; set; }
        public string? DateFormat { get; set; }
        public string? RegexPattern { get; set; }
        public List<string> AllowedValues { get; } = [];
        public Dictionary<int, char> PositionalExactChar { get; } = [];
        public Dictionary<int, char> PositionalMinChar { get; } = [];
        public Dictionary<int, char> PositionalMaxChar { get; } = [];
    }

    /// <summary>
    /// Extracts code-based validation constraints on scalar route and query action parameters
    /// (Workstream B-5, e.g. <c>GetDriver(string customerNo)</c> checking <c>customerNo.Length != 12</c>
    /// or <c>GetHistory(string key)</c> checking <c>key.Length &gt; 20</c>) and merges them into
    /// <paramref name="constraintsByPath"/>.
    /// </summary>
    public static void MergeWhiteboxActionParameterConstraints(
        MethodInfo? actionMethod,
        IReadOnlyList<MApiParameterDescriptor> parameters,
        Dictionary<string, MFieldConstraintDescriptor> constraintsByPath,
        ILogger? logger = null)
    {
        if (actionMethod is null || parameters.Count == 0)
        {
            return;
        }

        ParameterInfo[] methodParams;
        try
        {
            methodParams = actionMethod.GetParameters();
        }
        catch (Exception ex)
        {
            logger?.LogDebug(
                "[WhiteboxIlConstraintExtractor] Unable to read parameters of action '{Action}': {Message}",
                actionMethod.Name,
                ex.Message);
            return;
        }

        Dictionary<int, string> argMap = [];
        Dictionary<string, Type> paramTypes = new(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < methodParams.Length; i++)
        {
            ParameterInfo p = methodParams[i];
            if (string.IsNullOrWhiteSpace(p.Name) || p.ParameterType != typeof(string))
            {
                continue;
            }

            bool isRouteOrQuery = parameters.Any(ap =>
                string.Equals(ap.Name, p.Name, StringComparison.OrdinalIgnoreCase)
                && (string.Equals(ap.Source, "Route", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(ap.Source, "Query", StringComparison.OrdinalIgnoreCase)));
            if (isRouteOrQuery)
            {
                argMap[i] = p.Name;
                paramTypes[p.Name] = p.ParameterType;
            }
        }

        if (argMap.Count == 0)
        {
            return;
        }

        Dictionary<string, ExtractedConstraintBucket> buckets = new(StringComparer.OrdinalIgnoreCase);
        HashSet<MethodBase> visited = [];
        InspectMethodIl(
            actionMethod,
            dtoType: typeof(object),
            dtoProps: new Dictionary<string, PropertyInfo>(StringComparer.OrdinalIgnoreCase),
            argPropertyMap: argMap,
            depth: 0,
            maxDepth: 2,
            visited,
            buckets,
            logger);

        foreach ((string paramName, ExtractedConstraintBucket bucket) in buckets)
        {
            if (!paramTypes.TryGetValue(paramName, out Type? pType))
            {
                continue;
            }

            MFieldConstraintDescriptor? desc = BuildDescriptorFromBucket(paramName, pType, bucket);
            if (desc is not null)
            {
                MergeSingleDescriptor(desc, constraintsByPath);
            }
        }
    }

    /// <summary>
    /// Extracts code-based constraints for <paramref name="dtoType"/> and merges them into
    /// <paramref name="constraintsByPath"/> without overwriting stronger existing metadata.
    /// </summary>
    public static void MergeWhiteboxCodeConstraints(
        Type dtoType,
        Type? controllerType,
        Dictionary<string, MFieldConstraintDescriptor> constraintsByPath,
        ILogger? logger = null)
    {
        IReadOnlyList<MFieldConstraintDescriptor> extracted = ExtractConstraintsForDtoType(dtoType, controllerType, logger);
        foreach (MFieldConstraintDescriptor item in extracted)
        {
            MergeSingleDescriptor(item, constraintsByPath);
        }
    }

    private static void MergeSingleDescriptor(
        MFieldConstraintDescriptor item,
        Dictionary<string, MFieldConstraintDescriptor> constraintsByPath)
    {
        if (string.IsNullOrWhiteSpace(item.FieldPath))
        {
            return;
        }

        if (!constraintsByPath.TryGetValue(item.FieldPath, out MFieldConstraintDescriptor? existing))
        {
            existing = new MFieldConstraintDescriptor
            {
                FieldPath = item.FieldPath,
                TypeName = item.TypeName
            };
            constraintsByPath[item.FieldPath] = existing;
        }

        if (item.MinLength.HasValue && (!existing.MinLength.HasValue || item.MinLength.Value > existing.MinLength.Value))
        {
            existing.MinLength = item.MinLength;
        }

        // Never tighten an already-declared DTO/FluentValidation MaxLength with a whitebox code bound
        // (domain truncation helpers like `if (s.Length > 10) s = s.Substring(0, 10)` must not mask MSEC003 DTO-vs-DB drift).
        if (item.MaxLength.HasValue && !existing.MaxLength.HasValue)
        {
            existing.MaxLength = item.MaxLength;
        }

        if (item.DigitsOnly)
        {
            existing.DigitsOnly = true;
        }

        if (item.LettersOnly)
        {
            existing.LettersOnly = true;
        }

        if (!string.IsNullOrWhiteSpace(item.DateFormat) && string.IsNullOrWhiteSpace(existing.DateFormat))
        {
            existing.DateFormat = item.DateFormat;
        }

        if (!string.IsNullOrWhiteSpace(item.RegexPattern) && string.IsNullOrWhiteSpace(existing.RegexPattern))
        {
            existing.RegexPattern = item.RegexPattern;
        }

        if (item.AllowedValues.Count > 0 && existing.AllowedValues.Count == 0)
        {
            existing.AllowedValues = item.AllowedValues;
        }

        if (item.PositionalCharConstraints is { Count: > 0 })
        {
            existing.PositionalCharConstraints ??= [];
            foreach ((int idx, string spec) in item.PositionalCharConstraints)
            {
                existing.PositionalCharConstraints.TryAdd(idx, spec);
            }
        }
    }

    /// <summary>
    /// Extracts code-only validation constraints for <paramref name="dtoType"/> from methods in
    /// loaded application assemblies that accept <paramref name="dtoType"/> (plus controller actions
    /// and 1-hop helper methods).
    /// </summary>
    public static IReadOnlyList<MFieldConstraintDescriptor> ExtractConstraintsForDtoType(
        Type dtoType,
        Type? controllerType = null,
        ILogger? logger = null)
    {
        if (dtoType is null || dtoType.IsPrimitive || dtoType == typeof(string) || dtoType.IsEnum)
        {
            return [];
        }

        // Only cache when no extra controller assembly context is missing; key by dtoType.
        if (CacheByDtoType.TryGetValue(dtoType, out IReadOnlyList<MFieldConstraintDescriptor>? cached))
        {
            return cached;
        }

        Dictionary<string, PropertyInfo> dtoProps = dtoType
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .GroupBy(static p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(static g => g.Key, static g => g.First(), StringComparer.OrdinalIgnoreCase);

        if (dtoProps.Count == 0)
        {
            CacheByDtoType[dtoType] = [];
            return [];
        }

        Dictionary<string, ExtractedConstraintBucket> buckets = new(StringComparer.OrdinalIgnoreCase);
        HashSet<MethodBase> visited = [];

        IEnumerable<MethodBase> entryMethods = DiscoverMethodsReferencingDtoType(dtoType, controllerType, logger);
        foreach (MethodBase method in entryMethods)
        {
            InspectMethodIl(
                method,
                dtoType,
                dtoProps,
                argPropertyMap: null,
                depth: 0,
                maxDepth: 2,
                visited,
                buckets,
                logger);
        }

        List<MFieldConstraintDescriptor> results = [];
        foreach ((string propName, ExtractedConstraintBucket bucket) in buckets)
        {
            if (!dtoProps.TryGetValue(propName, out PropertyInfo? propInfo))
            {
                continue;
            }

            MFieldConstraintDescriptor? built = BuildDescriptorFromBucket(propInfo.Name, propInfo.PropertyType, bucket);
            if (built is not null)
            {
                results.Add(built);
            }
        }

        CacheByDtoType[dtoType] = results;
        return results;
    }

    private static MFieldConstraintDescriptor? BuildDescriptorFromBucket(
        string fieldName,
        Type fieldType,
        ExtractedConstraintBucket bucket)
    {
        int? minLen = bucket.ExactLength ?? bucket.MinLength;
        int? maxLen = bucket.ExactLength ?? bucket.MaxLength;
        string? regexPattern = bucket.RegexPattern;

        Dictionary<int, string>? positional = null;
        HashSet<int> posIndices = [.. bucket.PositionalExactChar.Keys, .. bucket.PositionalMinChar.Keys, .. bucket.PositionalMaxChar.Keys];
        if (posIndices.Count > 0)
        {
            positional = [];
            foreach (int idx in posIndices.OrderBy(static i => i))
            {
                if (bucket.PositionalExactChar.TryGetValue(idx, out char exactCh))
                {
                    positional[idx] = exactCh.ToString();
                }
                else
                {
                    char lo = bucket.PositionalMinChar.TryGetValue(idx, out char minCh) ? minCh : '0';
                    char hi = bucket.PositionalMaxChar.TryGetValue(idx, out char maxCh) ? maxCh : '9';
                    if (hi < lo)
                    {
                        hi = lo;
                    }

                    positional[idx] = $"{lo}-{hi}";
                }
            }
        }

        if (string.IsNullOrWhiteSpace(regexPattern)
            && bucket.DigitsOnly
            && bucket.ExactLength is int exactDigits
            && positional is null)
        {
            regexPattern = $"^\\d{{{exactDigits}}}$";
        }

        if (minLen is null
            && maxLen is null
            && !bucket.DigitsOnly
            && !bucket.LettersOnly
            && string.IsNullOrWhiteSpace(bucket.DateFormat)
            && string.IsNullOrWhiteSpace(regexPattern)
            && bucket.AllowedValues.Count == 0
            && positional is null)
        {
            return null;
        }

        return new MFieldConstraintDescriptor
        {
            FieldPath = fieldName,
            TypeName = fieldType.FullName ?? fieldType.Name,
            MinLength = minLen,
            MaxLength = maxLen,
            DigitsOnly = bucket.DigitsOnly,
            LettersOnly = bucket.LettersOnly,
            DateFormat = bucket.DateFormat,
            RegexPattern = regexPattern,
            AllowedValues = bucket.AllowedValues
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList(),
            PositionalCharConstraints = positional
        };
    }

    private static IEnumerable<MethodBase> DiscoverMethodsReferencingDtoType(
        Type dtoType,
        Type? controllerType,
        ILogger? logger)
    {
        List<MethodBase> methods = [];
        HashSet<Assembly> candidateAssemblies = [];

        if (!IsFrameworkOrScannerAssembly(dtoType.Assembly) || dtoType.Assembly.GetName().Name?.EndsWith(".Tests", StringComparison.OrdinalIgnoreCase) == true)
        {
            candidateAssemblies.Add(dtoType.Assembly);
        }

        if (controllerType is not null
            && (!IsFrameworkOrScannerAssembly(controllerType.Assembly)
                || controllerType.Assembly.GetName().Name?.EndsWith(".Tests", StringComparison.OrdinalIgnoreCase) == true))
        {
            candidateAssemblies.Add(controllerType.Assembly);
        }

        string? dtoAssemblyName = dtoType.Assembly.GetName().Name;
        foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (asm.IsDynamic || IsFrameworkOrScannerAssembly(asm))
            {
                continue;
            }

            if (candidateAssemblies.Contains(asm))
            {
                continue;
            }

            // Include app assemblies that reference the DTO's assembly (e.g. Application/Infrastructure/Web referencing Contracts).
            if (!string.IsNullOrWhiteSpace(dtoAssemblyName)
                && asm.GetReferencedAssemblies().Any(r => string.Equals(r.Name, dtoAssemblyName, StringComparison.OrdinalIgnoreCase)))
            {
                candidateAssemblies.Add(asm);
            }
        }

        foreach (Assembly asm in candidateAssemblies)
        {
            Type[] types;
            try
            {
                types = asm.GetTypes();
            }
            catch (ReflectionTypeLoadException ex)
            {
                logger?.LogDebug(
                    "[WhiteboxIlConstraintExtractor] Partial type load while scanning assembly '{Assembly}': {Message}",
                    asm.GetName().Name,
                    ex.Message);
                types = ex.Types.Where(static t => t is not null).Cast<Type>().ToArray();
            }
            catch (Exception ex)
            {
                logger?.LogDebug(
                    "[WhiteboxIlConstraintExtractor] Unable to enumerate types in assembly '{Assembly}': {Message}",
                    asm.GetName().Name,
                    ex.Message);
                continue;
            }

            foreach (Type type in types)
            {
                if (type.IsInterface || type.IsEnum || type == dtoType)
                {
                    continue;
                }

                MethodInfo[] declaredMethods;
                try
                {
                    declaredMethods = type.GetMethods(
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly);
                }
                catch (Exception ex)
                {
                    logger?.LogDebug(
                        "[WhiteboxIlConstraintExtractor] Unable to inspect methods on '{Type}': {Message}",
                        type.FullName,
                        ex.Message);
                    continue;
                }

                foreach (MethodInfo method in declaredMethods)
                {
                    if (method.IsAbstract)
                    {
                        continue;
                    }

                    ParameterInfo[] parameters;
                    try
                    {
                        parameters = method.GetParameters();
                    }
                    catch (Exception ex)
                    {
                        logger?.LogDebug(
                            "[WhiteboxIlConstraintExtractor] Unable to read parameters of '{Type}.{Method}': {Message}",
                            type.FullName,
                            method.Name,
                            ex.Message);
                        continue;
                    }

                    if (parameters.Any(p => p.ParameterType == dtoType || p.ParameterType.IsAssignableFrom(dtoType) && p.ParameterType != typeof(object)))
                    {
                        methods.Add(method);
                    }
                }
            }
        }

        return methods;
    }

    private static void InspectMethodIl(
        MethodBase method,
        Type dtoType,
        IReadOnlyDictionary<string, PropertyInfo> dtoProps,
        IReadOnlyDictionary<int, string>? argPropertyMap,
        int depth,
        int maxDepth,
        HashSet<MethodBase> visited,
        Dictionary<string, ExtractedConstraintBucket> buckets,
        ILogger? logger)
    {
        if (depth > maxDepth || !visited.Add(method))
        {
            return;
        }

        // Unwrap async state machine MoveNext() so async service/controller methods are analyzed cleanly.
        AsyncStateMachineAttribute? asyncAttr = method.GetCustomAttribute<AsyncStateMachineAttribute>();
        if (asyncAttr?.StateMachineType is not null)
        {
            MethodInfo? moveNext = asyncAttr.StateMachineType.GetMethod(
                "MoveNext",
                BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
            if (moveNext is not null)
            {
                InspectMethodIl(moveNext, dtoType, dtoProps, argPropertyMap, depth, maxDepth, visited, buckets, logger);
            }
        }

        MethodBody? body;
        try
        {
            body = method.GetMethodBody();
        }
        catch (Exception ex)
        {
            logger?.LogDebug(
                "[WhiteboxIlConstraintExtractor] Unable to read IL body for '{Method}': {Message}",
                method.Name,
                ex.Message);
            return;
        }

        byte[]? il = body?.GetILAsByteArray();
        if (il is null || il.Length == 0)
        {
            return;
        }

        Module module = method.Module;
        Type[]? genericTypeArgs = method.DeclaringType?.IsGenericType == true
            ? method.DeclaringType.GetGenericArguments()
            : null;
        Type[]? genericMethodArgs = method.IsGenericMethod
            ? method.GetGenericArguments()
            : null;

        (OpCode[] singleByte, OpCode[] multiByte) = IlOpCodeTables.Value;

        Dictionary<int, string> localToProp = [];
        Dictionary<int, (string Prop, int CharIndex)> localToCharAt = [];
        Dictionary<FieldInfo, string> fieldToProp = [];
        string? activeProperty = null;
        int activePropAge = 0;
        string? lengthCheckProperty = null;
        int lengthCheckAge = 0;
        (string Prop, int CharIndex)? activeCharAt = null;
        int activeCharAtAge = 0;
        int? recentIntLiteral = null;
        int recentIntAge = 0;
        List<string> recentStrings = [];
        int recentStringAge = 0;
        Type? recentTypeToken = null;
        int recentTypeAge = 0;
        Regex? recentStaticRegex = null;
        int recentStaticRegexAge = 0;
        List<string>? recentStaticStringSet = null;
        int recentStaticStringSetAge = 0;

        int offset = 0;
        while (offset < il.Length)
        {
            byte code = il[offset++];
            OpCode opCode;
            if (code == 0xFE)
            {
                if (offset >= il.Length)
                {
                    break;
                }

                opCode = multiByte[il[offset++]];
            }
            else
            {
                opCode = singleByte[code];
            }

            if (opCode.Value == 0 && code != 0)
            {
                break;
            }

            int operandSize = GetIlOperandSize(opCode, il, offset);
            if (operandSize < 0 || offset + operandSize > il.Length)
            {
                break;
            }

            activePropAge++;
            lengthCheckAge++;
            activeCharAtAge++;
            recentIntAge++;
            recentStringAge++;
            recentTypeAge++;
            recentStaticRegexAge++;
            recentStaticStringSetAge++;

            if (activePropAge > 24)
            {
                activeProperty = null;
            }

            if (lengthCheckAge > 6)
            {
                lengthCheckProperty = null;
            }

            if (activeCharAtAge > 8)
            {
                activeCharAt = null;
            }

            if (recentIntAge > 6)
            {
                recentIntLiteral = null;
            }

            if (recentStringAge > 12)
            {
                recentStrings.Clear();
            }

            if (recentTypeAge > 8)
            {
                recentTypeToken = null;
            }

            if (recentStaticRegexAge > 8)
            {
                recentStaticRegex = null;
            }

            if (recentStaticStringSetAge > 14)
            {
                recentStaticStringSet = null;
            }

            // Track helper parameter -> DTO property mapping when descending into 1-hop validators.
            if (argPropertyMap is not null && TryReadArgIndex(opCode, il, offset, out int argIdx))
            {
                int logicalParamIdx = method.IsStatic ? argIdx : argIdx - 1;
                if (logicalParamIdx >= 0 && argPropertyMap.TryGetValue(logicalParamIdx, out string? mappedProp))
                {
                    activeProperty = mappedProp;
                    activePropAge = 0;
                }
            }

            // Track local variable store/load propagation (both string properties AND indexed chars like `phone[1]`).
            if (TryReadStoreLocalIndex(opCode, il, offset, out int stLocIdx))
            {
                if (activeCharAt is { } charPair && activeCharAtAge <= 2)
                {
                    localToCharAt[stLocIdx] = charPair;
                }
                else if (!string.IsNullOrWhiteSpace(activeProperty) && activePropAge <= 4)
                {
                    localToProp[stLocIdx] = activeProperty;
                }
            }
            else if (TryReadLoadLocalIndex(opCode, il, offset, out int ldLocIdx))
            {
                if (localToCharAt.TryGetValue(ldLocIdx, out (string Prop, int CharIndex) charPair))
                {
                    activeCharAt = charPair;
                    activeCharAtAge = 0;
                    activeProperty = charPair.Prop;
                    activePropAge = 0;
                }
                else if (localToProp.TryGetValue(ldLocIdx, out string? locProp))
                {
                    activeProperty = locProp;
                    activePropAge = 0;
                }
            }

            // Track integer literals for Length comparisons.
            if (TryReadIntLiteral(opCode, il, offset, out int intLit))
            {
                recentIntLiteral = intLit;
                recentIntAge = 0;
            }

            // Track string literals for DateTime.TryParseExact / Regex.
            if (opCode == OpCodes.Ldstr)
            {
                int strToken = BitConverter.ToInt32(il, offset);
                try
                {
                    string s = module.ResolveString(strToken);
                    if (!string.IsNullOrEmpty(s))
                    {
                        if (recentStrings.Count >= 6)
                        {
                            recentStrings.RemoveAt(0);
                        }

                        recentStrings.Add(s);
                        recentStringAge = 0;
                    }
                }
                catch (Exception ex)
                {
                    logger?.LogDebug(
                        "[WhiteboxIlConstraintExtractor] Could not resolve string token 0x{Token:X8} in '{Method}': {Message}",
                        strToken,
                        method.Name,
                        ex.Message);
                }
            }

            // Track ldtoken typeof(TEnum) for Enum.IsDefined(typeof(TEnum), ...).
            if (opCode == OpCodes.Ldtoken)
            {
                int tok = BitConverter.ToInt32(il, offset);
                try
                {
                    Type? resolvedType = module.ResolveType(tok, genericTypeArgs, genericMethodArgs);
                    if (resolvedType is not null && resolvedType.IsEnum)
                    {
                        recentTypeToken = resolvedType;
                        recentTypeAge = 0;
                    }
                }
                catch (Exception ex)
                {
                    logger?.LogDebug(
                        "[WhiteboxIlConstraintExtractor] Could not resolve type token 0x{Token:X8} in '{Method}': {Message}",
                        tok,
                        method.Name,
                        ex.Message);
                }
            }

            // Track fields: async state machine field hoisting AND static readonly Regex fields.
            if (opCode == OpCodes.Stfld || opCode == OpCodes.Ldfld || opCode == OpCodes.Ldsfld)
            {
                int fieldToken = BitConverter.ToInt32(il, offset);
                FieldInfo? fld = null;
                try
                {
                    fld = module.ResolveField(fieldToken, genericTypeArgs, genericMethodArgs);
                }
                catch (Exception ex)
                {
                    logger?.LogDebug(
                        "[WhiteboxIlConstraintExtractor] Could not resolve field token 0x{Token:X8} in '{Method}': {Message}",
                        fieldToken,
                        method.Name,
                        ex.Message);
                }

                if (fld is not null)
                {
                    if (opCode == OpCodes.Stfld && !string.IsNullOrWhiteSpace(activeProperty) && activePropAge <= 4)
                    {
                        fieldToProp[fld] = activeProperty;
                    }
                    else if (opCode == OpCodes.Ldfld)
                    {
                        if (fieldToProp.TryGetValue(fld, out string? hoistedProp))
                        {
                            activeProperty = hoistedProp;
                            activePropAge = 0;
                        }
                        else if (argPropertyMap is not null
                            && argPropertyMap.Values.FirstOrDefault(p => string.Equals(p, fld.Name, StringComparison.OrdinalIgnoreCase)) is string asyncParamProp)
                        {
                            // Async state machine hoists action parameters as fields with the exact parameter name.
                            activeProperty = asyncParamProp;
                            activePropAge = 0;
                        }
                    }
                    else if (opCode == OpCodes.Ldsfld && fld.IsStatic)
                    {
                        if (typeof(Regex).IsAssignableFrom(fld.FieldType))
                        {
                            try
                            {
                                if (fld.GetValue(null) is Regex rx)
                                {
                                    recentStaticRegex = rx;
                                    recentStaticRegexAge = 0;
                                }
                            }
                            catch (Exception ex)
                            {
                                logger?.LogDebug(
                                    "[WhiteboxIlConstraintExtractor] Could not read static Regex field '{Field}': {Message}",
                                    fld.Name,
                                    ex.Message);
                            }
                        }
                        else if (fld.FieldType != typeof(string)
                            && typeof(IEnumerable<string>).IsAssignableFrom(fld.FieldType))
                        {
                            // B-7: Static allowed-values collection (e.g. static readonly HashSet<string> AllowedGenders = ...).
                            try
                            {
                                if (fld.GetValue(null) is IEnumerable<string> staticSeq)
                                {
                                    List<string> vals = staticSeq
                                        .Where(static s => !string.IsNullOrWhiteSpace(s) && s.Length <= 64)
                                        .Distinct(StringComparer.OrdinalIgnoreCase)
                                        .Take(32)
                                        .ToList();
                                    if (vals.Count > 0)
                                    {
                                        recentStaticStringSet = vals;
                                        recentStaticStringSetAge = 0;
                                    }
                                }
                            }
                            catch (Exception ex)
                            {
                                logger?.LogDebug(
                                    "[WhiteboxIlConstraintExtractor] Could not read static string collection field '{Field}': {Message}",
                                    fld.Name,
                                    ex.Message);
                            }
                        }
                    }
                }
            }

            // B-7: Positional character comparisons following string.get_Chars(idx) + ldc.i4 charCode.
            // Handles both direct comparisons (`phone[0] != '0'`) and C# relational pattern matching
            // (`phone[1] is < '3' or > '9'`, where Roslyn lowers `c >= '3' && c <= '9'` or `c < '3' || c > '9'`).
            if (activeCharAt is { } charTarget
                && recentIntLiteral is int charCode and >= 32 and <= 126
                && recentIntAge <= 2)
            {
                char ch = (char)charCode;
                if (opCode == OpCodes.Ceq || opCode == OpCodes.Beq || opCode == OpCodes.Beq_S
                    || opCode == OpCodes.Bne_Un || opCode == OpCodes.Bne_Un_S)
                {
                    ExtractedConstraintBucket bucket = GetOrCreateBucket(buckets, charTarget.Prop);
                    bucket.PositionalExactChar[charTarget.CharIndex] = ch;
                    recentIntLiteral = null;
                }
                else if (opCode == OpCodes.Clt || opCode == OpCodes.Blt || opCode == OpCodes.Blt_S
                    || opCode == OpCodes.Bge || opCode == OpCodes.Bge_S
                    || opCode == OpCodes.Clt_Un || opCode == OpCodes.Blt_Un || opCode == OpCodes.Blt_Un_S
                    || opCode == OpCodes.Bge_Un || opCode == OpCodes.Bge_Un_S)
                {
                    ExtractedConstraintBucket bucket = GetOrCreateBucket(buckets, charTarget.Prop);
                    bucket.PositionalMinChar[charTarget.CharIndex] = ch;
                    recentIntLiteral = null;
                }
                else if (opCode == OpCodes.Cgt || opCode == OpCodes.Bgt || opCode == OpCodes.Bgt_S
                    || opCode == OpCodes.Ble || opCode == OpCodes.Ble_S
                    || opCode == OpCodes.Cgt_Un || opCode == OpCodes.Bgt_Un || opCode == OpCodes.Bgt_Un_S
                    || opCode == OpCodes.Ble_Un || opCode == OpCodes.Ble_Un_S)
                {
                    ExtractedConstraintBucket bucket = GetOrCreateBucket(buckets, charTarget.Prop);
                    bucket.PositionalMaxChar[charTarget.CharIndex] = ch;
                    recentIntLiteral = null;
                }
            }

            // Length comparisons following string.get_Length() + ldc.i4 N.
            if (!string.IsNullOrWhiteSpace(lengthCheckProperty)
                && recentIntLiteral is int cmpLen and >= 1 and <= 256)
            {
                if (opCode == OpCodes.Ceq || opCode == OpCodes.Beq || opCode == OpCodes.Beq_S
                    || opCode == OpCodes.Bne_Un || opCode == OpCodes.Bne_Un_S)
                {
                    ExtractedConstraintBucket bucket = GetOrCreateBucket(buckets, lengthCheckProperty);
                    bucket.ExactLength ??= cmpLen;
                    lengthCheckProperty = null;
                    recentIntLiteral = null;
                }
                else if (opCode == OpCodes.Clt || opCode == OpCodes.Blt || opCode == OpCodes.Blt_S
                    || opCode == OpCodes.Bge || opCode == OpCodes.Bge_S)
                {
                    // Guard pattern: `if (s.Length < N) return BadRequest` compiles to `bge.s <continue>` or `clt; brfalse`.
                    if (cmpLen is >= 2 and <= 32)
                    {
                        ExtractedConstraintBucket bucket = GetOrCreateBucket(buckets, lengthCheckProperty);
                        bucket.MinLength = bucket.MinLength.HasValue ? Math.Max(bucket.MinLength.Value, cmpLen) : cmpLen;
                    }

                    lengthCheckProperty = null;
                    recentIntLiteral = null;
                }
                else if (opCode == OpCodes.Cgt || opCode == OpCodes.Bgt || opCode == OpCodes.Bgt_S
                    || opCode == OpCodes.Ble || opCode == OpCodes.Ble_S)
                {
                    // Guard pattern: `if (s.Length > N) return BadRequest` compiles to `ble.s <continue>` or `cgt; brfalse`.
                    if (cmpLen is >= 2 and <= 256)
                    {
                        ExtractedConstraintBucket bucket = GetOrCreateBucket(buckets, lengthCheckProperty);
                        bucket.MaxLength = bucket.MaxLength.HasValue ? Math.Min(bucket.MaxLength.Value, cmpLen) : cmpLen;
                    }

                    lengthCheckProperty = null;
                    recentIntLiteral = null;
                }
            }

            // Inspect calls, ldftn delegates (e.g. .All(char.IsAsciiDigit)), and newobj (new Regex(...)).
            if (opCode == OpCodes.Call || opCode == OpCodes.Callvirt || opCode == OpCodes.Newobj || opCode == OpCodes.Ldftn)
            {
                int memberToken = BitConverter.ToInt32(il, offset);
                MethodBase? called = null;
                try
                {
                    called = module.ResolveMethod(memberToken, genericTypeArgs, genericMethodArgs);
                }
                catch (Exception ex)
                {
                    logger?.LogDebug(
                        "[WhiteboxIlConstraintExtractor] Could not resolve method token 0x{Token:X8} in '{Method}': {Message}",
                        memberToken,
                        method.Name,
                        ex.Message);
                }

                if (called is not null)
                {
                    Type? declaringType = called.DeclaringType;
                    string calledName = called.Name;

                    // 1. DTO property getter: dto.get_<PropName>()
                    if (declaringType is not null
                        && (declaringType == dtoType || declaringType.IsAssignableFrom(dtoType))
                        && calledName.StartsWith("get_", StringComparison.Ordinal))
                    {
                        string propName = calledName[4..];
                        if (dtoProps.ContainsKey(propName))
                        {
                            activeProperty = propName;
                            activePropAge = 0;
                        }
                    }
                    // 2. string.get_Length() on activeProperty
                    else if (declaringType == typeof(string)
                        && string.Equals(calledName, "get_Length", StringComparison.Ordinal)
                        && !string.IsNullOrWhiteSpace(activeProperty))
                    {
                        lengthCheckProperty = activeProperty;
                        lengthCheckAge = 0;
                    }
                    // 2b. B-7: string.get_Chars(int index) on activeProperty (e.g. phone[0], phone[1])
                    else if (declaringType == typeof(string)
                        && string.Equals(calledName, "get_Chars", StringComparison.Ordinal)
                        && !string.IsNullOrWhiteSpace(activeProperty)
                        && recentIntLiteral is int charIdx and >= 0 and <= 32)
                    {
                        activeCharAt = (activeProperty, charIdx);
                        activeCharAtAge = 0;
                        recentIntLiteral = null;
                    }
                    // 2c. B-7: Static string collection Contains(activeProperty) (e.g. AllowedGenders.Contains(dto.Gender))
                    else if (!string.IsNullOrWhiteSpace(activeProperty)
                        && recentStaticStringSet is { Count: > 0 }
                        && string.Equals(calledName, "Contains", StringComparison.Ordinal)
                        && declaringType != typeof(string))
                    {
                        ExtractedConstraintBucket bucket = GetOrCreateBucket(buckets, activeProperty);
                        foreach (string allowedVal in recentStaticStringSet)
                        {
                            bucket.AllowedValues.Add(allowedVal);
                        }
                    }
                    // 3. Digit / Letter predicates (call or ldftn passed to Enumerable.All)
                    else if (!string.IsNullOrWhiteSpace(activeProperty) && IsDigitPredicateMethod(called))
                    {
                        GetOrCreateBucket(buckets, activeProperty).DigitsOnly = true;
                    }
                    else if (!string.IsNullOrWhiteSpace(activeProperty) && IsLetterPredicateMethod(called))
                    {
                        GetOrCreateBucket(buckets, activeProperty).LettersOnly = true;
                    }
                    // 4. DateTime / DateOnly / DateTimeOffset TryParseExact / ParseExact
                    else if (!string.IsNullOrWhiteSpace(activeProperty)
                        && IsDateParseExactMethod(called)
                        && TryPickDateFormatLiteral(recentStrings, out string detectedDateFmt))
                    {
                        GetOrCreateBucket(buckets, activeProperty).DateFormat ??= detectedDateFmt;
                    }
                    // 5. Regex constructor / Regex.IsMatch
                    else if (!string.IsNullOrWhiteSpace(activeProperty) && IsRegexMatchOrCtor(called))
                    {
                        if (recentStaticRegex is not null)
                        {
                            string pat = recentStaticRegex.ToString();
                            if (!string.IsNullOrWhiteSpace(pat) && pat.Length <= 256)
                            {
                                GetOrCreateBucket(buckets, activeProperty).RegexPattern ??= pat;
                            }
                        }
                        else if (TryPickRegexLiteral(recentStrings, out string detectedRegex))
                        {
                            GetOrCreateBucket(buckets, activeProperty).RegexPattern ??= detectedRegex;
                        }
                    }
                    // 6. Enum.IsDefined / Enum.TryParse / Enum.Parse
                    else if (!string.IsNullOrWhiteSpace(activeProperty) && IsEnumValidationMethod(called))
                    {
                        Type? enumType = called.IsGenericMethod
                            ? called.GetGenericArguments().FirstOrDefault(static t => t.IsEnum)
                            : recentTypeToken;
                        if (enumType is not null && enumType.IsEnum)
                        {
                            ExtractedConstraintBucket bucket = GetOrCreateBucket(buckets, activeProperty);
                            foreach (string enumName in Enum.GetNames(enumType))
                            {
                                bucket.AllowedValues.Add(enumName);
                            }
                        }
                    }
                    // 7. 1-hop helper method call receiving activeProperty (e.g. ValidateCitizenId(dto.CitizenId))
                    else if ((opCode == OpCodes.Call || opCode == OpCodes.Callvirt)
                        && !string.IsNullOrWhiteSpace(activeProperty)
                        && depth < maxDepth
                        && !called.IsAbstract
                        && called is MethodInfo helperMethod
                        && !IsFrameworkOrScannerAssembly(helperMethod.DeclaringType?.Assembly))
                    {
                        ParameterInfo[] helperParams = helperMethod.GetParameters();
                        if (helperParams.Length is >= 1 and <= 3
                            && helperParams[0].ParameterType == typeof(string))
                        {
                            Dictionary<int, string> helperMap = new() { [0] = activeProperty };
                            InspectMethodIl(
                                helperMethod,
                                dtoType,
                                dtoProps,
                                helperMap,
                                depth + 1,
                                maxDepth,
                                visited,
                                buckets,
                                logger);
                        }
                    }
                }
            }

            offset += operandSize;
        }
    }

    private static ExtractedConstraintBucket GetOrCreateBucket(
        Dictionary<string, ExtractedConstraintBucket> buckets,
        string propName)
    {
        if (!buckets.TryGetValue(propName, out ExtractedConstraintBucket? bucket))
        {
            bucket = new ExtractedConstraintBucket();
            buckets[propName] = bucket;
        }

        return bucket;
    }

    private static bool IsDigitPredicateMethod(MethodBase called)
    {
        string name = called.Name;
        if (called.DeclaringType == typeof(char))
        {
            return name is "IsDigit" or "IsAsciiDigit" or "IsNumber";
        }

        return name.Contains("IsDigit", StringComparison.OrdinalIgnoreCase)
            || name.Contains("IsAsciiDigit", StringComparison.OrdinalIgnoreCase)
            || name.Contains("IsAllDigits", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsLetterPredicateMethod(MethodBase called)
    {
        string name = called.Name;
        if (called.DeclaringType == typeof(char))
        {
            return name is "IsLetter" or "IsAsciiLetter";
        }

        return name.Contains("IsLetter", StringComparison.OrdinalIgnoreCase)
            || name.Contains("IsAsciiLetter", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsDateParseExactMethod(MethodBase called)
    {
        if (called.Name is not ("TryParseExact" or "ParseExact"))
        {
            return false;
        }

        Type? decl = called.DeclaringType;
        return decl == typeof(DateTime) || decl == typeof(DateOnly) || decl == typeof(DateTimeOffset);
    }

    private static bool IsRegexMatchOrCtor(MethodBase called)
    {
        if (called.DeclaringType != typeof(Regex))
        {
            return false;
        }

        return called is ConstructorInfo || called.Name is "IsMatch" or "Match";
    }

    private static bool IsEnumValidationMethod(MethodBase called) =>
        called.DeclaringType == typeof(Enum)
        && called.Name is "IsDefined" or "TryParse" or "Parse";

    private static bool TryPickDateFormatLiteral(IReadOnlyList<string> recentStrings, out string dateFormat)
    {
        dateFormat = string.Empty;
        for (int i = recentStrings.Count - 1; i >= 0; i--)
        {
            string s = recentStrings[i].Trim();
            if (s.Length is >= 6 and <= 32
                && (s.Contains("yyyy", StringComparison.Ordinal) || s.Contains("yy", StringComparison.Ordinal))
                && s.Contains("MM", StringComparison.Ordinal)
                && s.Contains("dd", StringComparison.Ordinal))
            {
                dateFormat = s;
                return true;
            }
        }

        return false;
    }

    private static bool TryPickRegexLiteral(IReadOnlyList<string> recentStrings, out string pattern)
    {
        pattern = string.Empty;
        for (int i = recentStrings.Count - 1; i >= 0; i--)
        {
            string s = recentStrings[i];
            if (s.Length is >= 2 and <= 256
                && (s.Contains('^') || s.Contains('$') || s.Contains('\\') || s.Contains('[') || s.Contains('{')))
            {
                pattern = s;
                return true;
            }
        }

        return false;
    }

    private static bool IsFrameworkOrScannerAssembly(Assembly? asm)
    {
        string? name = asm?.GetName().Name;
        if (string.IsNullOrWhiteSpace(name))
        {
            return true;
        }

        return name.StartsWith("System", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("Microsoft", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("netstandard", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("mscorlib", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("Newtonsoft", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("Serilog", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("AutoMapper", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("FluentValidation", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("Swashbuckle", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("Npgsql", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("MySql", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("Oracle", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("SQLite", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("xunit", StringComparison.OrdinalIgnoreCase)
            || (!name.EndsWith(".Tests", StringComparison.OrdinalIgnoreCase)
                && name.StartsWith("Muonroi.SecurityTesting", StringComparison.OrdinalIgnoreCase));
    }

    private static bool TryReadArgIndex(OpCode opCode, byte[] il, int offset, out int index)
    {
        index = -1;
        if (opCode == OpCodes.Ldarg_0) { index = 0; return true; }
        if (opCode == OpCodes.Ldarg_1) { index = 1; return true; }
        if (opCode == OpCodes.Ldarg_2) { index = 2; return true; }
        if (opCode == OpCodes.Ldarg_3) { index = 3; return true; }
        if (opCode == OpCodes.Ldarg_S && offset < il.Length) { index = il[offset]; return true; }
        if (opCode == OpCodes.Ldarg && offset + 2 <= il.Length) { index = BitConverter.ToUInt16(il, offset); return true; }
        return false;
    }

    private static bool TryReadStoreLocalIndex(OpCode opCode, byte[] il, int offset, out int index)
    {
        index = -1;
        if (opCode == OpCodes.Stloc_0) { index = 0; return true; }
        if (opCode == OpCodes.Stloc_1) { index = 1; return true; }
        if (opCode == OpCodes.Stloc_2) { index = 2; return true; }
        if (opCode == OpCodes.Stloc_3) { index = 3; return true; }
        if (opCode == OpCodes.Stloc_S && offset < il.Length) { index = il[offset]; return true; }
        if (opCode == OpCodes.Stloc && offset + 2 <= il.Length) { index = BitConverter.ToUInt16(il, offset); return true; }
        return false;
    }

    private static bool TryReadLoadLocalIndex(OpCode opCode, byte[] il, int offset, out int index)
    {
        index = -1;
        if (opCode == OpCodes.Ldloc_0) { index = 0; return true; }
        if (opCode == OpCodes.Ldloc_1) { index = 1; return true; }
        if (opCode == OpCodes.Ldloc_2) { index = 2; return true; }
        if (opCode == OpCodes.Ldloc_3) { index = 3; return true; }
        if (opCode == OpCodes.Ldloc_S && offset < il.Length) { index = il[offset]; return true; }
        if (opCode == OpCodes.Ldloc && offset + 2 <= il.Length) { index = BitConverter.ToUInt16(il, offset); return true; }
        return false;
    }

    private static bool TryReadIntLiteral(OpCode opCode, byte[] il, int offset, out int value)
    {
        value = 0;
        if (opCode == OpCodes.Ldc_I4_0) { value = 0; return true; }
        if (opCode == OpCodes.Ldc_I4_1) { value = 1; return true; }
        if (opCode == OpCodes.Ldc_I4_2) { value = 2; return true; }
        if (opCode == OpCodes.Ldc_I4_3) { value = 3; return true; }
        if (opCode == OpCodes.Ldc_I4_4) { value = 4; return true; }
        if (opCode == OpCodes.Ldc_I4_5) { value = 5; return true; }
        if (opCode == OpCodes.Ldc_I4_6) { value = 6; return true; }
        if (opCode == OpCodes.Ldc_I4_7) { value = 7; return true; }
        if (opCode == OpCodes.Ldc_I4_8) { value = 8; return true; }
        if (opCode == OpCodes.Ldc_I4_S && offset < il.Length) { value = (sbyte)il[offset]; return true; }
        if (opCode == OpCodes.Ldc_I4 && offset + 4 <= il.Length) { value = BitConverter.ToInt32(il, offset); return true; }
        return false;
    }

    private static (OpCode[] SingleByte, OpCode[] MultiByte) BuildIlOpCodeTables()
    {
        OpCode[] singleByte = new OpCode[256];
        OpCode[] multiByte = new OpCode[256];
        foreach (FieldInfo field in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
        {
            if (field.GetValue(null) is not OpCode op)
            {
                continue;
            }

            ushort val = unchecked((ushort)op.Value);
            if (val < 256)
            {
                singleByte[val] = op;
            }
            else if ((val & 0xFF00) == 0xFE00)
            {
                multiByte[val & 0xFF] = op;
            }
        }

        return (singleByte, multiByte);
    }

    private static int GetIlOperandSize(OpCode opCode, byte[] il, int offset) => opCode.OperandType switch
    {
        OperandType.InlineNone => 0,
        OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
        OperandType.InlineVar => 2,
        OperandType.InlineBrTarget or OperandType.InlineField or OperandType.InlineI
            or OperandType.InlineMethod or OperandType.InlineSig or OperandType.InlineString
            or OperandType.InlineTok or OperandType.InlineType or OperandType.ShortInlineR => 4,
        OperandType.InlineI8 or OperandType.InlineR => 8,
        OperandType.InlineSwitch => offset + 4 <= il.Length
            ? 4 + (BitConverter.ToInt32(il, offset) * 4)
            : -1,
        _ => -1
    };
}
