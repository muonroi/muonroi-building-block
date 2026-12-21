namespace Muonroi.RuleGen.Services;

/// <summary>
/// Inspects a compiled application assembly offline (without booting a live host)
/// to construct a five-layer <see cref="MApiSecurityGraph"/> for static CI security auditing.
/// </summary>
internal static class OfflineAssemblySecurityGraphBuilder
{
    private static readonly HashSet<string> PaginationParamNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "pageIndex",
        "pageSize",
        "page",
        "pageNumber",
        "limit",
        "offset",
        "skip",
        "take"
    };

    private static readonly Dictionary<string, string> HttpAttributeVerbMap = new(StringComparer.Ordinal)
    {
        ["HttpGetAttribute"] = "GET",
        ["HttpPostAttribute"] = "POST",
        ["HttpPutAttribute"] = "PUT",
        ["HttpDeleteAttribute"] = "DELETE",
        ["HttpPatchAttribute"] = "PATCH",
        ["HttpHeadAttribute"] = "HEAD",
        ["HttpOptionsAttribute"] = "OPTIONS"
    };

    /// <summary>
    /// Loads the target assembly from <paramref name="assemblyPath"/> in an isolated load context
    /// and extracts its controller/endpoint security anatomy into an <see cref="MApiSecurityGraph"/>.
    /// </summary>
    public static MApiSecurityGraph BuildFromAssembly(string assemblyPath)
    {
        MGuard.NotEmpty(assemblyPath);
        string fullPath = Path.GetFullPath(assemblyPath);
        MGuard.Configured(File.Exists(fullPath), $"Assembly file '{fullPath}' does not exist.", "assembly");

        string assemblyDir = Path.GetDirectoryName(fullPath) ?? Directory.GetCurrentDirectory();
        OfflineInspectionLoadContext loadContext = new(assemblyDir);

        try
        {
            Assembly targetAssembly = loadContext.LoadFromAssemblyPath(fullPath);
            string appName = targetAssembly.GetName().Name ?? Path.GetFileNameWithoutExtension(fullPath);

            List<Type> allTypes = GetLoadableTypes(targetAssembly);
            List<MApiSecurityEndpointNode> endpoints = [];

            foreach (Type candidateType in allTypes)
            {
                if (!IsControllerType(candidateType))
                {
                    continue;
                }

                ExtractControllerEndpoints(candidateType, allTypes, endpoints);
            }

            List<MApiSecurityEndpointNode> ordered = endpoints
                .OrderBy(static e => e.Transport.RouteTemplate, StringComparer.OrdinalIgnoreCase)
                .ThenBy(static e => e.Transport.HttpMethod, StringComparer.OrdinalIgnoreCase)
                .ToList();

            return new MApiSecurityGraph
            {
                ApplicationName = appName,
                GeneratedAtUtc = DateTimeOffset.UtcNow,
                Posture = new MApiRuntimePostureMetadata
                {
                    EnvironmentName = "Production",
                    SwaggerExposedPublicly = false,
                    DeepTraceHeaderAllowedInNonDevelopment = false,
                    RequireTenantClaimForAuthenticatedUser = true
                },
                Endpoints = ordered
            };
        }
        finally
        {
            loadContext.Unload();
        }
    }

    private static void ExtractControllerEndpoints(
        Type controllerType,
        List<Type> assemblyTypes,
        List<MApiSecurityEndpointNode> endpoints)
    {
        object[] controllerAttrs = GetSafeCustomAttributes(controllerType);
        string controllerShortName = StripSuffix(controllerType.Name, "Controller");
        string controllerRoutePrefix = ResolveRouteTemplateFromAttributes(controllerAttrs) ?? string.Empty;

        MethodInfo[] methods = controllerType.GetMethods(
            BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);

        foreach (MethodInfo method in methods)
        {
            if (method.IsSpecialName ||
                string.Equals(method.Name, nameof(IDisposable.Dispose), StringComparison.Ordinal))
            {
                continue;
            }

            object[] methodAttrs = GetSafeCustomAttributes(method);
            if (methodAttrs.Any(static a => string.Equals(a.GetType().Name, "NonActionAttribute", StringComparison.Ordinal)))
            {
                continue;
            }

            List<(string Verb, string? Template)> verbTemplates = ResolveHttpVerbTemplates(methodAttrs);
            if (verbTemplates.Count == 0)
            {
                string? explicitRoute = ResolveRouteTemplateFromAttributes(methodAttrs);
                if (explicitRoute is not null || !string.IsNullOrWhiteSpace(controllerRoutePrefix))
                {
                    verbTemplates.Add(("GET", explicitRoute));
                }
            }

            foreach ((string verb, string? actionTemplate) in verbTemplates)
            {
                string combinedRoute = CombineRoutes(
                    controllerRoutePrefix,
                    actionTemplate,
                    controllerShortName,
                    StripSuffix(method.Name, "Async"));

                MApiSecurityEndpointNode node = BuildEndpointNode(
                    controllerType,
                    controllerShortName,
                    controllerAttrs,
                    method,
                    methodAttrs,
                    verb,
                    combinedRoute,
                    assemblyTypes);

                endpoints.Add(node);
            }
        }
    }

    private static MApiSecurityEndpointNode BuildEndpointNode(
        Type controllerType,
        string controllerShortName,
        object[] controllerAttrs,
        MethodInfo method,
        object[] methodAttrs,
        string httpMethod,
        string normalizedRoute,
        List<Type> assemblyTypes)
    {
        List<object> allMetadata = [.. controllerAttrs, .. methodAttrs];
        HashSet<string> routeParams = ExtractRouteParameterNames(normalizedRoute);

        List<MApiParameterDescriptor> paramDescriptors = [];
        Type? requestBodyType = null;
        bool bindsEntityDirectly = false;

        foreach (ParameterInfo param in method.GetParameters())
        {
            Type paramType = param.ParameterType;
            if (IsIgnoredSpecialParameterType(paramType))
            {
                continue;
            }

            string paramName = param.Name ?? "param";
            string source = ResolveParameterBindingSource(param, paramName, paramType, httpMethod, routeParams);
            if (string.Equals(source, "Services", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (string.Equals(source, "Body", StringComparison.OrdinalIgnoreCase) && requestBodyType is null)
            {
                requestBodyType = paramType;
            }

            Type unwrappedParam = UnwrapNullableAndCollection(paramType);
            if (InheritsTypeByName(unwrappedParam, "MEntity"))
            {
                bindsEntityDirectly = true;
            }

            bool isOptional = param.HasDefaultValue || Nullable.GetUnderlyingType(paramType) is not null;
            bool isPagination = string.Equals(source, "Query", StringComparison.OrdinalIgnoreCase)
                && PaginationParamNames.Contains(paramName);
            bool isSensitive = HasAttributeByName(GetSafeCustomAttributes(param), "MTraceSensitiveAttribute")
                || CollectSensitivePropertyNames(unwrappedParam).Count > 0;

            paramDescriptors.Add(new MApiParameterDescriptor
            {
                Name = paramName,
                Source = source,
                TypeName = paramType.FullName ?? paramType.Name,
                IsOptional = isOptional,
                IsPaginationParameter = isPagination,
                IsSensitive = isSensitive
            });
        }

        Type? unwrappedResponse = UnwrapResponseType(method.ReturnType);
        List<string> responseSensitiveProps = unwrappedResponse is not null
            ? CollectSensitivePropertyNames(unwrappedResponse)
            : [];
        bool exposesSensitiveEntity = unwrappedResponse is not null
            && InheritsTypeByName(unwrappedResponse, "MEntity")
            && responseSensitiveProps.Count > 0;

        MApiTransportMetadata transport = new()
        {
            HttpMethod = httpMethod,
            RouteTemplate = normalizedRoute,
            ControllerTypeName = controllerType.FullName ?? controllerType.Name,
            ActionMethodName = method.Name,
            RequestBodyTypeName = requestBodyType?.FullName,
            ResponseTypeName = unwrappedResponse?.FullName,
            BindsEntityDirectly = bindsEntityDirectly,
            ExposesSensitiveEntityDirectly = exposesSensitiveEntity,
            Parameters = paramDescriptors
        };

        MEndpointAuthMetadata endpointAuth = BuildEndpointAuthMetadata(
            allMetadata,
            httpMethod,
            controllerShortName,
            controllerType);

        MMediatorAuthMetadata? mediator = TryCorrelateMediatorRequest(
            requestBodyType,
            controllerShortName,
            method.Name,
            assemblyTypes);

        MValidationAndStorageMetadata validationAndStorage = BuildValidationMetadata(
            requestBodyType,
            unwrappedResponse,
            responseSensitiveProps);

        MRuleFlowEndpointSummary? ruleFlow = BuildRuleFlowSummary(allMetadata);

        return new MApiSecurityEndpointNode
        {
            EndpointId = $"{httpMethod} {normalizedRoute}",
            Transport = transport,
            EndpointAuth = endpointAuth,
            Mediator = mediator,
            ValidationAndStorage = validationAndStorage,
            RuleEngineAndSinks = ruleFlow
        };
    }

    private static MEndpointAuthMetadata BuildEndpointAuthMetadata(
        List<object> metadata,
        string httpMethod,
        string controllerShortName,
        Type controllerType)
    {
        bool hasAllowAnonymous = metadata.Any(static a =>
            HasInterfaceOrTypeName(a.GetType(), "IAllowAnonymous", "AllowAnonymousAttribute"));

        bool hasPublicAttr = false;
        string? publicReason = null;
        bool isOwnerScoped = false;
        string? ownerPropertyName = null;
        string? ownerRouteParam = null;
        bool hasAuthorize = false;

        List<string> roles = [];
        List<string> policies = [];
        List<MPermissionRequirementDescriptor> permissions = [];
        HashSet<string> seenPerms = new(StringComparer.OrdinalIgnoreCase);

        foreach (object attr in metadata)
        {
            Type attrType = attr.GetType();

            if (attr is MPublicEndpointAttribute typedPublic)
            {
                hasPublicAttr = true;
                publicReason = typedPublic.Reason;
                continue;
            }

            if (string.Equals(attrType.Name, nameof(MPublicEndpointAttribute), StringComparison.Ordinal))
            {
                hasPublicAttr = true;
                publicReason = ReadStringProperty(attr, nameof(MPublicEndpointAttribute.Reason));
                continue;
            }

            if (attr is MOwnerScopedAttribute typedOwner)
            {
                isOwnerScoped = true;
                ownerPropertyName = typedOwner.OwnerPropertyName;
                ownerRouteParam = typedOwner.RouteParameterName;
                continue;
            }

            if (string.Equals(attrType.Name, nameof(MOwnerScopedAttribute), StringComparison.Ordinal))
            {
                isOwnerScoped = true;
                ownerPropertyName = ReadStringProperty(attr, nameof(MOwnerScopedAttribute.OwnerPropertyName));
                ownerRouteParam = ReadStringProperty(attr, nameof(MOwnerScopedAttribute.RouteParameterName));
                continue;
            }

            if (HasInterfaceOrTypeName(attrType, "IAuthorizeData", "AuthorizeAttribute"))
            {
                hasAuthorize = true;
                AddCsvItems(roles, ReadStringProperty(attr, "Roles"));
                string? policy = ReadStringProperty(attr, "Policy");
                if (!string.IsNullOrWhiteSpace(policy) && !policies.Contains(policy, StringComparer.OrdinalIgnoreCase))
                {
                    policies.Add(policy.Trim());
                }

                continue;
            }

            if (string.Equals(attrType.Name, "AuthorizePermissionAttribute", StringComparison.Ordinal))
            {
                string? key = ReadStringProperty(attr, "PermissionKey");
                if (!string.IsNullOrWhiteSpace(key) && seenPerms.Add($"AuthorizePermission:{key}"))
                {
                    permissions.Add(new MPermissionRequirementDescriptor
                    {
                        PermissionName = key.Trim(),
                        BitmaskValue = 0,
                        SourceAttribute = "AuthorizePermissionAttribute"
                    });
                }

                continue;
            }

            if (string.Equals(attrType.Name, "GenericCrudPermissionAttribute", StringComparison.Ordinal))
            {
                bool skip = attrType.GetProperty("SkipPermissionCheck", BindingFlags.Public | BindingFlags.Instance)
                    ?.GetValue(attr) is true;
                if (!skip)
                {
                    string resolved = ResolveGenericCrudPermission(attr, attrType, httpMethod, controllerShortName, controllerType);
                    if (seenPerms.Add($"GenericCrud:{resolved}"))
                    {
                        permissions.Add(new MPermissionRequirementDescriptor
                        {
                            PermissionName = resolved,
                            BitmaskValue = 0,
                            SourceAttribute = "GenericCrudPermissionAttribute"
                        });
                    }
                }

                continue;
            }

            Type? closedPermType = FindClosedGenericBaseByName(attrType, "PermissionAttribute`1");
            if (closedPermType is not null)
            {
                object? enumVal = closedPermType.GetProperty("RequiredPermission", BindingFlags.Public | BindingFlags.Instance)
                    ?.GetValue(attr);
                if (enumVal is Enum typedEnum)
                {
                    string permName = typedEnum.ToString();
                    long bitmask = Convert.ToInt64(typedEnum, CultureInfo.InvariantCulture);
                    if (seenPerms.Add($"PermissionAttribute:{permName}:{bitmask}"))
                    {
                        permissions.Add(new MPermissionRequirementDescriptor
                        {
                            PermissionName = permName,
                            BitmaskValue = bitmask,
                            SourceAttribute = "PermissionAttribute"
                        });
                    }
                }
            }
        }

        return new MEndpointAuthMetadata
        {
            HasAllowAnonymous = hasAllowAnonymous,
            HasPublicEndpointAttribute = hasPublicAttr,
            PublicEndpointReason = publicReason,
            HasAuthorizeAttribute = hasAuthorize,
            Roles = roles,
            Policies = policies,
            Permissions = permissions,
            IsOwnerScoped = isOwnerScoped,
            OwnerPropertyName = ownerPropertyName,
            OwnerRouteParameterName = ownerRouteParam,
            RequiresTenantIsolation = !hasPublicAttr && !hasAllowAnonymous
        };
    }

    private static MMediatorAuthMetadata? TryCorrelateMediatorRequest(
        Type? requestBodyType,
        string controllerShortName,
        string actionMethodName,
        List<Type> assemblyTypes)
    {
        Type? requestType = null;
        if (requestBodyType is not null && ImplementsInterfaceByPrefix(requestBodyType, "IRequest"))
        {
            requestType = requestBodyType;
        }
        else
        {
            string cleanAction = StripSuffix(actionMethodName, "Async");
            HashSet<string> candidateNames = new(StringComparer.OrdinalIgnoreCase)
            {
                $"{cleanAction}Command",
                $"{cleanAction}Query",
                $"{cleanAction}Request",
                $"{cleanAction}{controllerShortName}Command",
                $"{cleanAction}{controllerShortName}Query"
            };

            requestType = assemblyTypes.FirstOrDefault(t =>
                !t.IsAbstract && !t.IsInterface &&
                candidateNames.Contains(t.Name) &&
                ImplementsInterfaceByPrefix(t, "IRequest"));
        }

        if (requestType is null)
        {
            return null;
        }

        object[] attrs = GetSafeCustomAttributes(requestType);
        List<object> mAuthAttrs = attrs
            .Where(static a => string.Equals(a.GetType().Name, "MAuthorizeAttribute", StringComparison.Ordinal))
            .ToList();

        List<string> roles = [];
        List<string> permissions = [];
        string? policy = null;

        foreach (object attr in mAuthAttrs)
        {
            AddCsvItems(roles, ReadStringProperty(attr, "Roles"));
            AddCsvItems(permissions, ReadStringProperty(attr, "Permissions"));
            policy ??= ReadStringProperty(attr, "Policy");
        }

        bool implementsTenant = ImplementsInterfaceByPrefix(requestType, "IMTenantRequest");

        return new MMediatorAuthMetadata
        {
            RequestTypeName = requestType.FullName ?? requestType.Name,
            HasMAuthorize = mAuthAttrs.Count > 0,
            Roles = roles,
            Permissions = permissions,
            Policy = policy,
            ImplementsTenantRequest = implementsTenant
        };
    }

    private static MValidationAndStorageMetadata BuildValidationMetadata(
        Type? requestBodyType,
        Type? unwrappedResponseType,
        List<string> responseSensitiveProps)
    {
        List<MFieldConstraintDescriptor> fieldConstraints = [];
        HashSet<string> sensitiveProps = new(responseSensitiveProps, StringComparer.OrdinalIgnoreCase);

        if (requestBodyType is not null)
        {
            foreach (string prop in CollectSensitivePropertyNames(requestBodyType))
            {
                sensitiveProps.Add(prop);
            }

            foreach (PropertyInfo prop in requestBodyType.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (!prop.CanRead)
                {
                    continue;
                }

                object[] propAttrs = GetSafeCustomAttributes(prop);
                bool isRequired = HasAttributeByName(propAttrs, "RequiredAttribute");
                int? minLen = ReadIntAttributeProperty(propAttrs, "MinLengthAttribute", "Length")
                    ?? ReadIntAttributeProperty(propAttrs, "StringLengthAttribute", "MinimumLength");
                int? maxLen = ReadIntAttributeProperty(propAttrs, "MaxLengthAttribute", "Length")
                    ?? ReadIntAttributeProperty(propAttrs, "StringLengthAttribute", "MaximumLength");
                decimal? minRange = ReadDecimalAttributeProperty(propAttrs, "RangeAttribute", "Minimum");
                decimal? maxRange = ReadDecimalAttributeProperty(propAttrs, "RangeAttribute", "Maximum");
                string? regex = ReadStringAttributeProperty(propAttrs, "RegularExpressionAttribute", "Pattern");
                bool isEmail = HasAttributeByName(propAttrs, "EmailAddressAttribute");
                bool isSensitive = HasAttributeByName(propAttrs, "MTraceSensitiveAttribute");

                if (isRequired || minLen.HasValue || maxLen.HasValue || minRange.HasValue || maxRange.HasValue ||
                    regex is not null || isEmail || isSensitive)
                {
                    fieldConstraints.Add(new MFieldConstraintDescriptor
                    {
                        FieldPath = prop.Name,
                        TypeName = prop.PropertyType.FullName ?? prop.PropertyType.Name,
                        IsNotNull = isRequired,
                        IsNotEmpty = isRequired,
                        MinLength = minLen,
                        MaxLength = maxLen,
                        GreaterThanOrEqual = minRange,
                        LessThanOrEqual = maxRange,
                        RegexPattern = regex,
                        IsEmail = isEmail,
                        IsSensitive = isSensitive
                    });
                }
            }
        }

        string? mappedEntityName = unwrappedResponseType is not null && InheritsTypeByName(unwrappedResponseType, "MEntity")
            ? unwrappedResponseType.FullName
            : null;

        return new MValidationAndStorageMetadata
        {
            MappedEntityTypeName = mappedEntityName,
            FieldConstraints = fieldConstraints,
            SensitivePropertyNames = [.. sensitiveProps.OrderBy(static x => x, StringComparer.OrdinalIgnoreCase)]
        };
    }

    private static MRuleFlowEndpointSummary? BuildRuleFlowSummary(List<object> metadata)
    {
        List<string> workflows = [];
        foreach (object attr in metadata)
        {
            if (string.Equals(attr.GetType().Name, "BindRuleContextAttribute", StringComparison.Ordinal))
            {
                string? wf = ReadStringProperty(attr, "WorkflowName");
                if (!string.IsNullOrWhiteSpace(wf) && !workflows.Contains(wf, StringComparer.OrdinalIgnoreCase))
                {
                    workflows.Add(wf.Trim());
                }
            }
        }

        return workflows.Count > 0
            ? new MRuleFlowEndpointSummary { WorkflowNames = workflows }
            : null;
    }

    private static bool IsControllerType(Type type)
    {
        if (!type.IsClass || type.IsAbstract || !type.IsPublic || type.IsGenericTypeDefinition)
        {
            return false;
        }

        object[] attrs = GetSafeCustomAttributes(type);
        if (attrs.Any(static a => string.Equals(a.GetType().Name, "NonControllerAttribute", StringComparison.Ordinal)))
        {
            return false;
        }

        if (InheritsTypeByName(type, "ControllerBase") ||
            attrs.Any(static a =>
                string.Equals(a.GetType().Name, "ApiControllerAttribute", StringComparison.Ordinal) ||
                string.Equals(a.GetType().Name, "ControllerAttribute", StringComparison.Ordinal)))
        {
            return true;
        }

        return type.Name.EndsWith("Controller", StringComparison.Ordinal);
    }

    private static List<(string Verb, string? Template)> ResolveHttpVerbTemplates(object[] methodAttrs)
    {
        List<(string Verb, string? Template)> results = [];

        foreach (object attr in methodAttrs)
        {
            Type attrType = attr.GetType();
            if (HttpAttributeVerbMap.TryGetValue(attrType.Name, out string? mappedVerb))
            {
                string? template = ReadStringProperty(attr, "Template");
                results.Add((mappedVerb, template));
                continue;
            }

            if (InheritsTypeByName(attrType, "HttpMethodAttribute"))
            {
                string? template = ReadStringProperty(attr, "Template");
                if (attrType.GetProperty("HttpMethods", BindingFlags.Public | BindingFlags.Instance)?.GetValue(attr)
                    is IEnumerable<string> verbs)
                {
                    foreach (string v in verbs.Where(static x => !string.IsNullOrWhiteSpace(x)))
                    {
                        results.Add((v.Trim().ToUpperInvariant(), template));
                    }
                }
            }
        }

        return results;
    }

    private static string? ResolveRouteTemplateFromAttributes(object[] attrs)
    {
        foreach (object attr in attrs)
        {
            if (string.Equals(attr.GetType().Name, "RouteAttribute", StringComparison.Ordinal))
            {
                return ReadStringProperty(attr, "Template");
            }
        }

        return null;
    }

    private static string CombineRoutes(
        string controllerPrefix,
        string? actionTemplate,
        string controllerName,
        string actionName)
    {
        string raw;
        if (!string.IsNullOrWhiteSpace(actionTemplate) && actionTemplate.StartsWith('/'))
        {
            raw = actionTemplate;
        }
        else if (!string.IsNullOrWhiteSpace(controllerPrefix) && !string.IsNullOrWhiteSpace(actionTemplate))
        {
            raw = $"{controllerPrefix.Trim('/')}/{actionTemplate.Trim('/')}";
        }
        else if (!string.IsNullOrWhiteSpace(controllerPrefix))
        {
            raw = controllerPrefix;
        }
        else if (!string.IsNullOrWhiteSpace(actionTemplate))
        {
            raw = actionTemplate;
        }
        else
        {
            raw = $"/{controllerName}/{actionName}";
        }

        raw = raw
            .Replace("[controller]", controllerName, StringComparison.OrdinalIgnoreCase)
            .Replace("[action]", actionName, StringComparison.OrdinalIgnoreCase);

        string normalized = "/" + raw.Trim('/');
        while (normalized.Contains("//", StringComparison.Ordinal))
        {
            normalized = normalized.Replace("//", "/", StringComparison.Ordinal);
        }

        return normalized;
    }

    private static string ResolveGenericCrudPermission(
        object crudAttr,
        Type attrType,
        string httpMethod,
        string controllerShortName,
        Type controllerType)
    {
        (string op, string propName) = httpMethod switch
        {
            "GET" => ("View", "ReadPermission"),
            "POST" => ("Create", "CreatePermission"),
            "PUT" or "PATCH" => ("Update", "UpdatePermission"),
            "DELETE" => ("Delete", "DeletePermission"),
            _ => ("View", "ReadPermission")
        };

        string? explicitPerm = ReadStringProperty(crudAttr, propName);
        if (!string.IsNullOrWhiteSpace(explicitPerm))
        {
            return explicitPerm.Trim();
        }

        string? prefix = ReadStringProperty(crudAttr, "PermissionPrefix");
        if (string.IsNullOrWhiteSpace(prefix))
        {
            prefix = FindGenericEntityTypeName(controllerType) ?? controllerShortName;
        }

        return $"{prefix}.{op}";
    }

    private static string? FindGenericEntityTypeName(Type controllerType)
    {
        Type? current = controllerType.BaseType;
        while (current is not null && current != typeof(object))
        {
            if (current.IsGenericType)
            {
                Type firstArg = current.GetGenericArguments()[0];
                if (firstArg.IsClass)
                {
                    return StripSuffix(firstArg.Name, "Entity");
                }
            }

            current = current.BaseType;
        }

        return null;
    }

    private static string ResolveParameterBindingSource(
        ParameterInfo param,
        string paramName,
        Type paramType,
        string httpMethod,
        HashSet<string> routeParams)
    {
        object[] attrs = GetSafeCustomAttributes(param);
        foreach (object attr in attrs)
        {
            string name = attr.GetType().Name;
            if (string.Equals(name, "FromBodyAttribute", StringComparison.Ordinal)) return "Body";
            if (string.Equals(name, "FromRouteAttribute", StringComparison.Ordinal)) return "Route";
            if (string.Equals(name, "FromQueryAttribute", StringComparison.Ordinal)) return "Query";
            if (string.Equals(name, "FromHeaderAttribute", StringComparison.Ordinal)) return "Header";
            if (string.Equals(name, "FromServicesAttribute", StringComparison.Ordinal)) return "Services";
        }

        if (routeParams.Contains(paramName))
        {
            return "Route";
        }

        if (IsComplexModelType(paramType) &&
            (string.Equals(httpMethod, "POST", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(httpMethod, "PUT", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(httpMethod, "PATCH", StringComparison.OrdinalIgnoreCase)))
        {
            return "Body";
        }

        return "Query";
    }

    private static HashSet<string> ExtractRouteParameterNames(string routeTemplate)
    {
        HashSet<string> names = new(StringComparer.OrdinalIgnoreCase);
        foreach (Match match in Regex.Matches(routeTemplate, @"\{([^}:?]+)"))
        {
            if (match.Groups.Count > 1 && !string.IsNullOrWhiteSpace(match.Groups[1].Value))
            {
                names.Add(match.Groups[1].Value.TrimStart('*'));
            }
        }

        return names;
    }

    private static bool IsIgnoredSpecialParameterType(Type type)
    {
        return type == typeof(CancellationToken) ||
               string.Equals(type.Name, "HttpContext", StringComparison.Ordinal) ||
               string.Equals(type.Name, "ClaimsPrincipal", StringComparison.Ordinal);
    }

    private static bool IsComplexModelType(Type type)
    {
        Type unwrapped = Nullable.GetUnderlyingType(type) ?? type;
        return !unwrapped.IsPrimitive
            && !unwrapped.IsEnum
            && unwrapped != typeof(string)
            && unwrapped != typeof(decimal)
            && unwrapped != typeof(Guid)
            && unwrapped != typeof(DateTime)
            && unwrapped != typeof(DateTimeOffset)
            && unwrapped != typeof(TimeSpan);
    }

    private static Type UnwrapNullableAndCollection(Type type)
    {
        Type current = Nullable.GetUnderlyingType(type) ?? type;
        if (current.IsArray)
        {
            return current.GetElementType() ?? current;
        }

        if (current.IsGenericType && current != typeof(string) && typeof(System.Collections.IEnumerable).IsAssignableFrom(current))
        {
            return current.GetGenericArguments()[0];
        }

        return current;
    }

    private static Type? UnwrapResponseType(Type returnType)
    {
        Type current = returnType;
        if (current == typeof(void) || current == typeof(Task) || current == typeof(ValueTask))
        {
            return null;
        }

        while (current.IsGenericType)
        {
            string genericName = current.GetGenericTypeDefinition().Name;
            if (string.Equals(genericName, "Task`1", StringComparison.Ordinal) ||
                string.Equals(genericName, "ValueTask`1", StringComparison.Ordinal) ||
                string.Equals(genericName, "ActionResult`1", StringComparison.Ordinal) ||
                string.Equals(genericName, "MResponse`1", StringComparison.Ordinal))
            {
                current = current.GetGenericArguments()[0];
                continue;
            }

            break;
        }

        if (string.Equals(current.Name, "IActionResult", StringComparison.Ordinal) ||
            string.Equals(current.Name, "ActionResult", StringComparison.Ordinal) ||
            string.Equals(current.Name, "IResult", StringComparison.Ordinal))
        {
            return null;
        }

        return UnwrapNullableAndCollection(current);
    }

    private static List<string> CollectSensitivePropertyNames(Type type)
    {
        List<string> names = [];
        try
        {
            foreach (PropertyInfo prop in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (HasAttributeByName(GetSafeCustomAttributes(prop), "MTraceSensitiveAttribute"))
                {
                    names.Add(prop.Name);
                }
            }
        }
        catch (Exception ex)
        {
            CommandLineWriter.WriteWarning($"Could not inspect properties of '{type.FullName}': {ex.Message}");
        }

        return names;
    }

    private static bool InheritsTypeByName(Type type, string baseTypeShortName)
    {
        Type? current = type;
        while (current is not null && current != typeof(object))
        {
            if (string.Equals(current.Name, baseTypeShortName, StringComparison.Ordinal))
            {
                return true;
            }

            current = current.BaseType;
        }

        return false;
    }

    private static Type? FindClosedGenericBaseByName(Type type, string genericTypeName)
    {
        Type? current = type;
        while (current is not null && current != typeof(object))
        {
            if (current.IsGenericType &&
                string.Equals(current.GetGenericTypeDefinition().Name, genericTypeName, StringComparison.Ordinal))
            {
                return current;
            }

            current = current.BaseType;
        }

        return null;
    }

    private static bool ImplementsInterfaceByPrefix(Type type, string interfacePrefix)
    {
        try
        {
            return type.GetInterfaces().Any(i => i.Name.StartsWith(interfacePrefix, StringComparison.Ordinal));
        }
        catch (Exception ex)
        {
            CommandLineWriter.WriteWarning($"Could not inspect interfaces of '{type.FullName}': {ex.Message}");
            return false;
        }
    }

    private static bool HasInterfaceOrTypeName(Type type, string interfaceName, string attributeTypeName)
    {
        if (InheritsTypeByName(type, attributeTypeName))
        {
            return true;
        }

        try
        {
            return type.GetInterfaces().Any(i => string.Equals(i.Name, interfaceName, StringComparison.Ordinal));
        }
        catch (Exception ex)
        {
            CommandLineWriter.WriteWarning($"Could not inspect interfaces of '{type.FullName}': {ex.Message}");
            return false;
        }
    }

    private static bool HasAttributeByName(object[] attrs, string attrName)
    {
        return attrs.Any(a => string.Equals(a.GetType().Name, attrName, StringComparison.Ordinal));
    }

    private static int? ReadIntAttributeProperty(object[] attrs, string attrName, string propertyName)
    {
        object? match = attrs.FirstOrDefault(a => string.Equals(a.GetType().Name, attrName, StringComparison.Ordinal));
        if (match is null)
        {
            return null;
        }

        object? raw = match.GetType().GetProperty(propertyName, BindingFlags.Public | BindingFlags.Instance)?.GetValue(match);
        return raw is int intVal && intVal >= 0 ? intVal : null;
    }

    private static decimal? ReadDecimalAttributeProperty(object[] attrs, string attrName, string propertyName)
    {
        object? match = attrs.FirstOrDefault(a => string.Equals(a.GetType().Name, attrName, StringComparison.Ordinal));
        if (match is null)
        {
            return null;
        }

        object? raw = match.GetType().GetProperty(propertyName, BindingFlags.Public | BindingFlags.Instance)?.GetValue(match);
        if (raw is null)
        {
            return null;
        }

        return decimal.TryParse(Convert.ToString(raw, CultureInfo.InvariantCulture), NumberStyles.Any, CultureInfo.InvariantCulture, out decimal parsed)
            ? parsed
            : null;
    }

    private static string? ReadStringAttributeProperty(object[] attrs, string attrName, string propertyName)
    {
        object? match = attrs.FirstOrDefault(a => string.Equals(a.GetType().Name, attrName, StringComparison.Ordinal));
        return match is null ? null : ReadStringProperty(match, propertyName);
    }

    private static string? ReadStringProperty(object instance, string propertyName)
    {
        return instance.GetType()
            .GetProperty(propertyName, BindingFlags.Public | BindingFlags.Instance)
            ?.GetValue(instance) as string;
    }

    private static void AddCsvItems(List<string> target, string? csv)
    {
        if (string.IsNullOrWhiteSpace(csv))
        {
            return;
        }

        foreach (string part in csv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!target.Contains(part, StringComparer.OrdinalIgnoreCase))
            {
                target.Add(part);
            }
        }
    }

    private static string StripSuffix(string value, string suffix)
    {
        return value.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && value.Length > suffix.Length
            ? value[..^suffix.Length]
            : value;
    }

    private static object[] GetSafeCustomAttributes(ICustomAttributeProvider provider)
    {
        try
        {
            return provider.GetCustomAttributes(inherit: true);
        }
        catch (Exception ex)
        {
            CommandLineWriter.WriteWarning($"Could not read custom attributes from '{provider}': {ex.Message}");
            return [];
        }
    }

    private static List<Type> GetLoadableTypes(Assembly assembly)
    {
        try
        {
            return [.. assembly.GetTypes()];
        }
        catch (ReflectionTypeLoadException ex)
        {
            CommandLineWriter.WriteWarning(
                $"Partial assembly type load for '{assembly.GetName().Name}': {ex.Message}");
            return [.. ex.Types.OfType<Type>()];
        }
    }

    private sealed class OfflineInspectionLoadContext(string baseDirectory) : AssemblyLoadContext(isCollectible: true)
    {
        protected override Assembly? Load(AssemblyName assemblyName)
        {
            if (string.IsNullOrWhiteSpace(assemblyName.Name))
            {
                return null;
            }

            Assembly? existing = Default.Assemblies.FirstOrDefault(a =>
                string.Equals(a.GetName().Name, assemblyName.Name, StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                return existing;
            }

            string candidateSibling = Path.Combine(baseDirectory, $"{assemblyName.Name}.dll");
            if (File.Exists(candidateSibling))
            {
                return LoadFromAssemblyPath(candidateSibling);
            }

            string candidateHostDir = Path.Combine(AppContext.BaseDirectory, $"{assemblyName.Name}.dll");
            if (File.Exists(candidateHostDir))
            {
                return Default.LoadFromAssemblyPath(candidateHostDir);
            }

            return null;
        }
    }
}
