using System.Buffers.Binary;

namespace Muonroi.SecurityTesting.Simulation;

/// <summary>
/// Extracted IL literal and enum branch-seed corpus for a single API endpoint (covering controller action,
/// async state machine <c>MoveNext</c>, MediatR handler, and same-type helper methods).
/// </summary>
public sealed class EndpointBranchSeedCorpus
{
    /// <summary>Gets the target endpoint identifier.</summary>
    public required string EndpointId { get; init; }

    /// <summary>Gets distinct string literals discovered in IL branch/comparison paths.</summary>
    public IReadOnlyList<string> StringSeeds { get; init; } = [];

    /// <summary>Gets distinct integer/threshold constants (and boundary neighbors) discovered in IL.</summary>
    public IReadOnlyList<long> NumericSeeds { get; init; } = [];

    /// <summary>Gets distinct floating-point constants discovered in IL.</summary>
    public IReadOnlyList<double> DecimalSeeds { get; init; } = [];

    /// <summary>Gets enum member names grouped by request property or parameter name.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> EnumSeedsByField { get; init; } =
        new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);

    /// <summary>Gets enum member names for enum types parsed dynamically in IL (for example <c>Enum.TryParse&lt;TEnum&gt;</c>), keyed by enum type name.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> ParsedEnumTypes { get; init; } =
        new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);

    /// <summary>Gets the number of IL method bodies inspected while building this corpus.</summary>
    public int InspectedMethodCount { get; init; }

    /// <summary>Gets a value indicating whether at least one actionable seed was extracted.</summary>
    public bool HasAnySeeds =>
        StringSeeds.Count > 0 || NumericSeeds.Count > 0 || DecimalSeeds.Count > 0 || EnumSeedsByField.Count > 0;
}

/// <summary>
/// Zero-dependency pure-BCL IL constant and branch-seed extractor that inspects ASP.NET Core controller actions,
/// MediatR request handlers, compiler-generated <see cref="AsyncStateMachineAttribute"/> <c>MoveNext</c> bodies,
/// and same-type helper methods to surface literal values needed to reach internal <c>if</c>/<c>switch</c> branches.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation.")]
[SuppressMessage("Muonroi.CodeStandards", "MSTD0003", Justification = "Standalone OSS SecurityTesting package uses Microsoft.Extensions.Logging.ILogger directly with zero Muonroi.Logging dependency.")]
public sealed class IlBranchSeedExtractor(ILogger<IlBranchSeedExtractor>? logger = null)
{
    /// <summary>
    /// Host context property key under which extracted <see cref="EndpointBranchSeedCorpus"/> entries are cached
    /// for reuse by combinatorial flow simulation and adaptive random walk modules.
    /// </summary>
    public const string BranchSeedsPropertyKey = "__Muonroi.SecurityTesting.IlBranchSeeds";

    private const int MaxHelperCallDepth = 2;
    private const int MaxStringSeedsPerEndpoint = 24;
    private const int MaxNumericSeedsPerEndpoint = 20;
    private const int MaxDecimalSeedsPerEndpoint = 12;

    private static readonly HashSet<string> NoiseStringLiterals = new(StringComparer.OrdinalIgnoreCase)
    {
        "application/json",
        "application/problem+json",
        "text/plain",
        "text/html",
        "utf-8",
        "GET",
        "POST",
        "PUT",
        "PATCH",
        "DELETE",
        "Bearer ",
        "Authorization",
        "Content-Type",
        "Accept",
        "User-Agent",
        "vi",
        "en",
        "true",
        "false",
        "null",
        "id",
        "ok",
        "success",
        "error",
        "message"
    };

    private static readonly string[] IgnoredStringSubstrings =
    [
        "http://",
        "https://",
        "://",
        "{0}",
        "{1}",
        "SELECT ",
        "INSERT ",
        "UPDATE ",
        "DELETE ",
        "Exception",
        "cannot be null",
        "must not be",
        "not found",
        "invalid "
    ];

    private readonly ILogger _logger = logger ?? (ILogger)NullLogger<IlBranchSeedExtractor>.Instance;

    /// <summary>
    /// Inspects the IL call graph of <paramref name="endpoint"/> (controller action, MediatR handler, and 1-hop
    /// DI-resolved service methods) to determine whether pagination/numeric parameters are explicitly clamped via
    /// <see cref="Math.Clamp(int, int, int)"/>, <see cref="Math.Max(int, int)"/>, or <see cref="Math.Min(int, int)"/>.
    /// </summary>
    internal bool HasNumericClampingInHandler(
        MApiSecurityEndpointNode endpoint,
        IServiceProvider? serviceProvider)
    {
        ArgumentNullException.ThrowIfNull(endpoint);

        HashSet<MethodBase> visited = [];
        List<MethodInfo> roots = [];

        MethodInfo? actionMethod = ResolveControllerActionMethod(endpoint)
            ?? ResolveMinimalApiMethod(endpoint, serviceProvider);
        if (actionMethod is not null)
        {
            roots.Add(actionMethod);
        }

        if (!string.IsNullOrWhiteSpace(endpoint.Mediator?.RequestTypeName))
        {
            roots.AddRange(ResolveMediatorHandlerMethods(endpoint.Mediator.RequestTypeName, serviceProvider));
        }

        foreach (MethodInfo root in roots)
        {
            if (InspectMethodForMathClamping(root, depth: 0, visited, serviceProvider))
            {
                return true;
            }
        }

        return false;
    }

    private bool InspectMethodForMathClamping(
        MethodBase method,
        int depth,
        HashSet<MethodBase> visited,
        IServiceProvider? serviceProvider)
    {
        if (depth > 2 || !visited.Add(method))
        {
            return false;
        }

        AsyncStateMachineAttribute? asyncAttr = method.GetCustomAttribute<AsyncStateMachineAttribute>();
        if (asyncAttr?.StateMachineType is not null)
        {
            MethodInfo? moveNext = asyncAttr.StateMachineType.GetMethod(
                "MoveNext",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            if (moveNext is not null && InspectMethodForMathClamping(moveNext, depth, visited, serviceProvider))
            {
                return true;
            }
        }

        byte[]? il;
        try
        {
            il = method.GetMethodBody()?.GetILAsByteArray();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(
                ex,
                "[IlBranchSeedExtractor] Unable to inspect IL body for clamping in {Type}.{Method}: {Message}",
                method.DeclaringType?.FullName,
                method.Name,
                ex.Message);
            return false;
        }

        if (il is null || il.Length == 0)
        {
            return false;
        }

        Module module = method.Module;
        Type[] genericTypeArgs = method.DeclaringType is { IsGenericType: true } dt ? dt.GetGenericArguments() : [];
        Type[] genericMethodArgs = method is MethodInfo mi && mi.IsGenericMethod ? mi.GetGenericArguments() : [];
        Type? rootOwner = ResolveEnclosingNonStateMachineType(method.DeclaringType);

        int offset = 0;
        while (offset < il.Length)
        {
            byte op = il[offset++];
            if (op == 0xFE)
            {
                if (offset >= il.Length)
                {
                    break;
                }

                byte second = il[offset++];
                int extSize = GetTwoByteOperandSize(second);
                if (extSize < 0 || offset + extSize > il.Length)
                {
                    break;
                }

                offset += extSize;
                continue;
            }

            if (op is 0x28 or 0x6F) // call / callvirt
            {
                if (offset + 4 > il.Length)
                {
                    break;
                }

                int token = BinaryPrimitives.ReadInt32LittleEndian(il.AsSpan(offset, 4));
                offset += 4;

                MethodBase? callee = null;
                try
                {
                    callee = module.ResolveMethod(token, genericTypeArgs, genericMethodArgs);
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(
                        ex,
                        "[IlBranchSeedExtractor] Unable to resolve method token 0x{Token:X8} in {Type}.{Method}: {Message}",
                        token,
                        method.DeclaringType?.FullName,
                        method.Name,
                        ex.Message);
                    continue;
                }

                if (callee is null)
                {
                    continue;
                }

                if (callee.DeclaringType == typeof(Math)
                    && (string.Equals(callee.Name, nameof(Math.Clamp), StringComparison.Ordinal)
                        || string.Equals(callee.Name, nameof(Math.Max), StringComparison.Ordinal)
                        || string.Equals(callee.Name, nameof(Math.Min), StringComparison.Ordinal)))
                {
                    return true;
                }

                if (depth < 2)
                {
                    Type? calleeType = callee.DeclaringType;
                    if (calleeType is not null && calleeType == rootOwner)
                    {
                        if (InspectMethodForMathClamping(callee, depth + 1, visited, serviceProvider))
                        {
                            return true;
                        }
                    }
                    else if (calleeType is { IsInterface: true } && serviceProvider is not null && callee is MethodInfo ifaceMethod)
                    {
                        try
                        {
                            using IServiceScope scope = serviceProvider.CreateScope();
                            object? impl = scope.ServiceProvider.GetService(calleeType);
                            if (impl is not null)
                            {
                                InterfaceMapping map = impl.GetType().GetInterfaceMap(calleeType);
                                for (int i = 0; i < map.InterfaceMethods.Length; i++)
                                {
                                    if (map.InterfaceMethods[i] == ifaceMethod)
                                    {
                                        if (InspectMethodForMathClamping(map.TargetMethods[i], depth + 1, visited, serviceProvider))
                                        {
                                            return true;
                                        }

                                        break;
                                    }
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            // Best-effort DI resolution for pagination clamping inspection
                            _logger.LogDebug(
                                ex,
                                "[IlBranchSeedExtractor] Skipped DI interface clamping inspection for {Interface}: {Message}",
                                calleeType.FullName,
                                ex.Message);
                        }
                    }
                }

                continue;
            }

            if (op == 0x45) // switch
            {
                if (offset + 4 > il.Length)
                {
                    break;
                }

                uint count = BinaryPrimitives.ReadUInt32LittleEndian(il.AsSpan(offset, 4));
                offset += 4 + (int)(count * 4);
                continue;
            }

            int operandSize = GetSingleByteOperandSize(op);
            if (operandSize < 0 || offset + operandSize > il.Length)
            {
                break;
            }

            offset += operandSize;
        }

        return false;
    }

    /// <summary>
    /// Extracts IL branch seeds directly from a single <see cref="MethodInfo"/> (for example an inbound gRPC handler method).
    /// </summary>
    /// <param name="method">Target method to inspect.</param>
    /// <param name="endpointId">Optional diagnostic endpoint identifier.</param>
    /// <returns>The extracted <see cref="EndpointBranchSeedCorpus"/>.</returns>
    public EndpointBranchSeedCorpus ExtractFromMethod(MethodInfo method, string? endpointId = null)
    {
        ArgumentNullException.ThrowIfNull(method);

        HashSet<string> stringSeeds = new(StringComparer.Ordinal);
        HashSet<long> numericSeeds = [];
        HashSet<double> decimalSeeds = [];
        Dictionary<string, IReadOnlyList<string>> parsedEnumTypes = new(StringComparer.OrdinalIgnoreCase);
        HashSet<MethodBase> visitedMethods = [];

        InspectMethodGraph(method, depth: 0, visitedMethods, stringSeeds, numericSeeds, decimalSeeds, parsedEnumTypes);

        return new EndpointBranchSeedCorpus
        {
            EndpointId = string.IsNullOrWhiteSpace(endpointId) ? $"{method.DeclaringType?.Name}.{method.Name}" : endpointId,
            StringSeeds = stringSeeds.OrderBy(static s => s, StringComparer.Ordinal).Take(MaxStringSeedsPerEndpoint).ToList(),
            NumericSeeds = ExpandThresholdNeighbors(numericSeeds).Take(MaxNumericSeedsPerEndpoint).ToList(),
            DecimalSeeds = decimalSeeds.OrderBy(static d => d).Take(MaxDecimalSeedsPerEndpoint).ToList(),
            ParsedEnumTypes = parsedEnumTypes,
            InspectedMethodCount = visitedMethods.Count
        };
    }

    /// <summary>
    /// Extracts IL branch seeds for <paramref name="endpoint"/> by inspecting its controller action,
    /// any registered MediatR handler matching <see cref="MMediatorAuthMetadata.RequestTypeName"/>,
    /// async state machines, and request DTO enum declarations.
    /// </summary>
    /// <param name="endpoint">The scanned API endpoint node.</param>
    /// <param name="serviceProvider">Optional host service provider used to resolve MediatR handler implementations.</param>
    /// <returns>The extracted <see cref="EndpointBranchSeedCorpus"/>.</returns>
    public EndpointBranchSeedCorpus Extract(
        MApiSecurityEndpointNode endpoint,
        IServiceProvider? serviceProvider = null)
    {
        ArgumentNullException.ThrowIfNull(endpoint);

        HashSet<string> stringSeeds = new(StringComparer.Ordinal);
        HashSet<long> numericSeeds = [];
        HashSet<double> decimalSeeds = [];
        Dictionary<string, IReadOnlyList<string>> enumSeedsByField = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, IReadOnlyList<string>> parsedEnumTypes = new(StringComparer.OrdinalIgnoreCase);
        HashSet<MethodBase> visitedMethods = [];

        // 1. Inspect controller action method (MVC) or Minimal API delegate MethodInfo (EndpointDataSource)
        MethodInfo? actionMethod = ResolveControllerActionMethod(endpoint)
            ?? ResolveMinimalApiMethod(endpoint, serviceProvider);
        if (actionMethod is not null)
        {
            InspectMethodGraph(actionMethod, depth: 0, visitedMethods, stringSeeds, numericSeeds, decimalSeeds, parsedEnumTypes);
        }

        // 2. Inspect MediatR IRequestHandler<TRequest, TResponse>.Handle implementation (if present)
        if (!string.IsNullOrWhiteSpace(endpoint.Mediator?.RequestTypeName))
        {
            foreach (MethodInfo handlerMethod in ResolveMediatorHandlerMethods(endpoint.Mediator.RequestTypeName, serviceProvider))
            {
                InspectMethodGraph(handlerMethod, depth: 0, visitedMethods, stringSeeds, numericSeeds, decimalSeeds, parsedEnumTypes);
            }
        }

        // 3. Collect enum member names from request DTO and bound parameters
        CollectEnumSeeds(endpoint, enumSeedsByField);

        // 4. Expand interesting non-trivial numeric thresholds with boundary neighbors (v-1, v, v+1)
        List<long> orderedNumbers = ExpandThresholdNeighbors(numericSeeds)
            .Take(MaxNumericSeedsPerEndpoint)
            .ToList();

        List<string> orderedStrings = stringSeeds
            .OrderBy(static s => s, StringComparer.Ordinal)
            .Take(MaxStringSeedsPerEndpoint)
            .ToList();

        List<double> orderedDecimals = decimalSeeds
            .OrderBy(static d => d)
            .Take(MaxDecimalSeedsPerEndpoint)
            .ToList();

        return new EndpointBranchSeedCorpus
        {
            EndpointId = endpoint.EndpointId,
            StringSeeds = orderedStrings,
            NumericSeeds = orderedNumbers,
            DecimalSeeds = orderedDecimals,
            EnumSeedsByField = enumSeedsByField,
            ParsedEnumTypes = parsedEnumTypes,
            InspectedMethodCount = visitedMethods.Count
        };
    }

    private void InspectMethodGraph(
        MethodBase method,
        int depth,
        HashSet<MethodBase> visited,
        HashSet<string> stringSeeds,
        HashSet<long> numericSeeds,
        HashSet<double> decimalSeeds,
        Dictionary<string, IReadOnlyList<string>> parsedEnumTypes)
    {
        if (depth > MaxHelperCallDepth || !visited.Add(method))
        {
            return;
        }

        // Unwrap async state machine MoveNext() where the actual C# if/switch body lives.
        AsyncStateMachineAttribute? asyncAttr = method.GetCustomAttribute<AsyncStateMachineAttribute>();
        if (asyncAttr?.StateMachineType is not null)
        {
            MethodInfo? moveNext = asyncAttr.StateMachineType.GetMethod(
                "MoveNext",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            if (moveNext is not null)
            {
                InspectMethodGraph(moveNext, depth, visited, stringSeeds, numericSeeds, decimalSeeds, parsedEnumTypes);
            }
        }

        MethodBody? body;
        try
        {
            body = method.GetMethodBody();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(
                ex,
                "[IlBranchSeedExtractor] Unable to read IL body for {Type}.{Method}: {Message}",
                method.DeclaringType?.FullName,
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
        Type[] genericTypeArgs = method.DeclaringType is { IsGenericType: true } dt
            ? dt.GetGenericArguments()
            : [];
        Type[] genericMethodArgs = method is MethodInfo mi && mi.IsGenericMethod
            ? mi.GetGenericArguments()
            : [];

        List<MethodBase> calledHelpers = [];
        DecodeIlLiterals(
            il,
            module,
            genericTypeArgs,
            genericMethodArgs,
            method.DeclaringType,
            stringSeeds,
            numericSeeds,
            decimalSeeds,
            parsedEnumTypes,
            calledHelpers);

        if (depth < MaxHelperCallDepth)
        {
            foreach (MethodBase helper in calledHelpers)
            {
                InspectMethodGraph(helper, depth + 1, visited, stringSeeds, numericSeeds, decimalSeeds, parsedEnumTypes);
            }
        }
    }

    private void DecodeIlLiterals(
        byte[] il,
        Module module,
        Type[] genericTypeArgs,
        Type[] genericMethodArgs,
        Type? declaringType,
        HashSet<string> stringSeeds,
        HashSet<long> numericSeeds,
        HashSet<double> decimalSeeds,
        Dictionary<string, IReadOnlyList<string>> parsedEnumTypes,
        List<MethodBase> calledHelpers)
    {
        Type? rootOwnerType = ResolveEnclosingNonStateMachineType(declaringType);
        int offset = 0;

        while (offset < il.Length)
        {
            byte opcode = il[offset++];

            if (opcode == 0xFE)
            {
                if (offset >= il.Length)
                {
                    break;
                }

                byte second = il[offset++];
                int extSize = GetTwoByteOperandSize(second);
                if (extSize < 0 || offset + extSize > il.Length)
                {
                    break;
                }

                offset += extSize;
                continue;
            }

            switch (opcode)
            {
                // ldstr <metadataToken>
                case 0x72:
                    if (offset + 4 > il.Length)
                    {
                        return;
                    }

                    int strToken = BinaryPrimitives.ReadInt32LittleEndian(il.AsSpan(offset, 4));
                    offset += 4;
                    TryRecordStringToken(module, strToken, stringSeeds);
                    break;

                // ldc.i4.m1 .. ldc.i4.8 (only record non-trivial values >= 2 or -1 to avoid 0/1 boolean noise)
                case 0x15: // ldc.i4.m1
                    numericSeeds.Add(-1);
                    break;
                case 0x18: // ldc.i4.2
                case 0x19: // ldc.i4.3
                case 0x1A: // ldc.i4.4
                case 0x1B: // ldc.i4.5
                case 0x1C: // ldc.i4.6
                case 0x1D: // ldc.i4.7
                case 0x1E: // ldc.i4.8
                    numericSeeds.Add(opcode - 0x16);
                    break;

                // ldc.i4.s <int8>
                case 0x1F:
                    if (offset + 1 > il.Length)
                    {
                        return;
                    }

                    sbyte sVal = unchecked((sbyte)il[offset++]);
                    if (sVal is < 0 or >= 2)
                    {
                        numericSeeds.Add(sVal);
                    }

                    break;

                // ldc.i4 <int32>
                case 0x20:
                    if (offset + 4 > il.Length)
                    {
                        return;
                    }

                    int i32 = BinaryPrimitives.ReadInt32LittleEndian(il.AsSpan(offset, 4));
                    offset += 4;
                    if (i32 is < 0 or >= 2)
                    {
                        numericSeeds.Add(i32);
                    }

                    break;

                // ldc.i8 <int64>
                case 0x21:
                    if (offset + 8 > il.Length)
                    {
                        return;
                    }

                    long i64 = BinaryPrimitives.ReadInt64LittleEndian(il.AsSpan(offset, 8));
                    offset += 8;
                    if (i64 is < 0 or >= 2)
                    {
                        numericSeeds.Add(i64);
                    }

                    break;

                // ldc.r4 <float32>
                case 0x22:
                    if (offset + 4 > il.Length)
                    {
                        return;
                    }

                    float f32 = BinaryPrimitives.ReadSingleLittleEndian(il.AsSpan(offset, 4));
                    offset += 4;
                    if (float.IsFinite(f32))
                    {
                        decimalSeeds.Add(f32);
                    }

                    break;

                // ldc.r8 <float64>
                case 0x23:
                    if (offset + 8 > il.Length)
                    {
                        return;
                    }

                    double f64 = BinaryPrimitives.ReadDoubleLittleEndian(il.AsSpan(offset, 8));
                    offset += 8;
                    if (double.IsFinite(f64))
                    {
                        decimalSeeds.Add(f64);
                    }

                    break;

                // call (0x28) / callvirt (0x6F) — follow same-owner helper methods
                case 0x28:
                case 0x6F:
                    if (offset + 4 > il.Length)
                    {
                        return;
                    }

                    int methodToken = BinaryPrimitives.ReadInt32LittleEndian(il.AsSpan(offset, 4));
                    offset += 4;
                    TryRecordHelperMethod(module, methodToken, genericTypeArgs, genericMethodArgs, rootOwnerType, stringSeeds, parsedEnumTypes, calledHelpers);
                    break;

                // switch <uint32 count> <count * int32>
                case 0x45:
                    if (offset + 4 > il.Length)
                    {
                        return;
                    }

                    uint jumpCount = BinaryPrimitives.ReadUInt32LittleEndian(il.AsSpan(offset, 4));
                    offset += 4;
                    long jumpBytes = (long)jumpCount * 4L;
                    if (jumpBytes < 0 || offset + jumpBytes > il.Length)
                    {
                        return;
                    }

                    offset += (int)jumpBytes;
                    break;

                default:
                    int operandSize = GetSingleByteOperandSize(opcode);
                    if (operandSize < 0 || offset + operandSize > il.Length)
                    {
                        return;
                    }

                    offset += operandSize;
                    break;
            }
        }
    }

    private void TryRecordStringToken(Module module, int metadataToken, HashSet<string> stringSeeds)
    {
        try
        {
            string literal = module.ResolveString(metadataToken);
            if (IsUsefulBranchString(literal))
            {
                stringSeeds.Add(literal);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(
                ex,
                "[IlBranchSeedExtractor] Failed to resolve string token 0x{Token:X8}: {Message}",
                metadataToken,
                ex.Message);
        }
    }

    private void TryRecordHelperMethod(
        Module module,
        int metadataToken,
        Type[] genericTypeArgs,
        Type[] genericMethodArgs,
        Type? rootOwnerType,
        HashSet<string> stringSeeds,
        Dictionary<string, IReadOnlyList<string>> parsedEnumTypes,
        List<MethodBase> calledHelpers)
    {
        try
        {
            MethodBase? resolved = module.ResolveMethod(metadataToken, genericTypeArgs, genericMethodArgs);
            if (resolved is null || resolved.DeclaringType is null)
            {
                return;
            }

            // Capture enum types dynamically parsed via Enum.TryParse<TEnum> / Enum.Parse<TEnum>
            if (resolved.IsGenericMethod)
            {
                foreach (Type genericArg in resolved.GetGenericArguments())
                {
                    if (genericArg.IsEnum)
                    {
                        string[] names = Enum.GetNames(genericArg);
                        if (names.Length > 0)
                        {
                            parsedEnumTypes[genericArg.Name] = names;
                            foreach (string enumName in names)
                            {
                                stringSeeds.Add(enumName);
                            }
                        }
                    }
                }
            }

            if (rootOwnerType is not null
                && (resolved.DeclaringType == rootOwnerType
                    || resolved.DeclaringType.DeclaringType == rootOwnerType))
            {
                calledHelpers.Add(resolved);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(
                ex,
                "[IlBranchSeedExtractor] Skipping unresolvable helper token 0x{Token:X8}: {Message}",
                metadataToken,
                ex.Message);
        }
    }

    private static bool IsUsefulBranchString(string? literal)
    {
        if (string.IsNullOrWhiteSpace(literal))
        {
            return false;
        }

        string trimmed = literal.Trim();
        if (trimmed.Length < 2 || trimmed.Length > 48)
        {
            return false;
        }

        if (NoiseStringLiterals.Contains(trimmed))
        {
            return false;
        }

        if (trimmed.Contains('\n', StringComparison.Ordinal)
            || trimmed.Contains('\r', StringComparison.Ordinal)
            || trimmed.StartsWith('[')
            || trimmed.StartsWith('/'))
        {
            return false;
        }

        foreach (string noise in IgnoredStringSubstrings)
        {
            if (trimmed.Contains(noise, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        // Reject long sentence-like error messages (more than 2 spaces typically indicates human prose, not a branch token)
        int spaceCount = 0;
        foreach (char ch in trimmed)
        {
            if (ch == ' ' && ++spaceCount > 2)
            {
                return false;
            }
        }

        return true;
    }

    private static IEnumerable<long> ExpandThresholdNeighbors(HashSet<long> rawNumbers)
    {
        HashSet<long> expanded = [];
        foreach (long value in rawNumbers)
        {
            expanded.Add(value);
            if (value > long.MinValue + 1 && Math.Abs(value) >= 5)
            {
                expanded.Add(value - 1);
            }

            if (value < long.MaxValue - 1 && Math.Abs(value) >= 5)
            {
                expanded.Add(value + 1);
            }
        }

        return expanded.OrderBy(static v => v);
    }

    private static MethodInfo? ResolveControllerActionMethod(MApiSecurityEndpointNode endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint.Transport.ControllerTypeName)
            || string.IsNullOrWhiteSpace(endpoint.Transport.ActionMethodName))
        {
            return null;
        }

        Type? controllerType = ResolveTypeByFullName(endpoint.Transport.ControllerTypeName);
        if (controllerType is null)
        {
            return null;
        }

        return controllerType
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .FirstOrDefault(m => string.Equals(m.Name, endpoint.Transport.ActionMethodName, StringComparison.Ordinal))
            ?? controllerType
                .GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .FirstOrDefault(m => string.Equals(m.Name, endpoint.Transport.ActionMethodName, StringComparison.Ordinal));
    }

    private static MethodInfo? ResolveMinimalApiMethod(
        MApiSecurityEndpointNode endpoint,
        IServiceProvider? serviceProvider)
    {
        if (serviceProvider is null)
        {
            return null;
        }

        string targetRoute = (endpoint.Transport.RouteTemplate ?? string.Empty).Trim('/');
        string targetVerb = (endpoint.Transport.HttpMethod ?? "GET").Trim().ToUpperInvariant();

        foreach (EndpointDataSource dataSource in serviceProvider.GetServices<EndpointDataSource>())
        {
            foreach (Endpoint ep in dataSource.Endpoints)
            {
                if (ep is not RouteEndpoint routeEp)
                {
                    continue;
                }

                string rawPattern = (routeEp.RoutePattern.RawText ?? string.Empty).Trim('/');
                if (!string.Equals(rawPattern, targetRoute, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                HttpMethodMetadata? httpMeta = routeEp.Metadata.GetMetadata<HttpMethodMetadata>();
                if (httpMeta is not null
                    && !httpMeta.HttpMethods.Any(m => string.Equals(m, targetVerb, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                MethodInfo? handlerMethod = routeEp.Metadata.GetMetadata<MethodInfo>();
                if (handlerMethod is not null)
                {
                    return handlerMethod;
                }
            }
        }

        return null;
    }

    private IEnumerable<MethodInfo> ResolveMediatorHandlerMethods(string requestTypeName, IServiceProvider? serviceProvider)
    {
        Type? requestType = ResolveTypeByFullName(requestTypeName);
        if (requestType is null)
        {
            yield break;
        }

        HashSet<Type> handlerTypes = [];

        // Scan loaded assemblies for IRequestHandler<TRequest, ...> or IMCommandHandler/IMQueryHandler implementations
        foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (assembly.IsDynamic)
            {
                continue;
            }

            Type[] types;
            try
            {
                types = assembly.GetTypes();
            }
            catch (ReflectionTypeLoadException ex)
            {
                types = ex.Types.Where(static t => t is not null).Cast<Type>().ToArray();
            }
            catch (Exception ex)
            {
                _logger.LogDebug(
                    ex,
                    "[IlBranchSeedExtractor] Failed scanning assembly '{Assembly}' for handler '{RequestType}': {Message}",
                    assembly.FullName,
                    requestTypeName,
                    ex.Message);
                continue;
            }

            foreach (Type candidate in types)
            {
                if (!candidate.IsClass || candidate.IsAbstract || candidate.IsGenericTypeDefinition)
                {
                    continue;
                }

                bool handlesRequest = candidate.GetInterfaces().Any(iface =>
                    iface.IsGenericType
                    && (iface.Name.StartsWith("IRequestHandler`", StringComparison.Ordinal)
                        || iface.Name.StartsWith("IMCommandHandler`", StringComparison.Ordinal)
                        || iface.Name.StartsWith("IMQueryHandler`", StringComparison.Ordinal))
                    && iface.GetGenericArguments()[0] == requestType);

                if (handlesRequest)
                {
                    handlerTypes.Add(candidate);
                }
            }
        }

        foreach (Type handlerType in handlerTypes)
        {
            MethodInfo? handleMethod = handlerType
                .GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .FirstOrDefault(m =>
                    (string.Equals(m.Name, "Handle", StringComparison.Ordinal)
                        || string.Equals(m.Name, "HandleAsync", StringComparison.Ordinal))
                    && m.GetParameters().Length >= 1
                    && m.GetParameters()[0].ParameterType == requestType);

            if (handleMethod is not null)
            {
                yield return handleMethod;
            }
        }

        _ = serviceProvider;
    }

    private static void CollectEnumSeeds(
        MApiSecurityEndpointNode endpoint,
        Dictionary<string, IReadOnlyList<string>> enumSeedsByField)
    {
        foreach (MApiParameterDescriptor param in endpoint.Transport.Parameters)
        {
            Type? paramType = ResolveTypeByFullName(param.TypeName);
            if (paramType is null)
            {
                continue;
            }

            Type unwrapped = Nullable.GetUnderlyingType(paramType) ?? paramType;
            if (unwrapped.IsEnum)
            {
                enumSeedsByField[param.Name] = Enum.GetNames(unwrapped);
            }
        }

        if (!string.IsNullOrWhiteSpace(endpoint.Transport.RequestBodyTypeName))
        {
            Type? bodyType = ResolveTypeByFullName(endpoint.Transport.RequestBodyTypeName);
            if (bodyType is not null)
            {
                foreach (PropertyInfo prop in bodyType.GetProperties(BindingFlags.Public | BindingFlags.Instance))
                {
                    Type unwrapped = Nullable.GetUnderlyingType(prop.PropertyType) ?? prop.PropertyType;
                    if (unwrapped.IsEnum)
                    {
                        enumSeedsByField[prop.Name] = Enum.GetNames(unwrapped);
                    }
                }
            }
        }
    }

    private static Type? ResolveEnclosingNonStateMachineType(Type? type)
    {
        Type? current = type;
        while (current is not null
            && current.IsNested
            && current.GetCustomAttribute<CompilerGeneratedAttribute>() is not null)
        {
            current = current.DeclaringType;
        }

        return current;
    }

    internal static Type? ResolveTypeByFullName(string? typeName)
    {
        if (string.IsNullOrWhiteSpace(typeName))
        {
            return null;
        }

        Type? direct = Type.GetType(typeName, throwOnError: false);
        if (direct is not null)
        {
            return direct;
        }

        foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (assembly.IsDynamic)
            {
                continue;
            }

            Type? candidate = assembly.GetType(typeName, throwOnError: false);
            if (candidate is not null)
            {
                return candidate;
            }
        }

        return null;
    }

    /// <summary>
    /// Returns the operand byte length for standard ECMA-335 single-byte CIL opcodes (excluding 0x45 switch and 0xFE prefix).
    /// </summary>
    private static int GetSingleByteOperandSize(byte opcode)
    {
        return opcode switch
        {
            // 0-byte operands
            <= 0x0D => 0, // nop, break, ldarg.0..3, ldloc.0..3, stloc.0..3
            >= 0x14 and <= 0x1E => 0, // ldnull, ldc.i4.m1..8
            0x25 or 0x26 or 0x2A => 0, // dup, pop, ret
            >= 0x46 and <= 0x6E => 0, // ldind.*, stind.*, arithmetic/bitwise/conversion
            0x76 => 0, // conv.r.un
            0x7A => 0, // throw
            >= 0x82 and <= 0x8B => 0, // conv.ovf.*
            0x8E => 0, // ldlen
            >= 0x90 and <= 0xA2 => 0, // ldelem.*, stelem.*
            >= 0xB3 and <= 0xC3 => 0, // conv.ovf.*.un, ckfinite
            >= 0xD1 and <= 0xDC => 0, // conv.u2..endfinally

            // 1-byte operands (short inline var / short branch / ldc.i4.s)
            >= 0x0E and <= 0x13 => 1, // ldarg.s..stloc.s
            0x1F => 1, // ldc.i4.s
            >= 0x2B and <= 0x37 => 1, // br.s..blt.un.s
            0xDE => 1, // leave.s

            // 8-byte operands
            0x21 or 0x23 => 8, // ldc.i8, ldc.r8

            // 4-byte operands (inline I, R, BrTarget, Method, Field, Type, Sig, Tok, String)
            0x20 or 0x22 => 4, // ldc.i4, ldc.r4
            0x27 or 0x28 or 0x29 => 4, // jmp, call, calli
            >= 0x38 and <= 0x44 => 4, // br..blt.un
            0x6F or 0x70 or 0x71 or 0x72 or 0x73 or 0x74 or 0x75 => 4, // callvirt..isinst
            0x79 => 4, // unbox
            >= 0x7B and <= 0x81 => 4, // ldfld..stobj
            0x8C or 0x8D or 0x8F => 4, // box, newarr, ldelema
            0xA3 or 0xA4 or 0xA5 => 4, // ldelem, stelem, unbox.any
            0xC6 => 4, // mkrefany
            0xD0 => 4, // ldtoken
            0xDD => 4, // leave

            _ => -1
        };
    }

    /// <summary>
    /// Returns the operand byte length for ECMA-335 two-byte (0xFE-prefixed) CIL opcodes.
    /// </summary>
    private static int GetTwoByteOperandSize(byte secondByte)
    {
        return secondByte switch
        {
            <= 0x05 => 0, // arglist, ceq, cgt, cgt.un, clt, clt.un
            0x06 or 0x07 => 4, // ldftn, ldvirtftn
            >= 0x09 and <= 0x0E => 2, // ldarg, ldarga, starg, ldloc, ldloca, stloc
            0x0F => 0, // localloc
            0x11 => 0, // endfilter
            0x12 => 1, // unaligned.
            0x13 or 0x14 => 0, // volatile., tail.
            0x15 or 0x16 => 4, // initobj, constrained.
            0x17 or 0x18 => 0, // cpblk, initblk
            0x19 => 1, // no.
            0x1A => 0, // rethrow
            0x1C => 4, // sizeof
            0x1D or 0x1E => 0, // refanytype, readonly.
            _ => -1
        };
    }
}
