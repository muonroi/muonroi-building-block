namespace Muonroi.Mapper.SourceGenerators;

/// <summary>
/// Incremental Roslyn source generator that discovers <c>[MMapper]</c>-decorated <see langword="partial"/> classes
/// and emits zero-reflection, NativeAOT-compatible object mapping implementations for their <see langword="partial"/> methods.
/// </summary>
[Generator]
public sealed class MMapperGenerator : IIncrementalGenerator
{
    private const string MapperAttributeMetadataName = "Muonroi.Mapper.MMapperAttribute";
    private const string MapIgnoreAttributeMetadataName = "Muonroi.Mapper.MMapIgnoreAttribute";
    private const string MapPropertyAttributeMetadataName = "Muonroi.Mapper.MMapPropertyAttribute";

    private static readonly SymbolDisplayFormat FullyQualifiedNullableFormat =
        SymbolDisplayFormat.FullyQualifiedFormat.WithMiscellaneousOptions(
            SymbolDisplayFormat.FullyQualifiedFormat.MiscellaneousOptions
            | SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

    /// <inheritdoc/>
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        IncrementalValuesProvider<MapperClassModel?> mapperClasses = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                MapperAttributeMetadataName,
                predicate: static (node, _) => node is ClassDeclarationSyntax,
                transform: static (ctx, ct) => TransformClass(ctx, ct))
            .Where(static model => model is not null);

        context.RegisterSourceOutput(mapperClasses, static (spc, model) =>
        {
            if (model is not null)
            {
                EmitMapperClass(spc, model);
            }
        });
    }

    private static MapperClassModel? TransformClass(GeneratorAttributeSyntaxContext ctx, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        if (ctx.TargetSymbol is not INamedTypeSymbol classSymbol)
        {
            return null;
        }

        if (ctx.TargetNode is not ClassDeclarationSyntax classDecl || !HasPartialModifier(classDecl))
        {
            return null;
        }

        if (ctx.SemanticModel.Compilation is not CSharpCompilation csharpCompilation)
        {
            return null;
        }

        List<IMethodSymbol> candidateMethods = new List<IMethodSymbol>();
        foreach (ISymbol member in classSymbol.GetMembers())
        {
            if (member is IMethodSymbol method
                && method.IsPartialDefinition
                && method.PartialImplementationPart is null
                && !method.ReturnsVoid
                && method.Parameters.Length == 1
                && method.TypeParameters.Length == 0)
            {
                candidateMethods.Add(method);
            }
        }

        if (candidateMethods.Count == 0)
        {
            return null;
        }

        List<NestedMethodEntry> nestedMethods = new List<NestedMethodEntry>(candidateMethods.Count);
        foreach (IMethodSymbol method in candidateMethods)
        {
            ITypeSymbol srcType = StripAllNullability(method.Parameters[0].Type);
            ITypeSymbol dstType = StripAllNullability(method.ReturnType);
            nestedMethods.Add(new NestedMethodEntry(srcType, dstType, method.Name, method.IsStatic));
        }

        ImmutableArray<MapperMethodModel>.Builder methodModels = ImmutableArray.CreateBuilder<MapperMethodModel>(candidateMethods.Count);
        foreach (IMethodSymbol method in candidateMethods)
        {
            ct.ThrowIfCancellationRequested();
            MapperMethodModel methodModel = BuildMethodModel(method, nestedMethods, csharpCompilation);
            methodModels.Add(methodModel);
        }

        string ns = classSymbol.ContainingNamespace is { IsGlobalNamespace: false } containingNs
            ? containingNs.ToDisplayString()
            : string.Empty;

        ImmutableArray<string> enclosingHeaders = CollectEnclosingTypeHeaders(classSymbol);
        string hintName = BuildHintName(classSymbol);

        return new MapperClassModel(
            HintName: hintName,
            Namespace: ns,
            EnclosingTypeHeaders: new EquatableArray<string>(enclosingHeaders),
            Methods: new EquatableArray<MapperMethodModel>(methodModels.ToImmutable()));
    }

    private static MapperMethodModel BuildMethodModel(
        IMethodSymbol method,
        List<NestedMethodEntry> nestedMethods,
        CSharpCompilation compilation)
    {
        IParameterSymbol sourceParam = method.Parameters[0];
        ITypeSymbol sourceType = sourceParam.Type;
        ITypeSymbol destType = method.ReturnType;
        string paramName = EscapeIdentifier(sourceParam.Name);

        Dictionary<string, string> explicitPropertyMap = ReadExplicitPropertyMappings(method);
        Dictionary<string, IPropertySymbol> sourcePropsExact = new Dictionary<string, IPropertySymbol>(StringComparer.Ordinal);
        Dictionary<string, IPropertySymbol> sourcePropsIgnoreCase = new Dictionary<string, IPropertySymbol>(StringComparer.OrdinalIgnoreCase);

        foreach (IPropertySymbol prop in GetReadablePublicProperties(sourceType))
        {
            if (!sourcePropsExact.ContainsKey(prop.Name))
            {
                sourcePropsExact[prop.Name] = prop;
            }

            if (!sourcePropsIgnoreCase.ContainsKey(prop.Name))
            {
                sourcePropsIgnoreCase[prop.Name] = prop;
            }
        }

        ImmutableArray<string>.Builder preambleStatements = ImmutableArray.CreateBuilder<string>();
        ImmutableArray<PropertyAssignmentModel>.Builder assignments = ImmutableArray.CreateBuilder<PropertyAssignmentModel>();

        foreach (IPropertySymbol destProp in GetWritablePublicProperties(destType))
        {
            if (HasMapIgnoreAttribute(destProp))
            {
                continue;
            }

            IPropertySymbol? sourceProp = ResolveSourceProperty(
                destProp.Name,
                explicitPropertyMap,
                sourcePropsExact,
                sourcePropsIgnoreCase);

            if (sourceProp is null)
            {
                continue;
            }

            string sourceAccess = paramName + "." + EscapeIdentifier(sourceProp.Name);
            string destPropIdentifier = EscapeIdentifier(destProp.Name);

            // 1. Direct nested mapper method on the same [MMapper] class
            string? directNested = TryBuildNestedExpression(
                sourceProp.Type,
                destProp.Type,
                sourceAccess,
                nestedMethods,
                method.IsStatic);

            if (directNested is not null)
            {
                assignments.Add(new PropertyAssignmentModel(destPropIdentifier, directNested));
                continue;
            }

            // 2. Collection mapping (List<T>, IReadOnlyList<T>, IEnumerable<T>, T[])
            if (TryBuildCollectionMapping(
                    sourceProp.Type,
                    destProp.Type,
                    sourceAccess,
                    destProp.Name,
                    compilation,
                    nestedMethods,
                    method.IsStatic,
                    out string? collectionPreamble,
                    out string? collectionLocalVar))
            {
                if (collectionPreamble is not null && collectionLocalVar is not null)
                {
                    preambleStatements.Add(collectionPreamble);
                    assignments.Add(new PropertyAssignmentModel(destPropIdentifier, collectionLocalVar));
                }

                continue;
            }

            // 3. Scalar / primitive / nullable / enum / implicit conversion mapping
            string? scalarExpr = TryBuildScalarExpression(
                sourceProp.Type,
                destProp.Type,
                sourceAccess,
                compilation,
                nestedMethods,
                method.IsStatic);

            if (scalarExpr is not null)
            {
                assignments.Add(new PropertyAssignmentModel(destPropIdentifier, scalarExpr));
            }
        }

        bool needsNullCheck = sourceType.IsReferenceType
            || IsNullableValueType(sourceType, out _);

        string destNewTypeName = StripReferenceNullability(destType)
            .ToDisplayString(FullyQualifiedNullableFormat);

        return new MapperMethodModel(
            Accessibility: FormatAccessibility(method.DeclaredAccessibility),
            IsStatic: method.IsStatic,
            MethodName: EscapeIdentifier(method.Name),
            ReturnTypeName: destType.ToDisplayString(FullyQualifiedNullableFormat),
            DestinationNewTypeName: destNewTypeName,
            SourceTypeName: sourceType.ToDisplayString(FullyQualifiedNullableFormat),
            ParameterName: paramName,
            NeedsNullCheck: needsNullCheck,
            PreambleStatements: new EquatableArray<string>(preambleStatements.ToImmutable()),
            Assignments: new EquatableArray<PropertyAssignmentModel>(assignments.ToImmutable()));
    }

    private static string? TryBuildNestedExpression(
        ITypeSymbol srcType,
        ITypeSymbol dstType,
        string srcAccess,
        List<NestedMethodEntry> nestedMethods,
        bool callerIsStatic)
    {
        string? nestedMethodName = FindNestedMethod(srcType, dstType, nestedMethods, callerIsStatic);
        if (nestedMethodName is null)
        {
            return null;
        }

        string safeMethodName = EscapeIdentifier(nestedMethodName);

        if (srcType.IsReferenceType)
        {
            if (dstType.NullableAnnotation == NullableAnnotation.Annotated)
            {
                return $"{srcAccess} is null ? null : {safeMethodName}({srcAccess})";
            }

            return $"{srcAccess} is null ? default! : {safeMethodName}({srcAccess})";
        }

        if (IsNullableValueType(srcType, out _))
        {
            if (IsNullableValueType(dstType, out _))
            {
                return $"{srcAccess}.HasValue ? {safeMethodName}({srcAccess}.Value) : null";
            }

            return $"{srcAccess}.HasValue ? {safeMethodName}({srcAccess}.Value) : default";
        }

        return $"{safeMethodName}({srcAccess})";
    }

    private static bool TryBuildCollectionMapping(
        ITypeSymbol srcType,
        ITypeSymbol dstType,
        string srcAccess,
        string destPropRawName,
        CSharpCompilation compilation,
        List<NestedMethodEntry> nestedMethods,
        bool callerIsStatic,
        out string? preambleCode,
        out string? localVarName)
    {
        preambleCode = null;
        localVarName = null;

        if (!TryGetCollectionInfo(srcType, allowAnyEnumerable: true, out ITypeSymbol? srcElem, out _, out SourceCountKind srcCountKind)
            || srcElem is null)
        {
            return false;
        }

        if (!TryGetCollectionInfo(dstType, allowAnyEnumerable: false, out ITypeSymbol? dstElem, out CollectionKind dstKind, out _)
            || dstElem is null)
        {
            return false;
        }

        string suffix = SanitizeIdentifier(destPropRawName);
        string srcVar = "__src_" + suffix;
        string mappedVar = "__mapped_" + suffix;
        string itemVar = "__item_" + suffix;
        string idxVar = "__i_" + suffix;
        string listVar = "__list_" + suffix;

        string? elemExpr = TryBuildScalarExpression(
            srcElem,
            dstElem,
            itemVar,
            compilation,
            nestedMethods,
            callerIsStatic);

        if (elemExpr is null)
        {
            return false;
        }

        bool dstIsNullable = dstType.NullableAnnotation == NullableAnnotation.Annotated;
        bool srcIsReference = srcType.IsReferenceType;
        string dstElemTypeName = dstElem.ToDisplayString(FullyQualifiedNullableFormat);
        bool dstElemIsArray = dstElem is IArrayTypeSymbol;

        StringBuilder sb = new StringBuilder();
        sb.Append("var ").Append(srcVar).Append(" = ").Append(srcAccess).AppendLine(";");

        if (dstKind == CollectionKind.Array)
        {
            string localType = dstElemTypeName + "[]" + (dstIsNullable ? "?" : string.Empty);
            sb.Append(localType).Append(' ').Append(mappedVar).AppendLine(";");

            if (srcIsReference)
            {
                sb.Append("if (").Append(srcVar).AppendLine(" is null)");
                sb.AppendLine("{");
                if (dstIsNullable)
                {
                    sb.Append("    ").Append(mappedVar).AppendLine(" = null;");
                }
                else
                {
                    sb.Append("    ").Append(mappedVar).Append(" = global::System.Array.Empty<").Append(dstElemTypeName).AppendLine(">();");
                }

                sb.AppendLine("}");
                sb.AppendLine("else");
                sb.AppendLine("{");
                AppendArrayPopulateBody(sb, "    ", srcVar, mappedVar, itemVar, idxVar, listVar, dstElemTypeName, dstElemIsArray, srcCountKind, elemExpr);
                sb.AppendLine("}");
            }
            else
            {
                AppendArrayPopulateBody(sb, string.Empty, srcVar, mappedVar, itemVar, idxVar, listVar, dstElemTypeName, dstElemIsArray, srcCountKind, elemExpr);
            }
        }
        else
        {
            string listType = "global::System.Collections.Generic.List<" + dstElemTypeName + ">";
            string localType = listType + (dstIsNullable ? "?" : string.Empty);
            sb.Append(localType).Append(' ').Append(mappedVar).AppendLine(";");

            if (srcIsReference)
            {
                sb.Append("if (").Append(srcVar).AppendLine(" is null)");
                sb.AppendLine("{");
                if (dstIsNullable)
                {
                    sb.Append("    ").Append(mappedVar).AppendLine(" = null;");
                }
                else
                {
                    sb.Append("    ").Append(mappedVar).Append(" = new ").Append(listType).AppendLine("();");
                }

                sb.AppendLine("}");
                sb.AppendLine("else");
                sb.AppendLine("{");
                AppendListPopulateBody(sb, "    ", srcVar, mappedVar, itemVar, idxVar, listType, srcCountKind, elemExpr);
                sb.AppendLine("}");
            }
            else
            {
                AppendListPopulateBody(sb, string.Empty, srcVar, mappedVar, itemVar, idxVar, listType, srcCountKind, elemExpr);
            }
        }

        preambleCode = sb.ToString().TrimEnd();
        localVarName = mappedVar;
        return true;
    }

    private static void AppendArrayPopulateBody(
        StringBuilder sb,
        string indent,
        string srcVar,
        string mappedVar,
        string itemVar,
        string idxVar,
        string listVar,
        string dstElemTypeName,
        bool dstElemIsArray,
        SourceCountKind srcCountKind,
        string elemExpr)
    {
        if (!dstElemIsArray && (srcCountKind == SourceCountKind.ArrayLength || srcCountKind == SourceCountKind.ListCountIndexable))
        {
            string lenExpr = srcCountKind == SourceCountKind.ArrayLength
                ? srcVar + ".Length"
                : srcVar + ".Count";

            sb.Append(indent).Append(mappedVar).Append(" = new ").Append(dstElemTypeName).Append('[').Append(lenExpr).AppendLine("];");
            sb.Append(indent).Append("for (int ").Append(idxVar).Append(" = 0; ").Append(idxVar).Append(" < ").Append(lenExpr).Append("; ").Append(idxVar).AppendLine("++)");
            sb.Append(indent).AppendLine("{");
            sb.Append(indent).Append("    var ").Append(itemVar).Append(" = ").Append(srcVar).Append('[').Append(idxVar).AppendLine("];");
            sb.Append(indent).Append("    ").Append(mappedVar).Append('[').Append(idxVar).Append("] = ").Append(elemExpr).AppendLine(";");
            sb.Append(indent).AppendLine("}");
        }
        else
        {
            string capacity = srcCountKind switch
            {
                SourceCountKind.ArrayLength => srcVar + ".Length",
                SourceCountKind.ListCountIndexable => srcVar + ".Count",
                SourceCountKind.CollectionCount => srcVar + ".Count",
                _ => string.Empty
            };

            sb.Append(indent).Append("var ").Append(listVar).Append(" = new global::System.Collections.Generic.List<").Append(dstElemTypeName).Append(">(").Append(capacity).AppendLine(");");
            sb.Append(indent).Append("foreach (var ").Append(itemVar).Append(" in ").Append(srcVar).AppendLine(")");
            sb.Append(indent).AppendLine("{");
            sb.Append(indent).Append("    ").Append(listVar).Append(".Add(").Append(elemExpr).AppendLine(");");
            sb.Append(indent).AppendLine("}");
            sb.Append(indent).Append(mappedVar).Append(" = ").Append(listVar).AppendLine(".ToArray();");
        }
    }

    private static void AppendListPopulateBody(
        StringBuilder sb,
        string indent,
        string srcVar,
        string mappedVar,
        string itemVar,
        string idxVar,
        string listType,
        SourceCountKind srcCountKind,
        string elemExpr)
    {
        if (srcCountKind == SourceCountKind.ArrayLength || srcCountKind == SourceCountKind.ListCountIndexable)
        {
            string lenExpr = srcCountKind == SourceCountKind.ArrayLength
                ? srcVar + ".Length"
                : srcVar + ".Count";

            sb.Append(indent).Append(mappedVar).Append(" = new ").Append(listType).Append('(').Append(lenExpr).AppendLine(");");
            sb.Append(indent).Append("for (int ").Append(idxVar).Append(" = 0; ").Append(idxVar).Append(" < ").Append(lenExpr).Append("; ").Append(idxVar).AppendLine("++)");
            sb.Append(indent).AppendLine("{");
            sb.Append(indent).Append("    var ").Append(itemVar).Append(" = ").Append(srcVar).Append('[').Append(idxVar).AppendLine("];");
            sb.Append(indent).Append("    ").Append(mappedVar).Append(".Add(").Append(elemExpr).AppendLine(");");
            sb.Append(indent).AppendLine("}");
        }
        else
        {
            string capacity = srcCountKind == SourceCountKind.CollectionCount
                ? srcVar + ".Count"
                : string.Empty;

            sb.Append(indent).Append(mappedVar).Append(" = new ").Append(listType).Append('(').Append(capacity).AppendLine(");");
            sb.Append(indent).Append("foreach (var ").Append(itemVar).Append(" in ").Append(srcVar).AppendLine(")");
            sb.Append(indent).AppendLine("{");
            sb.Append(indent).Append("    ").Append(mappedVar).Append(".Add(").Append(elemExpr).AppendLine(");");
            sb.Append(indent).AppendLine("}");
        }
    }

    private static string? TryBuildScalarExpression(
        ITypeSymbol srcType,
        ITypeSymbol dstType,
        string srcAccess,
        CSharpCompilation compilation,
        List<NestedMethodEntry> nestedMethods,
        bool callerIsStatic)
    {
        // 1. Nullable value type T? -> T
        if (IsNullableValueType(srcType, out ITypeSymbol srcUnderlying))
        {
            if (!IsNullableValueType(dstType, out _)
                && SymbolEqualityComparer.Default.Equals(srcUnderlying, dstType))
            {
                return $"{srcAccess} ?? default";
            }

            if (srcUnderlying.TypeKind == TypeKind.Enum)
            {
                if (dstType.SpecialType == SpecialType.System_String)
                {
                    return dstType.NullableAnnotation == NullableAnnotation.Annotated
                        ? $"{srcAccess}?.ToString()"
                        : $"{srcAccess}?.ToString() ?? string.Empty";
                }

                if (dstType.SpecialType == SpecialType.System_Int32)
                {
                    return $"{srcAccess}.HasValue ? (int){srcAccess}.Value : default";
                }

                if (IsNullableValueType(dstType, out ITypeSymbol dstIntUnder)
                    && dstIntUnder.SpecialType == SpecialType.System_Int32)
                {
                    return $"{srcAccess}.HasValue ? (int?){srcAccess}.Value : null";
                }
            }
        }

        // 2. Enum -> string / int / int?
        if (srcType.TypeKind == TypeKind.Enum)
        {
            if (dstType.SpecialType == SpecialType.System_String)
            {
                return $"{srcAccess}.ToString()";
            }

            if (dstType.SpecialType == SpecialType.System_Int32)
            {
                return $"(int){srcAccess}";
            }

            if (IsNullableValueType(dstType, out ITypeSymbol dstEnumIntUnder)
                && dstEnumIntUnder.SpecialType == SpecialType.System_Int32)
            {
                return $"(int?){srcAccess}";
            }
        }

        // 3. Nested mapper method on same [MMapper] class
        string? nestedExpr = TryBuildNestedExpression(srcType, dstType, srcAccess, nestedMethods, callerIsStatic);
        if (nestedExpr is not null)
        {
            return nestedExpr;
        }

        // 4. Identical underlying types
        ITypeSymbol srcNonNullRef = StripReferenceNullability(srcType);
        ITypeSymbol dstNonNullRef = StripReferenceNullability(dstType);
        if (SymbolEqualityComparer.Default.Equals(srcNonNullRef, dstNonNullRef))
        {
            return ApplyNullableRefCoalesceIfNeeded(srcType, dstType, srcAccess);
        }

        // 5. Implicit conversion (e.g., int -> long, int -> int?, derived -> base)
        Conversion conversion = compilation.ClassifyConversion(srcType, dstType);
        if (conversion.Exists && conversion.IsImplicit)
        {
            return ApplyNullableRefCoalesceIfNeeded(srcType, dstType, srcAccess);
        }

        return null;
    }

    private static string ApplyNullableRefCoalesceIfNeeded(ITypeSymbol srcType, ITypeSymbol dstType, string srcAccess)
    {
        if (srcType.IsReferenceType
            && dstType.IsReferenceType
            && srcType.NullableAnnotation == NullableAnnotation.Annotated
            && dstType.NullableAnnotation != NullableAnnotation.Annotated)
        {
            if (dstType.SpecialType == SpecialType.System_String)
            {
                return $"{srcAccess} ?? string.Empty";
            }

            return $"{srcAccess} ?? default!";
        }

        return srcAccess;
    }

    private static bool TryGetCollectionInfo(
        ITypeSymbol type,
        bool allowAnyEnumerable,
        out ITypeSymbol? elementType,
        out CollectionKind kind,
        out SourceCountKind countKind)
    {
        elementType = null;
        kind = CollectionKind.None;
        countKind = SourceCountKind.None;

        if (type.SpecialType == SpecialType.System_String)
        {
            return false;
        }

        if (type is IArrayTypeSymbol arrayType && arrayType.Rank == 1)
        {
            elementType = arrayType.ElementType;
            kind = CollectionKind.Array;
            countKind = SourceCountKind.ArrayLength;
            return true;
        }

        if (type is INamedTypeSymbol named && named.IsGenericType && named.TypeArguments.Length == 1)
        {
            string originalDef = named.OriginalDefinition.ToDisplayString();
            switch (originalDef)
            {
                case "System.Collections.Generic.List<T>":
                case "System.Collections.Generic.IList<T>":
                    elementType = named.TypeArguments[0];
                    kind = CollectionKind.List;
                    countKind = SourceCountKind.ListCountIndexable;
                    return true;

                case "System.Collections.Generic.IReadOnlyList<T>":
                    elementType = named.TypeArguments[0];
                    kind = CollectionKind.IReadOnlyList;
                    countKind = SourceCountKind.ListCountIndexable;
                    return true;

                case "System.Collections.Generic.ICollection<T>":
                    elementType = named.TypeArguments[0];
                    kind = CollectionKind.List;
                    countKind = SourceCountKind.CollectionCount;
                    return true;

                case "System.Collections.Generic.IReadOnlyCollection<T>":
                    elementType = named.TypeArguments[0];
                    kind = CollectionKind.IReadOnlyList;
                    countKind = SourceCountKind.CollectionCount;
                    return true;

                case "System.Collections.Generic.IEnumerable<T>":
                    elementType = named.TypeArguments[0];
                    kind = CollectionKind.IEnumerable;
                    countKind = SourceCountKind.None;
                    return true;
            }
        }

        if (allowAnyEnumerable)
        {
            foreach (INamedTypeSymbol iface in type.AllInterfaces)
            {
                if (iface.IsGenericType
                    && iface.TypeArguments.Length == 1
                    && iface.OriginalDefinition.ToDisplayString() == "System.Collections.Generic.IEnumerable<T>")
                {
                    elementType = iface.TypeArguments[0];
                    kind = CollectionKind.IEnumerable;
                    countKind = SourceCountKind.None;
                    return true;
                }
            }
        }

        return false;
    }

    private static string? FindNestedMethod(
        ITypeSymbol srcType,
        ITypeSymbol dstType,
        List<NestedMethodEntry> nestedMethods,
        bool callerIsStatic)
    {
        ITypeSymbol srcNonNull = StripAllNullability(srcType);
        ITypeSymbol dstNonNull = StripAllNullability(dstType);

        foreach (NestedMethodEntry entry in nestedMethods)
        {
            if (callerIsStatic && !entry.IsStatic)
            {
                continue;
            }

            if (SymbolEqualityComparer.Default.Equals(entry.SourceType, srcNonNull)
                && SymbolEqualityComparer.Default.Equals(entry.DestType, dstNonNull))
            {
                return entry.MethodName;
            }
        }

        return null;
    }

    private static Dictionary<string, string> ReadExplicitPropertyMappings(IMethodSymbol method)
    {
        Dictionary<string, string> map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (AttributeData attr in method.GetAttributes())
        {
            if (attr.AttributeClass?.ToDisplayString() != MapPropertyAttributeMetadataName)
            {
                continue;
            }

            if (attr.ConstructorArguments.Length >= 2
                && attr.ConstructorArguments[0].Value is string sourceName
                && attr.ConstructorArguments[1].Value is string targetName
                && !string.IsNullOrWhiteSpace(sourceName)
                && !string.IsNullOrWhiteSpace(targetName))
            {
                map[targetName] = sourceName;
            }
        }

        return map;
    }

    private static IPropertySymbol? ResolveSourceProperty(
        string destPropName,
        Dictionary<string, string> explicitPropertyMap,
        Dictionary<string, IPropertySymbol> sourcePropsExact,
        Dictionary<string, IPropertySymbol> sourcePropsIgnoreCase)
    {
        if (explicitPropertyMap.TryGetValue(destPropName, out string? explicitSourceName))
        {
            if (sourcePropsExact.TryGetValue(explicitSourceName, out IPropertySymbol? exactExplicit))
            {
                return exactExplicit;
            }

            if (sourcePropsIgnoreCase.TryGetValue(explicitSourceName, out IPropertySymbol? ignoreCaseExplicit))
            {
                return ignoreCaseExplicit;
            }

            return null;
        }

        if (sourcePropsExact.TryGetValue(destPropName, out IPropertySymbol? exact))
        {
            return exact;
        }

        if (sourcePropsIgnoreCase.TryGetValue(destPropName, out IPropertySymbol? ignoreCase))
        {
            return ignoreCase;
        }

        return null;
    }

    private static List<IPropertySymbol> GetReadablePublicProperties(ITypeSymbol type)
    {
        List<IPropertySymbol> results = new List<IPropertySymbol>();
        HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);

        ITypeSymbol? current = StripReferenceNullability(type);
        while (current is not null && current.SpecialType != SpecialType.System_Object)
        {
            CollectReadableProperties(current, seen, results);
            current = current.BaseType;
        }

        if (type.TypeKind == TypeKind.Interface)
        {
            foreach (INamedTypeSymbol iface in type.AllInterfaces)
            {
                CollectReadableProperties(iface, seen, results);
            }
        }

        return results;
    }

    private static void CollectReadableProperties(
        ITypeSymbol type,
        HashSet<string> seen,
        List<IPropertySymbol> results)
    {
        foreach (ISymbol member in type.GetMembers())
        {
            if (member is IPropertySymbol prop
                && !prop.IsStatic
                && !prop.IsIndexer
                && prop.DeclaredAccessibility == Accessibility.Public
                && prop.GetMethod is not null
                && prop.GetMethod.DeclaredAccessibility == Accessibility.Public
                && seen.Add(prop.Name))
            {
                results.Add(prop);
            }
        }
    }

    private static List<IPropertySymbol> GetWritablePublicProperties(ITypeSymbol type)
    {
        List<IPropertySymbol> results = new List<IPropertySymbol>();
        HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);

        ITypeSymbol? current = StripReferenceNullability(type);
        while (current is not null && current.SpecialType != SpecialType.System_Object)
        {
            foreach (ISymbol member in current.GetMembers())
            {
                if (member is IPropertySymbol prop
                    && !prop.IsStatic
                    && !prop.IsIndexer
                    && prop.DeclaredAccessibility == Accessibility.Public
                    && !prop.IsReadOnly
                    && prop.SetMethod is not null
                    && (prop.SetMethod.DeclaredAccessibility == Accessibility.Public
                        || prop.SetMethod.DeclaredAccessibility == Accessibility.Internal
                        || prop.SetMethod.DeclaredAccessibility == Accessibility.ProtectedOrInternal)
                    && seen.Add(prop.Name))
                {
                    results.Add(prop);
                }
            }

            current = current.BaseType;
        }

        return results;
    }

    private static bool HasMapIgnoreAttribute(IPropertySymbol prop)
    {
        foreach (AttributeData attr in prop.GetAttributes())
        {
            if (attr.AttributeClass?.ToDisplayString() == MapIgnoreAttributeMetadataName)
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasPartialModifier(ClassDeclarationSyntax classDecl)
    {
        foreach (SyntaxToken modifier in classDecl.Modifiers)
        {
            if (modifier.IsKind(SyntaxKind.PartialKeyword))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsNullableValueType(ITypeSymbol type, out ITypeSymbol underlyingType)
    {
        if (type is INamedTypeSymbol named
            && named.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T
            && named.TypeArguments.Length == 1)
        {
            underlyingType = named.TypeArguments[0];
            return true;
        }

        underlyingType = type;
        return false;
    }

    private static ITypeSymbol StripReferenceNullability(ITypeSymbol type)
    {
        return type.IsReferenceType
            ? type.WithNullableAnnotation(NullableAnnotation.NotAnnotated)
            : type;
    }

    private static ITypeSymbol StripAllNullability(ITypeSymbol type)
    {
        if (IsNullableValueType(type, out ITypeSymbol underlying))
        {
            return underlying;
        }

        return StripReferenceNullability(type);
    }

    private static ImmutableArray<string> CollectEnclosingTypeHeaders(INamedTypeSymbol typeSymbol)
    {
        List<string> headers = new List<string>();
        INamedTypeSymbol? current = typeSymbol;

        while (current is not null)
        {
            headers.Add(BuildTypeDeclarationHeader(current));
            current = current.ContainingType;
        }

        headers.Reverse();
        return headers.ToImmutableArray();
    }

    private static string BuildTypeDeclarationHeader(INamedTypeSymbol typeSymbol)
    {
        string keyword;
        if (typeSymbol.TypeKind == TypeKind.Struct)
        {
            keyword = typeSymbol.IsRecord ? "partial record struct" : "partial struct";
        }
        else if (typeSymbol.IsRecord)
        {
            keyword = "partial record class";
        }
        else if (typeSymbol.IsStatic)
        {
            keyword = "static partial class";
        }
        else
        {
            keyword = "partial class";
        }

        if (typeSymbol.TypeParameters.Length == 0)
        {
            return keyword + " " + EscapeIdentifier(typeSymbol.Name);
        }

        StringBuilder sb = new StringBuilder();
        sb.Append(keyword).Append(' ').Append(EscapeIdentifier(typeSymbol.Name)).Append('<');
        for (int i = 0; i < typeSymbol.TypeParameters.Length; i++)
        {
            if (i > 0)
            {
                sb.Append(", ");
            }

            sb.Append(typeSymbol.TypeParameters[i].Name);
        }

        sb.Append('>');
        return sb.ToString();
    }

    private static string BuildHintName(INamedTypeSymbol typeSymbol)
    {
        string raw = typeSymbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        if (raw.StartsWith("global::", StringComparison.Ordinal))
        {
            raw = raw.Substring("global::".Length);
        }

        return SanitizeIdentifier(raw) + ".g.cs";
    }

    private static string SanitizeIdentifier(string value)
    {
        StringBuilder sb = new StringBuilder(value.Length);
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            sb.Append(char.IsLetterOrDigit(c) || c == '_' ? c : '_');
        }

        return sb.ToString();
    }

    private static string EscapeIdentifier(string name)
    {
        return SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None
            ? "@" + name
            : name;
    }

    private static string FormatAccessibility(Accessibility accessibility)
    {
        return accessibility switch
        {
            Accessibility.Public => "public",
            Accessibility.Internal => "internal",
            Accessibility.Protected => "protected",
            Accessibility.ProtectedOrInternal => "protected internal",
            Accessibility.ProtectedAndInternal => "private protected",
            Accessibility.Private => "private",
            _ => "public"
        };
    }

    private static void EmitMapperClass(SourceProductionContext spc, MapperClassModel model)
    {
        StringBuilder sb = new StringBuilder();
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("#nullable enable");
        sb.AppendLine();

        int indentLevel = 0;
        bool hasNamespace = !string.IsNullOrEmpty(model.Namespace);

        if (hasNamespace)
        {
            sb.Append("namespace ").AppendLine(model.Namespace);
            sb.AppendLine("{");
            indentLevel++;
        }

        foreach (string header in model.EnclosingTypeHeaders)
        {
            AppendIndent(sb, indentLevel);
            sb.AppendLine(header);
            AppendIndent(sb, indentLevel);
            sb.AppendLine("{");
            indentLevel++;
        }

        for (int m = 0; m < model.Methods.Length; m++)
        {
            if (m > 0)
            {
                sb.AppendLine();
            }

            EmitMethod(sb, model.Methods[m], indentLevel);
        }

        for (int i = 0; i < model.EnclosingTypeHeaders.Length; i++)
        {
            indentLevel--;
            AppendIndent(sb, indentLevel);
            sb.AppendLine("}");
        }

        if (hasNamespace)
        {
            indentLevel--;
            AppendIndent(sb, indentLevel);
            sb.AppendLine("}");
        }

        spc.AddSource(model.HintName, SourceText.From(sb.ToString(), Encoding.UTF8));
    }

    private static void EmitMethod(StringBuilder sb, MapperMethodModel method, int indentLevel)
    {
        AppendIndent(sb, indentLevel);
        sb.Append(method.Accessibility).Append(' ');
        if (method.IsStatic)
        {
            sb.Append("static ");
        }

        sb.Append("partial ")
            .Append(method.ReturnTypeName)
            .Append(' ')
            .Append(method.MethodName)
            .Append('(')
            .Append(method.SourceTypeName)
            .Append(' ')
            .Append(method.ParameterName)
            .AppendLine(")");

        AppendIndent(sb, indentLevel);
        sb.AppendLine("{");

        int bodyIndent = indentLevel + 1;

        if (method.NeedsNullCheck)
        {
            AppendIndent(sb, bodyIndent);
            sb.Append("if (").Append(method.ParameterName).AppendLine(" is null)");
            AppendIndent(sb, bodyIndent);
            sb.AppendLine("{");
            AppendIndent(sb, bodyIndent + 1);
            sb.Append("throw new global::System.ArgumentNullException(nameof(").Append(method.ParameterName).AppendLine("));");
            AppendIndent(sb, bodyIndent);
            sb.AppendLine("}");
            sb.AppendLine();
        }

        foreach (string preamble in method.PreambleStatements)
        {
            AppendMultiline(sb, preamble, bodyIndent);
            sb.AppendLine();
        }

        AppendIndent(sb, bodyIndent);
        sb.Append("return new ").Append(method.DestinationNewTypeName);

        if (method.Assignments.Length == 0)
        {
            sb.AppendLine("();");
        }
        else
        {
            sb.AppendLine();
            AppendIndent(sb, bodyIndent);
            sb.AppendLine("{");

            for (int i = 0; i < method.Assignments.Length; i++)
            {
                PropertyAssignmentModel assign = method.Assignments[i];
                AppendIndent(sb, bodyIndent + 1);
                sb.Append(assign.DestinationProperty)
                    .Append(" = ")
                    .Append(assign.Expression)
                    .AppendLine(",");
            }

            AppendIndent(sb, bodyIndent);
            sb.AppendLine("};");
        }

        AppendIndent(sb, indentLevel);
        sb.AppendLine("}");
    }

    private static void AppendMultiline(StringBuilder sb, string text, int indentLevel)
    {
        string[] lines = text.Replace("\r\n", "\n").Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            if (lines[i].Length > 0)
            {
                AppendIndent(sb, indentLevel);
                sb.AppendLine(lines[i]);
            }
            else
            {
                sb.AppendLine();
            }
        }
    }

    private static void AppendIndent(StringBuilder sb, int level)
    {
        for (int i = 0; i < level; i++)
        {
            sb.Append("    ");
        }
    }

    private enum CollectionKind
    {
        None,
        List,
        IReadOnlyList,
        IEnumerable,
        Array
    }

    private enum SourceCountKind
    {
        None,
        ArrayLength,
        ListCountIndexable,
        CollectionCount
    }

    private sealed class NestedMethodEntry
    {
        public NestedMethodEntry(ITypeSymbol sourceType, ITypeSymbol destType, string methodName, bool isStatic)
        {
            SourceType = sourceType;
            DestType = destType;
            MethodName = methodName;
            IsStatic = isStatic;
        }

        public ITypeSymbol SourceType { get; }
        public ITypeSymbol DestType { get; }
        public string MethodName { get; }
        public bool IsStatic { get; }
    }
}

internal sealed record MapperClassModel(
    string HintName,
    string Namespace,
    EquatableArray<string> EnclosingTypeHeaders,
    EquatableArray<MapperMethodModel> Methods);

internal sealed record MapperMethodModel(
    string Accessibility,
    bool IsStatic,
    string MethodName,
    string ReturnTypeName,
    string DestinationNewTypeName,
    string SourceTypeName,
    string ParameterName,
    bool NeedsNullCheck,
    EquatableArray<string> PreambleStatements,
    EquatableArray<PropertyAssignmentModel> Assignments);

internal sealed record PropertyAssignmentModel(
    string DestinationProperty,
    string Expression);

internal readonly struct EquatableArray<T> : IEquatable<EquatableArray<T>>, IEnumerable<T>
    where T : IEquatable<T>
{
    private readonly ImmutableArray<T> _array;

    public EquatableArray(ImmutableArray<T> array)
    {
        _array = array;
    }

    public int Length => _array.IsDefault ? 0 : _array.Length;

    public T this[int index] => _array[index];

    public bool Equals(EquatableArray<T> other)
    {
        if (Length != other.Length)
        {
            return false;
        }

        for (int i = 0; i < Length; i++)
        {
            if (!_array[i].Equals(other._array[i]))
            {
                return false;
            }
        }

        return true;
    }

    public override bool Equals(object? obj)
    {
        return obj is EquatableArray<T> other && Equals(other);
    }

    public override int GetHashCode()
    {
        if (_array.IsDefaultOrEmpty)
        {
            return 0;
        }

        unchecked
        {
            int hash = 17;
            for (int i = 0; i < _array.Length; i++)
            {
                hash = (hash * 31) + _array[i].GetHashCode();
            }

            return hash;
        }
    }

    public ImmutableArray<T>.Enumerator GetEnumerator()
    {
        return (_array.IsDefault ? ImmutableArray<T>.Empty : _array).GetEnumerator();
    }

    IEnumerator<T> IEnumerable<T>.GetEnumerator()
    {
        return ((IEnumerable<T>)(_array.IsDefault ? ImmutableArray<T>.Empty : _array)).GetEnumerator();
    }

    IEnumerator IEnumerable.GetEnumerator()
    {
        return ((IEnumerable)(_array.IsDefault ? ImmutableArray<T>.Empty : _array)).GetEnumerator();
    }
}
